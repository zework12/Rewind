using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Rewind.Services;

namespace Rewind.Editing;

/// <summary>
/// The editor's player: composes the frame at any timeline position from the clips (with placement, colour,
/// animations and transitions), the effects and the text and sticker items. Clip pictures come from muted
/// MediaElements that follow the audio engine's clock; each source has two players so neighbouring pieces of the
/// same clip can overlap during a transition.
/// </summary>
public sealed class PreviewStage
{
    private static readonly TimeSpan MaxDrift = TimeSpan.FromMilliseconds(220);

    private readonly Grid _frame;
    private readonly Grid _blurHost;
    private readonly Grid _fxHost;
    private readonly Grid _videoLayer;
    private readonly Grid _layerFilter;
    private readonly Grid _layerCorrection;
    private readonly GradeEffect _layerFilterFx = new(GradeEffect.Step.Filter);
    private readonly GradeEffect _layerCorrectionFx = new(GradeEffect.Step.Correction);
    private readonly Rectangle _white;
    private readonly Canvas _overlayLayer;
    private readonly BlurEffect _blur = new() { KernelType = KernelType.Gaussian };
    private readonly StageFxEffect _fx = new();
    private readonly Dictionary<(string, int), Player> _players = new();
    private readonly Dictionary<Guid, (Overlay Item, FrameworkElement View)> _overlayViews = new();
    private readonly Stopwatch _sinceCorrection = Stopwatch.StartNew();

    private EditProject? _project;
    private IReadOnlyDictionary<string, MediaSource> _sources = new Dictionary<string, MediaSource>();
    private Guid? _selectedOverlay;
    private int _seed;

    // dragging an item in the frame
    private Guid? _dragId;
    private Point _dragStart;
    private (double X, double Y) _dragOrigin;
    private bool _dragMoved;

    private sealed class Player
    {
        public required Border Slot;
        public required MediaElement Media;
        public required GradeEffect Filter;
        public required GradeEffect Correction;
        public required Border Inner;
        public ClipLook? Mask;
        public int Segment = -1;
        public bool Shown;
        public bool Running;
    }

