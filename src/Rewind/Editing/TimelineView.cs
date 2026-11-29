using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Rewind.Editing;

/// <summary>
/// The editor timeline: ruler, a picture lane with thumbnails and three audio lanes with waveforms.
/// Draws only the visible window. Click selects and seeks, dragging a segment reorders it,
/// dragging its edge trims it, Ctrl+wheel zooms, wheel scrolls.
/// </summary>
public sealed class TimelineView : FrameworkElement
{
    public const double RulerHeight = 26;
    public const double VideoHeight = 64;
    public const double AudioHeight = 52;
    public const double LaneGap = 6;
    public const double EdgeGrab = 7;

    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly Typeface UiFace = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiMedium = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);
    private static readonly Typeface MonoFace = new(new FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private readonly Brush _surface;
    private readonly Brush _surface2;
    private readonly Brush _surface3;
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

    private EditProject? _project;
    private IReadOnlyDictionary<string, MediaSource> _sources = new Dictionary<string, MediaSource>();
    private double _pxPerSec = 20;
    private double _scroll; // seconds at the left edge
    private Guid? _selected;
    private TimeSpan _playhead;

    // gesture state
    private enum Drag { None, Scrub, Press, Move, TrimIn, TrimOut }
    private Drag _drag;
    private Point _down;
    private Segment? _dragSeg;
    private TimeSpan _dragOrigin;
    private double _moveX;
    private int _dropIndex = -1;

    public TimelineView(Func<string, Brush> res)
    {
        _surface = res("SurfaceBrush");
        _surface2 = res("Surface2Brush");
        _surface3 = res("Surface3Brush");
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

    public static double TotalHeight => RulerHeight + LaneGap + VideoHeight + Lanes.Count * (LaneGap + AudioHeight) + LaneGap;

    public static double LaneTop(int row) => row == 0
        ? RulerHeight + LaneGap
        : RulerHeight + LaneGap + VideoHeight + LaneGap + (row - 1) * (AudioHeight + LaneGap);

    public event Action<TimeSpan>? SeekRequested;
    public event Action<Guid?>? SelectionChanged;
    public event Action? ViewChanged;
    /// <summary>A drag gesture is starting; the owner should pause playback.</summary>
    public event Action? GestureStarted;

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
        if (_selected is { } id && _project?.IndexOf(id) < 0) Select(null);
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
        // lane backgrounds
        for (var row = 0; row <= Lanes.Count; row++)
        {
            var top = LaneTop(row);
            var lh = row == 0 ? VideoHeight : AudioHeight;
            dc.DrawRectangle(_surface, null, new Rect(0, top, w, lh));
        }

        if (_project is null) return;
        var segs = _project.Segments;
        var start = TimeSpan.Zero;
        for (var i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            var x1 = X(start);
            var x2 = X(start + s.Length);
            start += s.Length;
            if (x2 < -2 || x1 > w + 2) continue;
            var dim = _drag == Drag.Move && _dragSeg?.Id == s.Id;
            if (dim) dc.PushOpacity(0.35);
            DrawSegment(dc, s, x1, x2, w);
            if (dim) dc.Pop();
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
                dc.DrawRectangle(_accent, null, new Rect(dropX - 1, RulerHeight, 2, h - RulerHeight));
            }
        }

        if (segs.Count == 0)
        {
            var ft = Text("Перетащите клипы сюда или нажмите «Добавить клип»", UiFace, 13, _muted);
            dc.DrawText(ft, new Point(Math.Max(16, (w - ft.Width) / 2), LaneTop(0) + (VideoHeight - ft.Height) / 2));
        }
    }

    private double _moveOffsetStart;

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
        for (var t = first; t <= _scroll + w / _pxPerSec + minor; t += minor)
        {
            var x = Math.Round((t - _scroll) * _pxPerSec) + 0.5;
            var major = Math.Abs(t / step - Math.Round(t / step)) < 1e-6;
            dc.DrawLine(_tick, new Point(x, major ? 14 : 20), new Point(x, RulerHeight));
            if (major)
            {
                var label = Text(Label(t, step), MonoFace, 10.5, _faint);
                dc.DrawText(label, new Point(x + 4, 4));
            }
        }
        dc.DrawLine(_line, new Point(0, RulerHeight - 0.5), new Point(w, RulerHeight - 0.5));
    }

    private static string Label(double t, double step)
    {
        var ts = TimeSpan.FromSeconds(t);
        var core = ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}" : $"{ts.Minutes}:{ts.Seconds:00}";
        return step < 1 ? $"{core}.{ts.Milliseconds / 100}" : core;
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
                var srcT = s.In.TotalSeconds + (tx + tw / 2 - left) / _pxPerSec;
                var idx = (int)Math.Clamp(Math.Round(srcT / MediaSource.ThumbInterval), 0, thumbs.Count - 1);
                dc.DrawImage(thumbs[idx], new Rect(tx, vr.Top, tw, th));
            }
        }
        if (width > 40 && src is not null)
        {
            var title = Text(src.Title, UiMedium, 11.5, _text);
            title.MaxTextWidth = Math.Max(10, width - 16);
            title.MaxLineCount = 1;
            title.Trimming = TextTrimming.CharacterEllipsis;
            var len = Text(Length(s.Length), MonoFace, 10.5, _muted);
            var chipW = Math.Min(width - 8, Math.Max(title.Width, len.Width) + 12);
            var chipX = Math.Max(left + 4, Math.Min(4, left + width - chipW - 4));
            dc.DrawRoundedRectangle(_chip, null, new Rect(chipX, vr.Top + 4, chipW, 36), 4, 4);
            dc.DrawText(title, new Point(chipX + 6, vr.Top + 6));
            dc.DrawText(len, new Point(chipX + 6, vr.Top + 22));
        }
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
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            const double step = 2;
            var from = Math.Max(left, Math.Floor(visLeft));
            var to = Math.Min(left + width, visRight);
            for (var x = from; x < to; x += step)
            {
                var t0 = s.In.TotalSeconds + (x - left) / _pxPerSec;
                var t1 = t0 + step / _pxPerSec;
                var a = (int)(t0 * MediaSource.PeaksPerSecond);
                var b = Math.Max(a + 1, (int)(t1 * MediaSource.PeaksPerSecond));
                float p = 0;
                for (var i = Math.Max(0, a); i < b && i < peaks.Length; i++) if (peaks[i] > p) p = peaks[i];
                var v = p * gain;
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

    private Drag EdgeAt(Point p, out int index)
    {
        index = -1;
        if (p.Y < RulerHeight || _project is null) return Drag.None;
        var (i, x1, x2) = SegmentAt(p.X);
        if (i < 0)
        {
            // just past the last segment: its right edge
            var end = X(_project.Duration);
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

    // ================================================================ mouse

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_project is null) return;
        var p = e.GetPosition(this);
        _down = p;
        CaptureMouse();
        e.Handled = true;

        if (p.Y < RulerHeight)
        {
            _drag = Drag.Scrub;
            SeekRequested?.Invoke(T(p.X));
            return;
        }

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
        }
    }

    private void Trim(Segment seg, Point p)
    {
        var current = _project!.Segments.FirstOrDefault(s => s.Id == seg.Id);
        if (current is null) return;
        var delta = TimeSpan.FromSeconds((p.X - _down.X) / _pxPerSec);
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
            var endX = X(_project.StartOf(idx) + (v - current.In));
            if (Math.Abs(endX - X(_playhead)) < 8 && _playhead > _project.StartOf(idx))
                v = current.In + (_playhead - _project.StartOf(idx));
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
        _drag = Drag.None;
        _dragSeg = null;
        _dropIndex = -1;
        ReleaseMouseCapture();
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag == Drag.None) return;
        _drag = Drag.None;
        _dragSeg = null;
        _dropIndex = -1;
        InvalidateVisual();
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
