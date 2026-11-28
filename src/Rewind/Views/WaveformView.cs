using NAudio.Wave;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Rewind.Views;

/// <summary>
/// Per-track waveform in the player: mirrored peak bars on a dB scale, the trimmed range, and the playhead.
/// Clicking or dragging on it seeks.
/// </summary>
public sealed class WaveformView : FrameworkElement
{
    private const double FloorDb = -54;

    private float[]? _peaks;
    private double _playhead;
    private double _trimFrom;
    private double _trimTo = 1;
    private bool _dimmed;
    private readonly Brush _bars;
    private readonly Brush _barsDim;
    private readonly Brush _playheadBrush;
    private readonly Brush _outsideTrim;
    private readonly Pen _baseline;

    public WaveformView(Brush color, Brush playhead, Brush line)
    {
        _bars = color.CloneCurrentValue();
        _bars.Opacity = 0.85;
        _bars.Freeze();
        _barsDim = color.CloneCurrentValue();
        _barsDim.Opacity = 0.3;
        _barsDim.Freeze();
        _playheadBrush = playhead;
        _outsideTrim = new SolidColorBrush(Color.FromArgb(0x8C, 0x14, 0x14, 0x15));
        _outsideTrim.Freeze();
        _baseline = new Pen(line, 1);
        _baseline.Freeze();
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
    }

    /// <summary>Raised with the clicked position as a fraction 0..1 of the clip.</summary>
    public event Action<double>? SeekRequested;

    public float[]? Peaks
    {
        get => _peaks;
        set
        {
            _peaks = value;
            InvalidateVisual();
        }
    }

    public void SetPlayhead(double fraction)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        if (Math.Abs(fraction - _playhead) * ActualWidth < 0.5) return; // no visible change
        _playhead = fraction;
        InvalidateVisual();
    }

    public void SetTrim(double from, double to)
    {
        _trimFrom = Math.Clamp(from, 0, 1);
        _trimTo = Math.Clamp(to, 0, 1);
        InvalidateVisual();
    }

    public void SetDimmed(bool dimmed)
    {
        if (_dimmed == dimmed) return;
        _dimmed = dimmed;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // whole area clickable
        var mid = Math.Round(h / 2) + 0.5;
        dc.DrawLine(_baseline, new Point(0, mid), new Point(w, mid));

        if (_peaks is { Length: > 0 } peaks)
        {
            const double bar = 2;
            const double gap = 1;
            var columns = (int)(w / (bar + gap));
            var brush = _dimmed ? _barsDim : _bars;
            for (var c = 0; c < columns; c++)
            {
                // Max over the source bins that fall into this column.
                var a = c * peaks.Length / columns;
                var b = Math.Max(a + 1, (c + 1) * peaks.Length / columns);
                float p = 0;
                for (var i = a; i < b && i < peaks.Length; i++) p = Math.Max(p, peaks[i]);
                var level = p <= 0 ? 0 : Math.Clamp((20 * Math.Log10(p) - FloorDb) / -FloorDb, 0, 1);
                var half = Math.Max(0.5, level * (h / 2 - 1));
                dc.DrawRectangle(brush, null, new Rect(c * (bar + gap), mid - half, bar, half * 2));
            }
        }

        if (_trimFrom > 0) dc.DrawRectangle(_outsideTrim, null, new Rect(0, 0, _trimFrom * w, h));
        if (_trimTo < 1) dc.DrawRectangle(_outsideTrim, null, new Rect(_trimTo * w, 0, (1 - _trimTo) * w, h));

        var x = Math.Round(_playhead * w);
        dc.DrawRectangle(_playheadBrush, null, new Rect(Math.Min(x, w - 2), 0, 2, h));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        CaptureMouse();
        RaiseSeek(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsMouseCaptured) RaiseSeek(e.GetPosition(this).X);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        ReleaseMouseCapture();
    }

    private void RaiseSeek(double x)
    {
        if (ActualWidth > 0) SeekRequested?.Invoke(Math.Clamp(x / ActualWidth, 0, 1));
    }

    /// <summary>
    /// Reads a 32-bit float WAV (as written by the player's track extraction) and returns <paramref name="bins"/>
    /// peak values (0..1), one per equal slice of the file.
    /// </summary>
    public static float[] ComputePeaks(string wavPath, int bins, CancellationToken ct)
    {
        using var reader = new NAudio.Wave.WaveFileReader(wavPath);
        var frames = reader.SampleCount;                    // per channel
        var channels = reader.WaveFormat.Channels;
        var peaks = new float[bins];
        if (frames <= 0) return peaks;
        var provider = reader.ToSampleProvider();
        var buffer = new float[48000 * channels];
        long frame = 0;
        int read;
        while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < read; i++)
            {
                var bin = (int)Math.Min(bins - 1, (frame + i / channels) * bins / frames);
                var v = Math.Abs(buffer[i]);
                if (v > peaks[bin]) peaks[bin] = v;
            }
            frame += read / channels;
        }
        return peaks;
    }
}