    public PreviewStage(Grid host)
    {
        _frame = new Grid { Width = 1920, Height = 1080, Background = Brushes.Black, ClipToBounds = true };
        _videoLayer = new Grid();
        // adjustment layers grade everything under them: filter step inside, correction step outside
        _layerFilter = new Grid { Children = { _videoLayer } };
        _layerCorrection = new Grid { Children = { _layerFilter } };
        _fxHost = new Grid { Children = { _layerCorrection }, RenderTransformOrigin = new Point(0.5, 0.5) };
        _blurHost = new Grid { Children = { _fxHost } };
        _white = new Rectangle { Fill = Brushes.White, Opacity = 0, IsHitTestVisible = false };
        _overlayLayer = new Canvas { ClipToBounds = false };
        _frame.Children.Add(_blurHost);
        _frame.Children.Add(_white);
        _frame.Children.Add(_overlayLayer);
        // 9:16 view: the frame across the width over a blurred, darkened copy of itself, like the exported file
        _portraitBg = new Rectangle
        {
            Fill = new VisualBrush(_frame) { Stretch = Stretch.UniformToFill },
            Effect = new BlurEffect { KernelType = KernelType.Gaussian, Radius = 70 },
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        _portraitDim = new Rectangle { Fill = Brushes.Black, Opacity = 0.18, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        // The frame never leaves this container: re-parenting the players would reset them (and their muting).
        _portrait = new Grid
        {
            Background = Brushes.Black, ClipToBounds = true,
            Children = { _portraitBg, _portraitDim, _frame },
        };
        SizePortrait();
        Root = new Viewbox { Stretch = Stretch.Uniform, Child = _portrait };
        host.Children.Add(Root);

        _overlayLayer.MouseLeftButtonDown += OnOverlayDown;
        _overlayLayer.MouseMove += OnOverlayMove;
        _overlayLayer.MouseLeftButtonUp += OnOverlayUp;
        _overlayLayer.LostMouseCapture += (_, _) => _dragId = null;
    }

    public FrameworkElement Root { get; }
    private readonly Grid _portrait;
    private readonly Rectangle _portraitBg;
    private readonly Rectangle _portraitDim;

    /// <summary>Shows the frame as it will look in a vertical (9:16) video.</summary>
    public bool Vertical { get; private set; }

    public void SetVertical(bool on)
    {
        if (on == Vertical) return;
        Vertical = on;
        _portraitBg.Visibility = _portraitDim.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        SizePortrait();
    }

    private void SizePortrait()
    {
        _portrait.Width = FrameWidth;
        _portrait.Height = Vertical ? Math.Round(FrameWidth * 16 / 9.0) : FrameHeight;
        ((BlurEffect)_portraitBg.Effect).Radius = Math.Min(100, FrameWidth / 1080.0 * 45);
    }
    public int FrameWidth { get; private set; } = 1920;
    public int FrameHeight { get; private set; } = 1080;

    /// <summary>An item in the frame was clicked.</summary>
    public event Action<Guid>? OverlayClicked;
    /// <summary>An item was dragged: id, new centre (fractions of the frame), and whether the drag has finished.</summary>
    public event Action<Guid, double, double, bool>? OverlayMoved;

    public void Bind(EditProject project, IReadOnlyDictionary<string, MediaSource> sources)
    {
        _project = project;
        _sources = sources;
    }

    /// <summary>Frame size of the edit: the first clip with a picture decides, like in the exported file.</summary>
    public void UpdateFrame()
    {
        var first = _project?.Segments.Select(s => _sources.TryGetValue(s.Source, out var m) ? m : null)
            .FirstOrDefault(m => m is { Info.HasVideo: true })?.Info;
        var w = Math.Max(2, (first?.VideoWidth ?? 1920) & ~1);
        var h = Math.Max(2, (first?.VideoHeight ?? 1080) & ~1);
        if (w == FrameWidth && h == FrameHeight) return;
        FrameWidth = w;
        FrameHeight = h;
        _frame.Width = w;
        _frame.Height = h;
        foreach (var p in _players.Values)
        {
            p.Slot.Width = w;
            p.Slot.Height = h;
            p.Filter.Aspect = (double)w / h;
            p.Correction.Aspect = (double)w / h;
        }
        _fx.Aspect = (double)w / h;
        SizePortrait();
        _overlayViews.Clear();
        _overlayLayer.Children.Clear();
    }

    public void SelectOverlay(Guid? id)
    {
        _selectedOverlay = id;
        UpdateSelectionFrame();
    }

    private readonly Rectangle _selection = new()
    {
        Stroke = Brushes.White, StrokeThickness = 3, StrokeDashArray = new DoubleCollection { 4, 3 },
        IsHitTestVisible = false, Visibility = Visibility.Collapsed,
    };

    /// <summary>Dashed frame around the selected text or sticker.</summary>
    private void UpdateSelectionFrame()
    {
        if (_selection.Parent is null) _frame.Children.Add(_selection);
        if (_selectedOverlay is not { } id || !_overlayViews.ContainsKey(id))
        {
            _selection.Visibility = Visibility.Collapsed;
            return;
        }
        _overlayLayer.UpdateLayout();
        if (OverlayBounds(id) is not { } r)
        {
            _selection.Visibility = Visibility.Collapsed;
            return;
        }
        var k = FrameHeight / 1080.0;
        _selection.StrokeThickness = 3 * k;
        _selection.HorizontalAlignment = HorizontalAlignment.Left;
        _selection.VerticalAlignment = VerticalAlignment.Top;
        _selection.Margin = new Thickness(r.X - 6 * k, r.Y - 6 * k, 0, 0);
        _selection.Width = r.Width + 12 * k;
        _selection.Height = r.Height + 12 * k;
        _selection.Visibility = Visibility.Visible;
    }

    // ================================================================ rendering

    /// <summary>Shows the frame at <paramref name="pos"/>. <paramref name="force"/> re-seeks every visible picture.</summary>
    public void Render(TimeSpan pos, bool playing, bool force)
    {
        if (_project is null) return;
        var segs = _project.Segments;
        var shown = new List<(int Index, Pose Pose, Geometry? Clip, int Z)>();
        var white = 0.0;

        if (segs.Count > 0 && pos < _project.ClipsDuration)
        {
            var i = _project.IndexAt(pos);
            var start = _project.StartOf(i);
            var pair = -1; // index of the incoming clip when inside a transition
            var dIn = _project.TransitionAt(i);
            if (dIn > TimeSpan.Zero && pos < start + dIn / 2) pair = i;
            else if (i + 1 < segs.Count)
            {
                var dNext = _project.TransitionAt(i + 1);
                var next = start + segs[i].Length;
                if (dNext > TimeSpan.Zero && pos >= next - dNext / 2) pair = i + 1;
            }

            if (pair < 0) shown.Add((i, ClipPose(i, pos), null, 0));
            else
            {
                var cut = _project.StartOf(pair);
                var d = _project.TransitionAt(pair);
                var p = Math.Clamp((pos - (cut - d / 2)).TotalSeconds / d.TotalSeconds, 0, 1);
                Transition(segs[pair].Look.Transition, pair - 1, pair, p, pos, shown, ref white);
            }

            // Cue the next clip's picture before its cut.
            if (playing)
            {
                var j = shown.Count > 0 ? shown.Max(s => s.Index) + 1 : -1;
                if (j > 0 && j < segs.Count && _project.StartOf(j) - pos < TimeSpan.FromMilliseconds(700))
                    Cue(j);
            }
        }

        // Pictures: show the needed players, hide the rest.
        var used = new HashSet<Player>();
        foreach (var (index, pose, clip, z) in shown)
        {
            if (_project.Segments[index].Disabled) continue;
            var player = PlayerFor(index);
            if (player is null) continue;
            used.Add(player);
            Show(player, index, pos, playing, force, pose, clip, z);
        }
        foreach (var p in _players.Values)
        {
            if (used.Contains(p) || !p.Shown) continue;
            p.Shown = false;
            p.Slot.Visibility = Visibility.Hidden;
            if (p.Running)
            {
                p.Media.Pause();
                p.Running = false;
            }
        }

        _white.Opacity = white;
        RenderEffects(pos);
        RenderOverlays(pos);
    }

    private Pose ClipPose(int index, TimeSpan pos)
    {
        var s = _project!.Segments[index];
        var local = (pos - _project.StartOf(index)).TotalSeconds;
        var len = s.Length.TotalSeconds;
        var (ai, ao) = Motion.Fit(s.Look.AnimIn, s.Look.AnimInSec, s.Look.AnimOut, s.Look.AnimOutSec, len);
        return Motion.InOut(s.Look.AnimIn, ai, s.Look.AnimOut, ao, Math.Clamp(local, 0, len), len, 1.0)
            .Then(Motion.Combo(s.Look.Combo, Math.Clamp(local, 0, len)));
    }

    private void Transition(string kind, int a, int b, double p, TimeSpan pos,
        List<(int, Pose, Geometry?, int)> shown, ref double white)
    {
        var pa = ClipPose(a, pos);
        var pb = ClipPose(b, pos);
        var w = FrameWidth;
        var h = FrameHeight;
        switch (kind)
        {
            case "fadeblack":
                if (p < 0.5) shown.Add((a, pa with { Opacity = pa.Opacity * (1 - 2 * p) }, null, 0));
                else shown.Add((b, pb with { Opacity = pb.Opacity * (2 * p - 1) }, null, 0));
                break;
            case "fadewhite":
                if (p < 0.5)
                {
                    shown.Add((a, pa, null, 0));
                    white = 2 * p;
                }
                else
                {
                    shown.Add((b, pb, null, 0));
                    white = 2 - 2 * p;
                }
                break;
            case "slideleft":
                shown.Add((a, pa with { Dx = pa.Dx - p }, null, 0));
                shown.Add((b, pb with { Dx = pb.Dx + 1 - p }, null, 1));
                break;
            case "slideright":
                shown.Add((a, pa with { Dx = pa.Dx + p }, null, 0));
                shown.Add((b, pb with { Dx = pb.Dx - (1 - p) }, null, 1));
                break;
            case "slideup":
                shown.Add((a, pa with { Dy = pa.Dy - p }, null, 0));
                shown.Add((b, pb with { Dy = pb.Dy + 1 - p }, null, 1));
                break;
            case "wiperight":
                shown.Add((a, pa, null, 0));
                shown.Add((b, pb, new RectangleGeometry(new Rect(0, 0, w * p + 1, h)), 1));
                break;
            case "wipeup":
                shown.Add((a, pa, null, 0));
                shown.Add((b, pb, new RectangleGeometry(new Rect(0, h * (1 - p), w, h * p + 1)), 1));
                break;
            case "wipedown":
                shown.Add((a, pa, null, 0));
                shown.Add((b, pb, new RectangleGeometry(new Rect(0, 0, w, h * p + 1)), 1));
                break;
            case "smoothleft":
                // a soft edge a fifth of the frame wide, sweeping right to left
                var edge = w * 0.2;
                var x0 = (w + edge) * (1 - p) - edge;
                shown.Add((a, pa, null, 0));
                shown.Add((b, pb, new RectangleGeometry(new Rect(Math.Max(0, x0 + edge / 2), 0, w, h)), 1));
                break;
            case "circleclose":
                var rc = Math.Sqrt(w * w + h * h) / 2 * (1 - p);
                shown.Add((b, pb, null, 0));
                shown.Add((a, pa, new EllipseGeometry(new Point(w / 2.0, h / 2.0), rc, rc), 1));
                break;
            case "slidedown":
                shown.Add((a, pa with { Dy = pa.Dy + p }, null, 0));
                shown.Add((b, pb with { Dy = pb.Dy - (1 - p) }, null, 1));
                break;
            case "coverleft":
                shown.Add((a, pa, null, 0));
                shown.Add((b, pb with { Dx = pb.Dx + 1 - p }, null, 1));
                break;
            case "coverright":
                shown.Add((a, pa, null, 0));
                shown.Add((b, pb with { Dx = pb.Dx - (1 - p) }, null, 1));
                break;
            case "revealleft":
                shown.Add((b, pb, null, 0));
                shown.Add((a, pa with { Dx = pa.Dx - p }, null, 1));
                break;
            case "revealright":
                shown.Add((b, pb, null, 0));
                shown.Add((a, pa with { Dx = pa.Dx + p }, null, 1));
                break;
            case "wipeleft":
                shown.Add((a, pa, null, 0));
                shown.Add((b, pb, new RectangleGeometry(new Rect(w * (1 - p), 0, w * p + 1, h)), 1));
                break;
            case "circleopen":
                var r = Math.Sqrt(w * w + h * h) / 2 * p;
                shown.Add((a, pa, null, 0));
                shown.Add((b, pb, new EllipseGeometry(new Point(w / 2.0, h / 2.0), r, r), 1));
                break;
            case "zoomin":
                shown.Add((b, pb, null, 0));
                // like ffmpeg: the first half only zooms, the second half also dissolves
                shown.Add((a, pa with { Scale = pa.Scale * (1 + p), Opacity = pa.Opacity * (p < 0.5 ? 1 : 2 - 2 * p) }, null, 1));
                break;
            default: // fade
                shown.Add((a, pa, null, 0));
                shown.Add((b, pb with { Opacity = pb.Opacity * p }, null, 1));
                break;
        }
    }

    private Player? PlayerFor(int index)
    {
        var s = _project!.Segments[index];
        if (!_sources.TryGetValue(s.Source, out var src) || !src.Info.HasVideo) return null;
        var key = (src.Path, index % 2);
        if (_players.TryGetValue(key, out var p)) return p;

        var media = new MediaElement
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Manual,
            ScrubbingEnabled = true,
            IsMuted = true,
            Volume = 0,
            Stretch = Stretch.Uniform,
            Source = new Uri(src.Path, UriKind.Absolute),
        };
        // The picture only: sound comes from the editor's own mixer, so the player must stay silent.
        media.MediaOpened += (_, _) => { media.IsMuted = true; media.Volume = 0; };
        media.Loaded += (_, _) => { media.IsMuted = true; media.Volume = 0; };
        media.MediaFailed += (_, e) => Logger.Warn($"Editor preview failed for '{src.Path}': {e.ErrorException?.Message}");
        var filter = new GradeEffect(GradeEffect.Step.Filter) { Aspect = (double)FrameWidth / FrameHeight };
        var correction = new GradeEffect(GradeEffect.Step.Correction) { Aspect = (double)FrameWidth / FrameHeight };
        // The correction wraps the picture tightly so its vignette matches the clip's own frame.
        var inner = new Border { Child = media, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var slot = new Border
        {
            Width = FrameWidth,
            Height = FrameHeight,
            Child = inner,
            Visibility = Visibility.Hidden,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new TransformGroup
            {
                Children = { new ScaleTransform(), new RotateTransform(), new TranslateTransform() },
            },
        };
        _videoLayer.Children.Add(slot);
        media.Pause();
        p = new Player { Slot = slot, Media = media, Filter = filter, Correction = correction, Inner = inner };
        _players[key] = p;
        return p;
    }

    private TimeSpan SourceTime(int index, TimeSpan pos)
    {
        var s = _project!.Segments[index];
        var t = s.SourceAt(pos - _project.StartOf(index));
        var max = _sources.TryGetValue(s.Source, out var src) && src.Duration > TimeSpan.Zero
            ? src.Duration - TimeSpan.FromMilliseconds(40)
            : s.Out;
        if (t > max) t = max;
        return t < TimeSpan.Zero ? TimeSpan.Zero : t;
    }

    private void Cue(int index)
    {
        if (PlayerFor(index) is not { } p || p.Shown || p.Segment == index) return;
        p.Media.Position = SourceTime(index, _project!.StartOf(index));
        p.Segment = index;
    }

    private void Show(Player p, int index, TimeSpan pos, bool playing, bool force, Pose pose, Geometry? clip, int z)
    {
        var s = _project!.Segments[index];
        var target = SourceTime(index, pos);
        var fresh = !p.Shown || p.Segment != index;
        if (!p.Shown)
        {
            p.Shown = true;
            p.Slot.Visibility = Visibility.Visible;
        }
        if (Math.Abs(p.Media.SpeedRatio - s.Speed) > 0.001) p.Media.SpeedRatio = s.Speed;

        // Beyond the clip's own range (transition handles) the picture holds still.
        var inside = pos >= _project.StartOf(index) && pos < _project.StartOf(index) + s.Length;
        var run = playing && inside && !s.IsFreeze;
        if (fresh || force)
        {
            p.Media.Position = target;
            p.Segment = index;
            _sinceCorrection.Restart();
        }
        else if (run && _sinceCorrection.ElapsedMilliseconds > 400 && (p.Media.Position - target).Duration() > MaxDrift)
        {
            p.Media.Position = target;
            _sinceCorrection.Restart();
        }
        else if (!run && !playing && (p.Media.Position - target).Duration() > TimeSpan.FromMilliseconds(30))
        {
            p.Media.Position = target;
        }
        if (run && !p.Running)
        {
            p.Media.Play();
            p.Running = true;
        }
        else if (!run && p.Running)
        {
            p.Media.Pause();
            p.Running = false;
            if (playing) p.Media.Position = target;
        }

        var look = s.Look;
        var g = (TransformGroup)p.Slot.RenderTransform;
        var sc = (ScaleTransform)g.Children[0];
        var rot = (RotateTransform)g.Children[1];
        var tr = (TranslateTransform)g.Children[2];
        // Keyframes, when present, drive the placement instead of the fixed values.
        var place = look.Keys.Count > 0
            ? Keys.At(look.Keys, Math.Clamp((pos - _project.StartOf(index)).TotalSeconds, 0, s.Length.TotalSeconds))
            : new Keyframe(0, look.Scale, look.X, look.Y, look.Rotation, look.Opacity);
        var scale = Math.Max(0.01, place.Scale * pose.Scale);
        sc.ScaleX = look.FlipH ? -scale : scale;
        sc.ScaleY = scale;
        rot.Angle = place.Rotation + pose.Rotation;
        tr.X = (place.X + pose.Dx) * FrameWidth;
        tr.Y = (place.Y + pose.Dy) * FrameHeight;
        p.Slot.Opacity = Math.Clamp(place.Opacity * pose.Opacity, 0, 1);
        if (!look.HasShape)
        {
            if (p.Inner.OpacityMask is not null) p.Inner.OpacityMask = null;
            p.Mask = null;
        }
        else if (!ReferenceEquals(p.Mask, look) && p.Media.NaturalVideoWidth > 0)
        {
            // A modest resolution is plenty for an opacity mask; the brush stretches to the picture.
            var k = Math.Min(1, 640.0 / p.Media.NaturalVideoWidth);
            var mw = Math.Max(8, (int)(p.Media.NaturalVideoWidth * k));
            var mh = Math.Max(8, (int)(p.Media.NaturalVideoHeight * k));
            p.Inner.OpacityMask = new ImageBrush(MaskImage.Render(look, mw, mh)) { Stretch = Stretch.Fill };
            p.Mask = look;
        }
        p.Slot.Clip = clip;
        Panel.SetZIndex(p.Slot, z);
        p.Filter.Set(look.Color);
        p.Correction.Set(look.Color);
        var wantFilter = GradeEffect.Needed(GradeEffect.Step.Filter, look.Color) ? p.Filter : null;
        var wantCorrection = GradeEffect.Needed(GradeEffect.Step.Correction, look.Color) ? p.Correction : null;
        if (p.Media.Effect != wantFilter) p.Media.Effect = wantFilter;
        if (p.Inner.Effect != wantCorrection) p.Inner.Effect = wantCorrection;
    }

    // ================================================================ effects

    private void RenderEffects(TimeSpan pos)
    {
        double blur = 0, shift = 0, grain = 0, vignette = 0, flash = 0, scale = 1, dx = 0, dy = 0, mono = 0, dim = 0, invert = 0;
        var mirror = false;
        ColorSettings? layer = null;
        foreach (var o in _project!.Overlays)
        {
            if (o.Kind != OverlayKind.Effect || o.Disabled || pos < o.Start || pos >= o.End) continue;
            var t = (pos - o.Start).TotalSeconds;
            var k = Math.Clamp(o.Intensity, 0, 1);
            switch (o.Effect)
            {
                case "blur": blur = Math.Max(blur, k * 40 * FrameHeight / 1080.0); break;
                case "rgb": shift = Math.Max(shift, k * 0.012); break;
                case "grain": grain = Math.Max(grain, k); break;
                case "vignette": vignette = Math.Max(vignette, k); break;
                case "flash": flash = Math.Max(flash, Motion.Flash(k, t)); break;
                case "mirror": mirror = true; break;
                case "grade": layer = o.Color; break;
                case "mono": mono = Math.Max(mono, k); break;
                case "dim": dim = Math.Max(dim, k * 0.85); break;
                case "negative": invert = 1; break;
                case "oldfilm":
                    mono = 1;
                    grain = Math.Max(grain, 0.3 + 0.5 * k);
                    vignette = Math.Max(vignette, 0.3 + 0.4 * k);
                    break;
                case "zoom":
                    scale *= 1 + 0.3 * k * Math.Clamp(t / Math.Max(0.1, o.Length.TotalSeconds), 0, 1);
                    break;
                case "shake" or "pulse":
                    var (s, x, y) = Motion.Camera(o.Effect, k, t);
                    scale *= s;
                    dx += x;
                    dy += y;
                    break;
            }
        }

        if (layer is { } c)
        {
            _layerFilterFx.Aspect = _layerCorrectionFx.Aspect = (double)FrameWidth / FrameHeight;
            _layerFilterFx.Set(c);
            _layerCorrectionFx.Set(c);
        }
        var lf = layer is { } c1 && GradeEffect.Needed(GradeEffect.Step.Filter, c1) ? _layerFilterFx : null;
        var lc = layer is { } c2 && GradeEffect.Needed(GradeEffect.Step.Correction, c2) ? _layerCorrectionFx : null;
        if (_layerFilter.Effect != lf) _layerFilter.Effect = lf;
        if (_layerCorrection.Effect != lc) _layerCorrection.Effect = lc;
        _blurHost.Effect = blur > 0.1 ? _blur : null;
        _blur.Radius = blur;
        var anyFx = shift > 0 || grain > 0 || vignette > 0 || flash > 0 || mono > 0 || dim > 0 || invert > 0;
        _fxHost.Effect = anyFx ? _fx : null;
        if (anyFx)
        {
            _fx.Shift = shift;
            _fx.Grain = grain;
            _fx.Seed = grain > 0 ? (_seed = (_seed + 1) % 997) * 0.37 : 0;
            _fx.Vignette = vignette;
            _fx.Flash = flash;
            _fx.Mono = mono;
            _fx.Dim = dim;
            _fx.Invert = invert;
        }
        _fxHost.RenderTransform = scale == 1 && dx == 0 && dy == 0 && !mirror
            ? Transform.Identity
            : new TransformGroup
            {
                Children =
                {
                    new ScaleTransform(mirror ? -scale : scale, scale),
                    new TranslateTransform(dx * FrameWidth, dy * FrameHeight),
                },
            };
    }

    // ================================================================ text and stickers

    private void RenderOverlays(TimeSpan pos)
    {
        var visible = _project!.Overlays.Where(o => o.IsVisual && !o.Disabled && pos >= o.Start && pos < o.End)
            .OrderBy(o => o.Track).ToList();
        var ids = visible.Select(o => o.Id).ToHashSet();
        foreach (var id in _overlayViews.Keys.Where(k => !ids.Contains(k)).ToList())
        {
            _overlayLayer.Children.Remove(_overlayViews[id].View);
            _overlayViews.Remove(id);
        }

        foreach (var o in visible)
        {
            if (!_overlayViews.TryGetValue(o.Id, out var entry) || !OverlayLooksSame(entry.Item, o))
            {
                if (entry.View is not null) _overlayLayer.Children.Remove(entry.View);
                var view = OverlayVisual.Build(o, FrameHeight);
                view.Tag = o.Id;
                view.Cursor = Cursors.SizeAll;
                view.RenderTransformOrigin = new Point(0.5, 0.5);
                view.RenderTransform = new TransformGroup
                {
                    Children = { new ScaleTransform(), new RotateTransform(), new TranslateTransform() },
                };
                _overlayLayer.Children.Add(view);
                entry = (o, view);
            }
            _overlayViews[o.Id] = (o, entry.View);

            var v = entry.View;
            v.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = v.DesiredSize;
            var len = o.Length.TotalSeconds;
            var (ai, ao) = Motion.Fit(o.AnimIn, o.AnimInSec, o.AnimOut, o.AnimOutSec, len);
            var local = (pos - o.Start).TotalSeconds;
            var pose = Motion.InOut(o.AnimIn, ai, o.AnimOut, ao, local, len, 0.25).Then(Motion.Combo(o.Combo, local));
            var kf = o.Keys.Count > 0 ? Keys.At(o.Keys, local) : new Keyframe(0, o.Scale, o.X, o.Y, o.Rotation, o.Opacity);
            Canvas.SetLeft(v, kf.X * FrameWidth - size.Width / 2);
            Canvas.SetTop(v, kf.Y * FrameHeight - size.Height / 2);
            Panel.SetZIndex(v, o.Track);
            var g = (TransformGroup)v.RenderTransform;
            var s = Math.Max(0.01, kf.Scale * pose.Scale);
            ((ScaleTransform)g.Children[0]).ScaleX = s;
            ((ScaleTransform)g.Children[0]).ScaleY = s;
            ((RotateTransform)g.Children[1]).Angle = kf.Rotation + pose.Rotation;
            ((TranslateTransform)g.Children[2]).X = pose.Dx * FrameWidth;
            ((TranslateTransform)g.Children[2]).Y = pose.Dy * FrameHeight;
            v.Opacity = Math.Clamp(kf.Opacity * pose.Opacity, 0, 1);
        }
        UpdateSelectionFrame();
    }

    private static bool OverlayLooksSame(Overlay a, Overlay b) =>
        a.Kind == b.Kind && a.Text == b.Text && a.Font == b.Font && a.Size == b.Size && a.Bold == b.Bold &&
        a.Italic == b.Italic && a.Fill == b.Fill && a.Stroke == b.Stroke && a.StrokeWidth == b.StrokeWidth &&
        a.Plate == b.Plate && a.Shadow == b.Shadow && a.Sticker == b.Sticker && a.ImagePath == b.ImagePath;

    /// <summary>Bounds of a visible item in frame coordinates, for the selection frame.</summary>
    public Rect? OverlayBounds(Guid id)
    {
        if (!_overlayViews.TryGetValue(id, out var e)) return null;
        var v = e.View;
        var r = new Rect(0, 0, v.ActualWidth > 0 ? v.ActualWidth : v.DesiredSize.Width,
            v.ActualHeight > 0 ? v.ActualHeight : v.DesiredSize.Height);
        return v.TransformToAncestor(_frame).TransformBounds(r);
    }

    public FrameworkElement Frame => _frame;

    private void OnOverlayDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject d) return;
        while (d is not null && (d as FrameworkElement)?.Tag is not Guid) d = VisualTreeHelper.GetParent(d);
        if ((d as FrameworkElement)?.Tag is not Guid id || _project?.OverlayById(id) is not { } o) return;
        _dragId = id;
        _dragStart = e.GetPosition(_frame);
        _dragOrigin = (o.X, o.Y);
        _dragMoved = false;
        _overlayLayer.CaptureMouse();
        OverlayClicked?.Invoke(id);
        e.Handled = true;
    }

