using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Rewind.Editing;

/// <summary>
/// The editor timeline: ruler, overlay tracks (text, subtitles, stickers, effects), the clip lane with thumbnails
/// and transitions, and three audio lanes with waveforms. Draws only the visible window.
/// Clips: click selects and seeks, drag reorders, edges trim. Overlay items: drag moves in time and between tracks,
/// edges change start and length. Ctrl+wheel zooms, wheel scrolls.
/// </summary>
public sealed class TimelineView : FrameworkElement
{
    public const double RulerHeight = 26;
    public const double OverlayHeight = 24;
    public const double VideoHeight = 56;
    public const double AudioHeight = 38;
    public const double LaneGap = 4;
    public const double EdgeGrab = 7;
    private const double SnapPx = 8;

    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly Typeface UiFace = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiMedium = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);
    private static readonly Typeface MonoFace = new(new FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface IconFace = new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private readonly Brush _surface;
    private readonly Brush _surface2;
    private readonly Brush _text;
    private readonly Brush _muted;
    private readonly Brush _faint;
    private readonly Brush _accent;
    private readonly Pen _line;
    private readonly Pen _selectedPen;
    private readonly Pen _tick;
    private readonly Brush[] _laneBrush = new Brush[Lanes.Count];
    private readonly Brush[] _laneFill = new Brush[Lanes.Count];
    private readonly Brush _chip;
    private readonly Brush _markerBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x4D, 0xAB, 0xF7)));
    private readonly Dictionary<OverlayKind, (Brush Fill, Brush Edge, string Glyph)> _kinds;

    private EditProject? _project;
    private IReadOnlyDictionary<string, MediaSource> _sources = new Dictionary<string, MediaSource>();
    private double _pxPerSec = 20;
    private double _scroll; // seconds at the left edge
    private Guid? _selected;
    private TimeSpan _playhead;

    // gesture state
    private enum Drag { None, Scrub, Press, Move, TrimIn, TrimOut, OvPress, OvMove, OvTrimIn, OvTrimOut }
    private Drag _drag;
    private Point _down;
    private Segment? _dragSeg;
    private Overlay? _dragOv;
    private TimeSpan _dragOrigin;
    private double _moveX;
    private double _moveOffsetStart;
    private int _dropIndex = -1;
    private double _freezeOrigin;

    public TimelineView(Func<string, Brush> res)
    {
        _surface = res("SurfaceBrush");
        _surface2 = res("Surface2Brush");
        _text = res("TextBrush");
        _muted = res("MutedBrush");
        _faint = res("FaintBrush");
        _accent = res("AccentBrush");
        _line = Frozen(new Pen(res("LineBrush"), 1));
        _selectedPen = Frozen(new Pen(_text, 1.5));
        _tick = Frozen(new Pen(res("LineBrush"), 1));
        _chip = Frozen(new SolidColorBrush(Color.FromArgb(0xCC, 0x0F, 0x0F, 0x10)));
        for (var l = 0; l < Lanes.Count; l++)
        {
            _laneBrush[l] = res(Lanes.BrushKeys[l]);
            var c = ((SolidColorBrush)_laneBrush[l]).Color;
            _laneFill[l] = Frozen(new SolidColorBrush(Color.FromArgb(0x1F, c.R, c.G, c.B)));
        }
        (Brush, Brush, string) Kind(uint rgb, string glyph)
        {
            var c = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return (Frozen(new SolidColorBrush(Color.FromArgb(0x38, c.R, c.G, c.B))), Frozen(new SolidColorBrush(c)), glyph);
        }
        _kinds = new()
        {
            [OverlayKind.Text] = Kind(0x9775FA, ""),
            [OverlayKind.Subtitle] = Kind(0x4DABF7, ""),
            [OverlayKind.Sticker] = Kind(0xFFC53D, ""),
            [OverlayKind.Effect] = Kind(0xE64980, ""),
            [OverlayKind.Audio] = Kind(0x20C997, "\uE8D6"),
        };
        Height = TotalHeight;
        ClipToBounds = true;
        Focusable = false;
        SnapsToDevicePixels = true;
    }

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    public static double OverlaysTop => RulerHeight + LaneGap;
    public static double VideoTop => OverlaysTop + Overlay.MaxTracks * (OverlayHeight + LaneGap);
    public const double MusicHeight = 28;

    public static double MusicTop(int track) => VideoTop + VideoHeight + Lanes.Count * (LaneGap + AudioHeight) + LaneGap
                                               + track * (MusicHeight + LaneGap);

    public static double TotalHeight => MusicTop(Overlay.AudioTracks) + LaneGap;

    /// <summary>Row top of an overlay item: picture tracks above the clips, sound tracks at the bottom.</summary>
    public static double RowTop(Overlay o) => o.IsAudio ? MusicTop(o.Track) : TrackTop(o.Track);

    private static double RowHeight(Overlay o) => o.IsAudio ? MusicHeight : OverlayHeight;

    /// <summary>Top of an overlay track; track 0 sits right above the clips.</summary>
    public static double TrackTop(int track) => OverlaysTop + (Overlay.MaxTracks - 1 - track) * (OverlayHeight + LaneGap);

    /// <summary>Row 0 is the clip lane, rows 1..3 are the audio lanes.</summary>
    public static double LaneTop(int row) => row == 0
        ? VideoTop
        : VideoTop + VideoHeight + LaneGap + (row - 1) * (AudioHeight + LaneGap);

    public event Action<TimeSpan>? SeekRequested;
    public event Action<Guid?>? SelectionChanged;
    public event Action? ViewChanged;
    /// <summary>A drag gesture is starting; the owner should pause playback.</summary>
    public event Action? GestureStarted;
    /// <summary>The transition marker before clip N was clicked.</summary>
    public event Action<int>? TransitionClicked;

    public double PxPerSec => _pxPerSec;
    public double ScrollSeconds => _scroll;
    public Guid? Selected => _selected;
    public double VisibleSeconds => ActualWidth / _pxPerSec;
    public double ContentSeconds => (_project?.Duration.TotalSeconds ?? 0) + 4;

    public void Bind(EditProject project, IReadOnlyDictionary<string, MediaSource> sources)
    {
        _project = project;
        _sources = sources;
        InvalidateVisual();
    }

    public void Refresh()
    {
        if (_selected is { } id && _project is not null && _project.IndexOf(id) < 0 && _project.OverlayById(id) is null) Select(null);
        ClampScroll();
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    public void Select(Guid? id)
    {
        if (_selected == id) return;
        _selected = id;
        InvalidateVisual();
        SelectionChanged?.Invoke(id);
    }

    public void SetPlayhead(TimeSpan t, bool follow)
    {
        _playhead = t;
        if (follow && ActualWidth > 0)
        {
            var x = X(t);
            if (x > ActualWidth - 40 || x < 0)
            {
                _scroll = Math.Max(0, t.TotalSeconds - VisibleSeconds * 0.1);
                ClampScroll();
                InvalidateVisual();
                ViewChanged?.Invoke();
            }
        }
    }

    public double PlayheadX => X(_playhead);

    public void SetScroll(double seconds)
    {
        _scroll = seconds;
        ClampScroll();
        InvalidateVisual();
    }

    public void ZoomTo(double pxPerSec, double anchorX)
    {
        var anchorT = _scroll + anchorX / _pxPerSec;
        _pxPerSec = Math.Clamp(pxPerSec, MinZoom, 400);
        _scroll = anchorT - anchorX / _pxPerSec;
        ClampScroll();
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    public void ZoomToFit()
    {
        if (ActualWidth <= 0) return;
        var d = Math.Max(5, _project?.Duration.TotalSeconds ?? 0);
        _pxPerSec = Math.Clamp((ActualWidth - 24) / d, 0.5, 400);
        _scroll = 0;
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    private double MinZoom => ActualWidth > 0 ? Math.Min(2, (ActualWidth - 24) / Math.Max(5, ContentSeconds)) : 0.5;

    private void ClampScroll()
    {
        var max = Math.Max(0, ContentSeconds - VisibleSeconds);
        _scroll = Math.Clamp(_scroll, 0, max);
    }

    private double X(TimeSpan t) => (t.TotalSeconds - _scroll) * _pxPerSec;
    private TimeSpan T(double x) => TimeSpan.FromSeconds(Math.Max(0, _scroll + x / _pxPerSec));

    // ================================================================ rendering

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        DrawRuler(dc, w);
        for (var track = 0; track < Overlay.MaxTracks; track++)
            dc.DrawRectangle(_surface, null, new Rect(0, TrackTop(track), w, OverlayHeight));
        for (var track = 0; track < Overlay.AudioTracks; track++)
            dc.DrawRectangle(_surface, null, new Rect(0, MusicTop(track), w, MusicHeight));
        for (var row = 0; row <= Lanes.Count; row++)
            dc.DrawRectangle(_surface, null, new Rect(0, LaneTop(row), w, row == 0 ? VideoHeight : AudioHeight));

        if (_project is null) return;

        foreach (var o in _project.Overlays.OrderBy(o => o.Id == _selected))
        {
            var dim = _drag == Drag.OvMove && _dragOv?.Id == o.Id;
            if (dim) continue;
            if (o.Disabled) dc.PushOpacity(0.35);
            DrawOverlay(dc, o, X(o.Start), X(o.End), RowTop(o), w);
            if (o.Disabled) dc.Pop();
        }
        if (_drag == Drag.OvMove && _dragOv is { } ghost && _project.OverlayById(ghost.Id) is { } live)
            DrawOverlay(dc, live, X(live.Start), X(live.End), RowTop(live), w);

        var segs = _project.Segments;
        var start = TimeSpan.Zero;
        for (var i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            var x1 = X(start);
            var x2 = X(start + s.Length);
            start += s.Length;
            if (x2 < -2 || x1 > w + 2) continue;
            var dim = (_drag == Drag.Move && _dragSeg?.Id == s.Id) || s.Disabled;
            if (dim) dc.PushOpacity(0.35);
            DrawSegment(dc, s, x1, x2, w);
            if (dim) dc.Pop();
        }

        // transition markers on the cuts
        start = TimeSpan.Zero;
        for (var i = 0; i < segs.Count; i++)
        {
            if (i > 0) DrawCut(dc, i, X(start));
            start += segs[i].Length;
        }

        if (_drag == Drag.Move && _dragSeg is { } moving)
        {
            var len = moving.Length.TotalSeconds * _pxPerSec;
            var gx = _moveX - (_down.X - _moveOffsetStart);
            dc.PushOpacity(0.8);
            DrawSegment(dc, moving, gx, gx + len, w, ghost: true);
            dc.Pop();
            if (_dropIndex >= 0)
            {
                var dropX = Math.Round(X(StartExcluding(moving.Id, _dropIndex)));
                dc.DrawRectangle(_accent, null, new Rect(dropX - 1, VideoTop, 2, h - VideoTop));
            }
        }

        if (segs.Count == 0 && _project.Overlays.Count == 0)
        {
            var ft = Text("Перетащите клипы сюда или выберите их в панели «Медиа»", UiFace, 13, _muted);
            dc.DrawText(ft, new Point(Math.Max(16, (w - ft.Width) / 2), LaneTop(0) + (VideoHeight - ft.Height) / 2));
        }
    }

    private TimeSpan StartExcluding(Guid id, int index)
    {
        var t = TimeSpan.Zero;
        var n = 0;
        foreach (var s in _project!.Segments)
        {
            if (s.Id == id) continue;
            if (n++ >= index) break;
            t += s.Length;
        }
        return t;
    }

    private void DrawRuler(DrawingContext dc, double w)
    {
        double[] steps = { 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800 };
        var step = steps.FirstOrDefault(s => s * _pxPerSec >= 72, 3600);
        var minor = step / (step >= 60 ? 6 : step >= 10 ? 5 : step >= 2 ? 4 : 5);
        var first = Math.Floor(_scroll / minor) * minor;
        for (var n = 0; ; n++)
        {
            var t = Math.Round((first + n * minor) * 1000) / 1000;
            if (t > _scroll + w / _pxPerSec + minor) break;
            var x = Math.Round((t - _scroll) * _pxPerSec) + 0.5;
            var major = Math.Abs(t / step - Math.Round(t / step)) < 1e-6;
            dc.DrawLine(_tick, new Point(x, major ? 14 : 20), new Point(x, RulerHeight));
            if (major)
            {
                var label = Text(Label(t, step), MonoFace, 11, _faint);
                dc.DrawText(label, new Point(x + 4, 4));
            }
        }
        dc.DrawLine(_line, new Point(0, RulerHeight - 0.5), new Point(w, RulerHeight - 0.5));
        if (_project is null) return;
        foreach (var m in _project.Markers)
        {
            var x = Math.Round(X(m));
            if (x < -6 || x > w + 6) continue;
            var flag = new StreamGeometry();
            using (var g = flag.Open())
            {
                g.BeginFigure(new Point(x - 4, 2), true, true);
                g.LineTo(new Point(x + 4, 2), false, false);
                g.LineTo(new Point(x + 4, 9), false, false);
                g.LineTo(new Point(x, 13), false, false);
                g.LineTo(new Point(x - 4, 9), false, false);
            }
            flag.Freeze();
            dc.DrawGeometry(_markerBrush, null, flag);
        }
    }

    private static string Label(double t, double step)
    {
        var ts = TimeSpan.FromSeconds(t);
        var core = ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}" : $"{ts.Minutes}:{ts.Seconds:00}";
        return step < 1 ? $"{core}.{ts.Milliseconds / 100}" : core;
    }

    private void DrawOverlay(DrawingContext dc, Overlay o, double x1, double x2, double top, double w)
    {
        if (x2 < -2 || x1 > w + 2) return;
        var h = RowHeight(o);
        var (fill, edge, glyph) = _kinds[o.Kind];
        var left = Math.Round(x1) + 1;
        var width = Math.Max(4, Math.Round(x2) - 1 - left);
        var r = new Rect(left, top, width, h);
        var geo = new RectangleGeometry(r, 5, 5);
        dc.DrawGeometry(fill, _selected == o.Id ? _selectedPen : null, geo);
        dc.DrawRectangle(edge, null, new Rect(left, top + 4, 3, h - 8));
        if (width < 24) return;
        dc.PushClip(geo);
        var textX = Math.Max(left + 8, 6);
        var icon = Text(glyph, IconFace, 12, edge);
        dc.DrawText(icon, new Point(textX, top + (h - icon.Height) / 2));
        var label = o.Kind switch
        {
            OverlayKind.Effect => o.Effect == "grade" ? "Корректирующий слой" : Catalog.Effects.FirstOrDefault(e => e.Id == o.Effect)?.Name ?? "Эффект",
            OverlayKind.Sticker => string.IsNullOrEmpty(o.ImagePath)
                ? Catalog.Sticker(o.Sticker)?.Name ?? "Стикер"
                : System.IO.Path.GetFileNameWithoutExtension(o.ImagePath),
            OverlayKind.Audio => string.IsNullOrEmpty(o.Title) ? System.IO.Path.GetFileNameWithoutExtension(o.AudioPath) : o.Title,
            _ => string.IsNullOrWhiteSpace(o.Text) ? "Текст" : o.Text.Replace('\n', ' '),
        };
        var ft = Text(label, UiMedium, 12, _text);
        ft.MaxTextWidth = Math.Max(10, left + width - textX - 26);
        ft.MaxLineCount = 1;
        ft.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(ft, new Point(textX + 18, top + (h - ft.Height) / 2));
        foreach (var k in o.Keys) Diamond(dc, left + k.Time * _pxPerSec, top + h / 2);
        dc.Pop();
    }

    private void Diamond(DrawingContext dc, double x, double y)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(x, y - 4.5), true, true);
            c.LineTo(new Point(x + 4.5, y), false, false);
            c.LineTo(new Point(x, y + 4.5), false, false);
            c.LineTo(new Point(x - 4.5, y), false, false);
        }
        g.Freeze();
        dc.DrawGeometry(_text, new Pen(_chip, 1), g);
    }

    private void DrawCut(DrawingContext dc, int index, double x)
    {
        if (x < -10 || x > ActualWidth + 10) return;
        var has = !string.IsNullOrEmpty(_project!.Segments[index].Look.Transition);
        var cy = VideoTop + VideoHeight / 2;
        var r = new Rect(Math.Round(x) - 9, cy - 9, 18, 18);
        dc.DrawRoundedRectangle(has ? _accent : _chip, new Pen(has ? _accent : _faint, 1), r, 5, 5);
        var g = Text(has ? "" : "", IconFace, 10, has ? Brushes.White : _muted);
        dc.DrawText(g, new Point(r.X + (18 - g.Width) / 2, r.Y + (18 - g.Height) / 2));
    }

    private void DrawSegment(DrawingContext dc, Segment s, double x1, double x2, double w, bool ghost = false)
    {
        _sources.TryGetValue(s.Source, out var src);
        var sel = !ghost && _selected == s.Id;
        var left = Math.Round(x1) + 1;
        var width = Math.Max(2, Math.Round(x2) - 1 - left);
        var visibleLeft = Math.Max(left, -4);
        var visibleRight = Math.Min(left + width, w + 4);

        // picture lane
        var vr = new Rect(left, LaneTop(0), width, VideoHeight);
        var vgeo = new RectangleGeometry(vr, 6, 6);
        dc.DrawGeometry(_surface2, null, vgeo);
        dc.PushClip(vgeo);
        if (src is { Thumbs.Count: > 0 } && width > 8)
        {
            var thumbs = src.Thumbs;
            var th = VideoHeight;
            var tw = Math.Round(th * thumbs[0].PixelWidth / Math.Max(1, thumbs[0].PixelHeight));
            var startTile = Math.Max(0, Math.Floor((visibleLeft - left) / tw));
            for (var tx = left + startTile * tw; tx < visibleRight; tx += tw)
            {
                var srcT = s.In.TotalSeconds + (tx + tw / 2 - left) / _pxPerSec * s.Speed;
                var idx = (int)Math.Clamp(Math.Round(srcT / MediaSource.ThumbInterval), 0, thumbs.Count - 1);
                dc.DrawImage(thumbs[idx], new Rect(tx, vr.Top, tw, th));
            }
        }
        if (width > 40 && src is not null)
        {
            var title = Text(src.Title, UiMedium, 12, _text);
            title.MaxTextWidth = Math.Max(10, width - 16);
            title.MaxLineCount = 1;
            title.Trimming = TextTrimming.CharacterEllipsis;
            var marks = new List<string> { Length(s.Length) };
            if (s.IsFreeze) marks.Add("стоп-кадр");
            else if (Math.Abs(s.Speed - 1) > 0.001) marks.Add(s.Speed.ToString("0.##", Ru) + "×");
            if (s.Look.HasShape) marks.Add("маска");
            if (s.Look.Keys.Count > 0) marks.Add("ключи");
            if (!s.Look.Color.IsNeutral) marks.Add(Catalog.Filter(s.Look.Color.Filter)?.Name ?? "цвет");
            var len = Text(string.Join(" · ", marks), MonoFace, 11, _muted);
            len.MaxTextWidth = Math.Max(10, width - 16);
            len.MaxLineCount = 1;
            len.Trimming = TextTrimming.CharacterEllipsis;
            var chipW = Math.Min(width - 8, Math.Max(title.Width, len.Width) + 12);
            var chipX = Math.Max(left + 4, Math.Min(4, left + width - chipW - 4));
            dc.DrawRoundedRectangle(_chip, null, new Rect(chipX, vr.Top + 4, chipW, 36), 4, 4);
            dc.DrawText(title, new Point(chipX + 6, vr.Top + 6));
            dc.DrawText(len, new Point(chipX + 6, vr.Top + 22));
        }
        foreach (var k in s.Look.Keys) Diamond(dc, left + k.Time * _pxPerSec, vr.Bottom - 7);
        dc.Pop();
        dc.DrawGeometry(null, sel ? _selectedPen : _line, vgeo);

        // audio lanes
        for (var lane = 0; lane < Lanes.Count; lane++)
        {
            var top = LaneTop(lane + 1);
            var r = new Rect(left, top, width, AudioHeight);
            var geo = new RectangleGeometry(r, 6, 6);
            var peaks = src?.LanePeaks[lane];
            dc.DrawGeometry(peaks is null ? _surface2 : _laneFill[lane], null, geo);
            if (peaks is not null)
            {
                var gain = _project?.EffectiveGain(s, lane) ?? 1;
                dc.PushClip(geo);
                if (gain < 0.001) dc.PushOpacity(0.3);
                DrawWave(dc, peaks, s, left, width, visibleLeft, visibleRight, top, Math.Max(gain, 0.001), _laneBrush[lane]);
                if (gain < 0.001) dc.Pop();
                dc.Pop();
            }
            dc.DrawGeometry(null, sel ? _selectedPen : _line, geo);
        }
    }

    private void DrawWave(DrawingContext dc, float[] peaks, Segment s, double left, double width,
        double visLeft, double visRight, double top, double gain, Brush brush)
    {
        var mid = top + AudioHeight / 2;
        var half = AudioHeight / 2 - 4;
        var len = s.Length.TotalSeconds;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            const double step = 2;
            var from = Math.Max(left, Math.Floor(visLeft));
            var to = Math.Min(left + width, visRight);
            for (var x = from; x < to; x += step)
            {
                var local = (x - left) / _pxPerSec;
                var t0 = s.In.TotalSeconds + local * s.Speed;
                var t1 = t0 + step / _pxPerSec * s.Speed;
                var a = (int)(t0 * MediaSource.PeaksPerSecond);
                var b = Math.Max(a + 1, (int)(t1 * MediaSource.PeaksPerSecond));
                float p = 0;
                for (var i = Math.Max(0, a); i < b && i < peaks.Length; i++) if (peaks[i] > p) p = peaks[i];
                var fade = 1.0;
                if (s.FadeIn > 0 && local < s.FadeIn) fade = local / s.FadeIn;
                if (s.FadeOut > 0 && len - local < s.FadeOut) fade = Math.Min(fade, (len - local) / s.FadeOut);
                var v = p * gain * fade;
                var level = v <= 0 ? 0 : Math.Clamp((20 * Math.Log10(v) + 54) / 54, 0, 1);
                var hh = Math.Max(0.5, level * half);
                ctx.BeginFigure(new Point(x, mid - hh), true, true);
                ctx.LineTo(new Point(x + step - 0.6, mid - hh), false, false);
                ctx.LineTo(new Point(x + step - 0.6, mid + hh), false, false);
                ctx.LineTo(new Point(x, mid + hh), false, false);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(brush, null, geo);
    }

    private static string Length(TimeSpan t) =>
        t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}:{t.Seconds:00}.{t.Milliseconds / 100}"
                            : t.TotalSeconds.ToString("0.0", Ru) + " с";

    private FormattedText Text(string s, Typeface face, double size, Brush brush) =>
        new(s, Ru, FlowDirection.LeftToRight, face, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    // ================================================================ hit testing

    private (int Index, double X1, double X2) SegmentAt(double x)
    {
        if (_project is null) return (-1, 0, 0);
        var start = TimeSpan.Zero;
        for (var i = 0; i < _project.Segments.Count; i++)
        {
            var len = _project.Segments[i].Length;
            var x1 = X(start);
            var x2 = X(start + len);
            if (x >= x1 && x < x2) return (i, x1, x2);
            start += len;
        }
        return (-1, 0, 0);
    }

    private static int MusicTrackAtY(double y)
    {
        for (var track = 0; track < Overlay.AudioTracks; track++)
        {
            var top = MusicTop(track);
            if (y >= top - LaneGap / 2 && y < top + MusicHeight + LaneGap / 2) return track;
        }
        return y < MusicTop(0) ? 0 : Overlay.AudioTracks - 1;
    }

    private static int TrackAtY(double y)
    {
        for (var track = 0; track < Overlay.MaxTracks; track++)
        {
            var top = TrackTop(track);
            if (y >= top - LaneGap / 2 && y < top + OverlayHeight + LaneGap / 2) return track;
        }
        return y < OverlaysTop ? Overlay.MaxTracks - 1 : y >= VideoTop - LaneGap ? 0 : -1;
    }

    private Overlay? OverlayAt(Point p)
    {
        if (_project is null) return null;
        var music = p.Y >= MusicTop(0) - LaneGap / 2;
        if (!music && (p.Y < OverlaysTop || p.Y >= VideoTop)) return null;
        var track = music ? MusicTrackAtY(p.Y) : TrackAtY(p.Y);
        return _project.Overlays.LastOrDefault(o => o.IsAudio == music && o.Track == track && X(o.Start) - 2 <= p.X && p.X <= X(o.End) + 2);
    }

    private int CutAt(Point p)
    {
        if (_project is null || Math.Abs(p.Y - (VideoTop + VideoHeight / 2)) > 11) return -1;
        var start = TimeSpan.Zero;
        for (var i = 0; i < _project.Segments.Count; i++)
        {
            if (i > 0 && Math.Abs(X(start) - p.X) <= 10) return i;
            start += _project.Segments[i].Length;
        }
        return -1;
    }

    private Drag EdgeAt(Point p, out int index)
    {
        index = -1;
        if (p.Y < VideoTop || p.Y >= MusicTop(0) - LaneGap / 2 || _project is null) return Drag.None;
        var (i, x1, x2) = SegmentAt(p.X);
        if (i < 0)
        {
            // just past the last segment: its right edge
            var end = X(_project.ClipsDuration);
            if (_project.Segments.Count > 0 && p.X >= end && p.X - end < EdgeGrab)
            {
                index = _project.Segments.Count - 1;
                return Drag.TrimOut;
            }
            return Drag.None;
        }
        index = i;
        var width = x2 - x1;
        if (width > EdgeGrab * 3)
        {
            if (p.X - x1 < EdgeGrab) return Drag.TrimIn;
            if (x2 - p.X < EdgeGrab) return Drag.TrimOut;
        }
        return Drag.Press;
    }

    private Drag OverlayEdge(Overlay o, Point p)
    {
        var x1 = X(o.Start);
        var x2 = X(o.End);
        if (x2 - x1 > EdgeGrab * 3)
        {
            if (p.X - x1 < EdgeGrab) return Drag.OvTrimIn;
            if (x2 - p.X < EdgeGrab) return Drag.OvTrimOut;
        }
        return Drag.OvPress;
    }

    // ================================================================ mouse

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_project is null) return;
        var p = e.GetPosition(this);
        _down = p;
        e.Handled = true;

        if (p.Y < RulerHeight)
        {
            CaptureMouse();
            _drag = Drag.Scrub;
            SeekRequested?.Invoke(Clamp(T(p.X)));
            return;
        }

        var cut = CutAt(p);
        if (cut > 0)
        {
            Select(_project.Segments[cut].Id);
            TransitionClicked?.Invoke(cut);
            return;
        }

        if (p.Y < VideoTop || p.Y >= MusicTop(0) - LaneGap / 2)
        {
            if (OverlayAt(p) is not { } o)
            {
                Select(null);
                return;
            }
            CaptureMouse();
            Select(o.Id);
            _dragOv = o;
            _drag = OverlayEdge(o, p);
            _dragOrigin = _drag == Drag.OvTrimOut ? o.End : o.Start;
            if (_drag != Drag.OvPress)
            {
                GestureStarted?.Invoke();
                _project.BeginGesture();
            }
            return;
        }

        CaptureMouse();
        var kind = EdgeAt(p, out var index);
        if (index < 0)
        {
            _drag = Drag.Scrub;
            Select(null);
            SeekRequested?.Invoke(Clamp(T(p.X)));
            return;
        }

        _dragSeg = _project.Segments[index];
        Select(_dragSeg.Id);
        if (kind is Drag.TrimIn or Drag.TrimOut)
        {
            GestureStarted?.Invoke();
            _drag = kind;
            _dragOrigin = kind == Drag.TrimIn ? _dragSeg.In : _dragSeg.Out;
            _freezeOrigin = _dragSeg.FreezeSec;
            _project.BeginGesture();
            return;
        }
        _drag = Drag.Press;
        _moveOffsetStart = X(_project.StartOf(index));
        SeekRequested?.Invoke(T(p.X));
    }

    private TimeSpan Clamp(TimeSpan t)
    {
        var d = _project?.Duration ?? TimeSpan.Zero;
        return t > d ? d : t;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        if (!IsMouseCaptured || _project is null)
        {
            if (CutAt(p) > 0) Cursor = Cursors.Hand;
            else if ((p.Y >= OverlaysTop && p.Y < VideoTop) || p.Y >= MusicTop(0) - LaneGap / 2)
                Cursor = OverlayAt(p) is { } o
                    ? OverlayEdge(o, p) is Drag.OvTrimIn or Drag.OvTrimOut ? Cursors.SizeWE : Cursors.SizeAll
                    : null;
            else
                Cursor = EdgeAt(p, out _) switch
                {
                    Drag.TrimIn or Drag.TrimOut => Cursors.SizeWE,
                    Drag.Press => Cursors.Hand,
                    _ => null,
                };
            return;
        }

        switch (_drag)
        {
            case Drag.Scrub:
                SeekRequested?.Invoke(Clamp(T(p.X)));
                break;
            case Drag.Press when Math.Abs(p.X - _down.X) > 5:
                GestureStarted?.Invoke();
                _drag = Drag.Move;
                goto case Drag.Move;
            case Drag.Move:
                _moveX = p.X;
                _dropIndex = DropIndex(p.X);
                AutoScroll(p.X);
                InvalidateVisual();
                break;
            case Drag.TrimIn or Drag.TrimOut when _dragSeg is { } seg:
                Trim(seg, p);
                break;
            case Drag.OvPress when Math.Abs(p.X - _down.X) + Math.Abs(p.Y - _down.Y) > 5 && _dragOv is { } pressed:
                GestureStarted?.Invoke();
                _project.BeginGesture();
                _drag = Drag.OvMove;
                MoveOverlay(pressed, p);
                break;
            case Drag.OvMove when _dragOv is { } ov:
                MoveOverlay(ov, p);
                AutoScroll(p.X);
                break;
            case Drag.OvTrimIn or Drag.OvTrimOut when _dragOv is { } ov:
                TrimOverlay(ov, p);
                break;
        }
    }

    /// <summary>Snaps a time to the playhead, cuts and other items' edges within a few pixels.</summary>
    private TimeSpan Snap(TimeSpan t, Guid self)
    {
        var best = t;
        var bestPx = SnapPx;
        void Try(TimeSpan c)
        {
            var d = Math.Abs(X(c) - X(t));
            if (d < bestPx)
            {
                bestPx = d;
                best = c;
            }
        }
        Try(_playhead);
        Try(TimeSpan.Zero);
        var acc = TimeSpan.Zero;
        foreach (var s in _project!.Segments)
        {
            acc += s.Length;
            Try(acc);
        }
        foreach (var o in _project.Overlays)
        {
            if (o.Id == self) continue;
            Try(o.Start);
            Try(o.End);
        }
        // Markers include music beats: cuts and items line up with the rhythm.
        foreach (var m in _project.Markers) Try(m);
        return best;
    }

    private void MoveOverlay(Overlay origin, Point p)
    {
        var current = _project!.OverlayById(origin.Id);
        if (current is null) return;
        var delta = TimeSpan.FromSeconds((p.X - _down.X) / _pxPerSec);
        var start = origin.Start + delta;
        if (start < TimeSpan.Zero) start = TimeSpan.Zero;
        var snappedStart = Snap(start, origin.Id);
        var snappedEnd = Snap(start + origin.Length, origin.Id) - origin.Length;
        start = Math.Abs((snappedStart - start).Ticks) <= Math.Abs((snappedEnd - start).Ticks) && snappedStart != start
            ? snappedStart
            : snappedEnd != start ? snappedEnd : start;
        if (start < TimeSpan.Zero) start = TimeSpan.Zero;
        var track = origin.IsAudio ? MusicTrackAtY(p.Y) : TrackAtY(p.Y);
        if (track < 0) track = current.Track;
        var updated = current with { Start = start, Track = track };
        if (updated != current) _project.ReplaceOverlay(updated, mergeUndo: true);
    }

    private void TrimOverlay(Overlay origin, Point p)
    {
        var current = _project!.OverlayById(origin.Id);
        if (current is null) return;
        var v = Snap(_dragOrigin + TimeSpan.FromSeconds((p.X - _down.X) / _pxPerSec), origin.Id);
        Overlay updated;
        if (_drag == Drag.OvTrimIn)
        {
            if (v < TimeSpan.Zero) v = TimeSpan.Zero;
            var end = current.End;
            if (v > end - Overlay.MinLength) v = end - Overlay.MinLength;
            updated = current with
            {
                Start = v, Length = end - v,
                // a sound item keeps its place in the file: trimming the start skips into it
                AudioOffset = current.IsAudio ? Math.Max(0, current.AudioOffset + (v - current.Start).TotalSeconds) : current.AudioOffset,
            };
        }
        else
        {
            if (v < current.Start + Overlay.MinLength) v = current.Start + Overlay.MinLength;
            updated = current with { Length = v - current.Start };
        }
        if (updated != current) _project.ReplaceOverlay(updated, mergeUndo: true);
    }

    private void Trim(Segment seg, Point p)
    {
        var current = _project!.Segments.FirstOrDefault(s => s.Id == seg.Id);
        if (current is null) return;
        if (current.IsFreeze)
        {
            // A still frame has no source range: its edges change how long it is held.
            var d = (p.X - _down.X) / _pxPerSec;
            var held = Math.Max(Segment.MinLength.TotalSeconds, _freezeOrigin + (_drag == Drag.TrimIn ? -d : d));
            if (Math.Abs(held - current.FreezeSec) > 0.0005) _project.Replace(current with { FreezeSec = held }, mergeUndo: true);
            return;
        }
        // Pointer movement is timeline time; the clip edge moves in source time.
        var delta = TimeSpan.FromSeconds((p.X - _down.X) / _pxPerSec * current.Speed);
        var srcLen = _sources.TryGetValue(seg.Source, out var src) && src.Duration > TimeSpan.Zero ? src.Duration : seg.Out;
        Segment updated;
        if (_drag == Drag.TrimIn)
        {
            var v = _dragOrigin + delta;
            if (v < TimeSpan.Zero) v = TimeSpan.Zero;
            if (v > current.Out - Segment.MinLength) v = current.Out - Segment.MinLength;
            updated = current with { In = v };
        }
        else
        {
            var v = _dragOrigin + delta;
            // snap the end to the playhead
            var idx = _project.IndexOf(seg.Id);
            var startT = _project.StartOf(idx);
            var endX = X(startT + TimeSpan.FromTicks((long)((v - current.In).Ticks / current.Speed)));
            if (Math.Abs(endX - X(_playhead)) < SnapPx && _playhead > startT)
                v = current.SourceAt(_playhead - startT);
            if (v > srcLen) v = srcLen;
            if (v < current.In + Segment.MinLength) v = current.In + Segment.MinLength;
            updated = current with { Out = v };
        }
        if (updated != current) _project.Replace(updated, mergeUndo: true);
    }

    private int DropIndex(double x)
    {
        var t = T(x - (_down.X - _moveOffsetStart)).TotalSeconds + _dragSeg!.Length.TotalSeconds / 2;
        var n = 0;
        var acc = 0.0;
        foreach (var s in _project!.Segments)
        {
            if (s.Id == _dragSeg.Id) continue;
            if (t < acc + s.Length.TotalSeconds / 2) return n;
            acc += s.Length.TotalSeconds;
            n++;
        }
        return n;
    }

    private void AutoScroll(double x)
    {
        if (x < 30) SetScroll(_scroll - 0.5 * VisibleSeconds * 0.05);
        else if (x > ActualWidth - 30) SetScroll(_scroll + 0.5 * VisibleSeconds * 0.05);
        else return;
        ViewChanged?.Invoke();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag == Drag.Move && _dragSeg is { } seg && _dropIndex >= 0 && _project is not null)
        {
            var old = _project.IndexOf(seg.Id);
            if (_dropIndex != old) _project.Move(seg.Id, _dropIndex);
            SeekRequested?.Invoke(_project.StartOf(_project.IndexOf(seg.Id)));
        }
        else if (_drag == Drag.OvPress && _dragOv is { } ov && (_playhead < ov.Start || _playhead >= ov.End))
        {
            // Bring the item into view so it can be edited in the frame.
            SeekRequested?.Invoke(Clamp(T(e.GetPosition(this).X)));
        }
        EndGesture();
        ReleaseMouseCapture();
    }

    private void EndGesture()
    {
        _drag = Drag.None;
        _dragSeg = null;
        _dragOv = null;
        _dropIndex = -1;
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag != Drag.None) EndGesture();
    }

    /// <summary>Right click on an item (selected first) or on empty space; the owner shows the menu.</summary>
    public event Action<Point>? ContextRequested;

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (_project is null) return;
        var p = e.GetPosition(this);
        if (OverlayAt(p) is { } o) Select(o.Id);
        else if (p.Y >= VideoTop && EdgeAt(p, out var i) != Drag.None && i >= 0) Select(_project.Segments[i].Id);
        else Select(null);
        ContextRequested?.Invoke(p);
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            ZoomTo(_pxPerSec * (e.Delta > 0 ? 1.25 : 0.8), e.GetPosition(this).X);
        else
        {
            SetScroll(_scroll - Math.Sign(e.Delta) * VisibleSeconds * 0.12);
            ViewChanged?.Invoke();
        }
        e.Handled = true;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        ClampScroll();
        ViewChanged?.Invoke();
    }
}
