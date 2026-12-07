using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Rewind.Services;

namespace Rewind.Views;

/// <summary>
/// Small status badge in a corner over games: running recording with its time, muted microphone,
/// and short confirmations (marker, screenshot). Click-through and kept out of the recording.
/// </summary>
public sealed class IndicatorWindow : Window
{
    private static IndicatorWindow? _current;

    private readonly ReplayController _controller;
    private readonly StackPanel _rows = new();
    private readonly DispatcherTimer _timer;
    private string? _flash;
    private long _flashUntil;

    private IndicatorWindow(ReplayController controller)
    {
        _controller = controller;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000;
        Top = -32000;
        FontFamily = (FontFamily)FindResource("UiFont");
        UseLayoutRounding = true;
        Content = _rows;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => Refresh();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x08000000 | 0x80 | 0x20 | 0x80000);
            SetWindowDisplayAffinity(hwnd, 0x11);
        };
        SizeChanged += (_, _) => Place();
    }

    private static IndicatorWindow Of(ReplayController c) => _current ??= new IndicatorWindow(c);

    /// <summary>Re-reads the state (recording, microphone) and shows or hides the badge.</summary>
    public static void Update(ReplayController c) => Of(c).Refresh();

    /// <summary>Shows a short message for a moment; falls back to a notification when the badge is switched off.</summary>
    public static void Flash(ReplayController c, string text, string? detail = null)
    {
        if (!c.Settings.IndicatorEnabled)
        {
            ToastWindow.Show(text, detail ?? "");
            return;
        }
        var w = Of(c);
        w._flash = text;
        w._flashUntil = Environment.TickCount64 + 1800;
        w.Refresh();
    }

    private void Refresh()
    {
        var s = _controller.Settings;
        var items = new List<(Brush Dot, string Text)>();
        if (s.IndicatorEnabled)
        {
            if (_controller.Recorder.FullRecordingStarted is { } started)
            {
                var t = DateTime.Now - started;
                items.Add(((Brush)FindResource("AccentBrush"), $"Запись  {(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"));
            }
            if (!s.MicEnabled && s.MicHotkeyEnabled) items.Add(((Brush)FindResource("VoiceBrush"), "Микрофон выключен"));
            if (_flash is not null && Environment.TickCount64 < _flashUntil) items.Add(((Brush)FindResource("TextBrush"), _flash));
            else _flash = null;
        }

        _rows.Children.Clear();
        foreach (var (dot, text) in items)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = dot, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            line.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 13,
                Foreground = (Brush)FindResource("TextBrush"),
                FontFamily = text.StartsWith("Запись") ? (FontFamily)FindResource("MonoFont") : FontFamily,
                VerticalAlignment = VerticalAlignment.Center,
            });
            _rows.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xD9, 0x0F, 0x0F, 0x10)),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 5, 12, 5),
                Margin = new Thickness(0, 0, 0, 4),
                HorizontalAlignment = s.IndicatorCorner.EndsWith("right") ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Child = line,
            });
        }

        if (items.Count == 0)
        {
            _timer.Stop();
            if (IsVisible) Hide();
            return;
        }
        if (!IsVisible) Show();
        _timer.Start();
        Place();
    }

    private void Place()
    {
        if (!IsVisible) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        var fg = GetForegroundWindow();
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(fg != IntPtr.Zero ? fg : hwnd, 2), ref info)) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var w = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
        var h = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
        var m = (int)(12 * dpi.DpiScaleX);
        var r = info.Monitor;
        var corner = _controller.Settings.IndicatorCorner;
        var x = corner.EndsWith("right") ? r.Right - w - m : r.Left + m;
        var y = corner.StartsWith("bottom") ? r.Bottom - h - m : r.Top + m;
        // Below the statistics when both use the same corner.
        if (_controller.Settings.StatsVisible && corner == _controller.Settings.StatsCorner)
            y += corner.StartsWith("bottom") ? -(int)(48 * dpi.DpiScaleY) : (int)(48 * dpi.DpiScaleY);
        SetWindowPos(hwnd, new IntPtr(-1), x, y, 0, 0, 0x0001 | 0x0010);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect32 { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect32 Monitor; public Rect32 Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