    private void OnOverlayMove(object sender, MouseEventArgs e)
    {
        if (_dragId is not { } id || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(_frame);
        var dx = (p.X - _dragStart.X) / FrameWidth;
        var dy = (p.Y - _dragStart.Y) / FrameHeight;
        if (!_dragMoved && Math.Abs(p.X - _dragStart.X) + Math.Abs(p.Y - _dragStart.Y) < 4) return;
        _dragMoved = true;
        var x = Snap(_dragOrigin.X + dx);
        var y = Snap(_dragOrigin.Y + dy);
        OverlayMoved?.Invoke(id, x, y, false);
    }

    /// <summary>Centre lines attract the item.</summary>
    private static double Snap(double v) => Math.Abs(v - 0.5) < 0.012 ? 0.5 : Math.Clamp(v, -0.2, 1.2);

    private void OnOverlayUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragId is not { } id) return;
        _overlayLayer.ReleaseMouseCapture();
        _dragId = null;
        if (!_dragMoved) return;
        var p = e.GetPosition(_frame);
        OverlayMoved?.Invoke(id, Snap(_dragOrigin.X + (p.X - _dragStart.X) / FrameWidth),
            Snap(_dragOrigin.Y + (p.Y - _dragStart.Y) / FrameHeight), true);
        e.Handled = true;
    }

    // ================================================================ lifetime

    public void Pause()
    {
        foreach (var p in _players.Values)
        {
            if (!p.Running) continue;
            p.Media.Pause();
            p.Running = false;
        }
    }

    /// <summary>Drops players of sources that left the edit.</summary>
    public void Prune()
    {
        var used = _project?.Segments.Select(s => s.Source).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new();
        foreach (var key in _players.Keys.Where(k => !used.Contains(k.Item1)).ToList())
        {
            var p = _players[key];
            p.Media.Stop();
            p.Media.Close();
            p.Media.Source = null;
            _videoLayer.Children.Remove(p.Slot);
            _players.Remove(key);
        }
        foreach (var p in _players.Values) p.Segment = -1;
    }

    public void Cleanup()
    {
        foreach (var p in _players.Values)
        {
            p.Media.Stop();
            p.Media.Close();
            p.Media.Source = null;
        }
        _players.Clear();
        _videoLayer.Children.Clear();
    }

    public string Diagnostics() =>
        $"frame {_frame.ActualWidth}x{_frame.ActualHeight}, root {Root.ActualWidth}x{Root.ActualHeight}, " +
        $"players {_players.Count} shown {_players.Values.Count(p => p.Shown)} " +
        $"[{string.Join("; ", _players.Values.Select(p => $"seg{p.Segment} vis={p.Slot.Visibility} op={p.Slot.Opacity:0.00} nat={p.Media.NaturalVideoWidth} pos={p.Media.Position.TotalSeconds:0.00}"))}], " +
        $"overlays {_overlayLayer.Children.Count} [{string.Join("; ", _overlayLayer.Children.OfType<FrameworkElement>().Select(v => $"{Canvas.GetLeft(v):0},{Canvas.GetTop(v):0} {v.ActualWidth:0}x{v.ActualHeight:0} op={v.Opacity:0.00}"))}]";

    /// <summary>Player position of the main visible clip, for diagnostics.</summary>
    public TimeSpan? ActivePosition => _players.Values.FirstOrDefault(p => p.Shown)?.Media.Position;
}
