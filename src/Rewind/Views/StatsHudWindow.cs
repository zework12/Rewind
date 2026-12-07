using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Rewind.Services;
using Rewind.Services.Stats;

namespace Rewind.Views;

/// <summary>
/// Statistics in a corner of the screen over games: click-through, never takes focus,
/// and hidden from screen capture so it does not end up in replays.
/// </summary>
public sealed class StatsHudWindow : Window
{
    private static StatsHudWindow? _current;

    private readonly ReplayController _controller;
    private readonly Border _card;
    private readonly Grid _grid;
    private string _layoutKey = "";
    private readonly Dictionary<string, TextBlock> _values = new();
    private int _tick;

    private StatsHudWindow(ReplayController controller)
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
        FontFamily = (FontFamily)FindResource("MonoFont");
        UseLayoutRounding = true;

        _grid = new Grid();
        _card = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 10, 6), Child = _grid };
        Content = _card;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, GwlExStyle, GetWindowLong(hwnd, GwlExStyle) | WsExNoActivate | WsExToolWindow | WsExTransparent | WsExLayered);
            SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
        };
        SizeChanged += (_, _) => Place();
    }

    /// <summary>Shows or hides the counter according to the settings.</summary>
    public static void Sync(ReplayController controller)
    {
        if (controller.Settings.StatsVisible)
        {
            var w = _current ??= new StatsHudWindow(controller);
            if (!w.IsVisible)
            {
                StatsSampler.Instance.Updated += w.OnUpdated;
                StatsSampler.Instance.Acquire(w);
                w.Show();
            }
            w.Rebuild();
        }
        else if (_current is { IsVisible: true } w)
        {
            StatsSampler.Instance.Updated -= w.OnUpdated;
            StatsSampler.Instance.Release(w);
            w.Hide();
        }
    }

    public static void Toggle(ReplayController controller)
    {
        var s = controller.Settings.Clone();
        s.StatsVisible = !s.StatsVisible;
        controller.ApplySettings(s);
    }

    /// <summary>Metric keys shown for the current mode.</summary>
    public static IReadOnlyList<string> Selected(AppSettings s) => s.StatsMode switch
    {
        "extended" => StatMetrics.Extended,
        "custom" => s.StatsCustom,
        _ => StatMetrics.Basic,
    };

    private void OnUpdated() => Dispatcher.InvokeAsync(Refresh);

    private void Rebuild()
    {
        var s = _controller.Settings;
        var keys = Selected(s).Where(k => StatMetrics.Find(k) is not null).ToList();
        var key = string.Join(",", keys) + s.StatsLayout + s.StatsSize + s.StatsColor + s.StatsBackground;
        _card.Background = new SolidColorBrush(Color.FromArgb((byte)(s.StatsBackground * 2.55), 0x0F, 0x0F, 0x10));
        if (key == _layoutKey)
        {
            Place();
            return;
        }
        _layoutKey = key;
        _grid.Children.Clear();
        _grid.RowDefinitions.Clear();
        _grid.ColumnDefinitions.Clear();
        _values.Clear();

        var size = s.StatsSize switch { "small" => 11.0, "large" => 17.0, _ => 13.0 };
        var color = new SolidColorBrush(s.StatsColor switch
        {
            "green" => Color.FromRgb(0x76, 0xE0, 0x7A),
            "yellow" => Color.FromRgb(0xF2, 0xD3, 0x5B),
            "cyan" => Color.FromRgb(0x6F, 0xD6, 0xF2),
            _ => Color.FromRgb(0xF2, 0xF2, 0xF2),
        });
        var dim = new SolidColorBrush(Color.FromArgb(0xA8, color.Color.R, color.Color.G, color.Color.B));
        var row = s.StatsLayout != "column";

        for (var i = 0; i < keys.Count; i++)
        {
            var m = StatMetrics.Find(keys[i])!;
            var label = new TextBlock { Text = m.Short, FontSize = size * 0.85, Foreground = dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            var value = new TextBlock { Text = "…", FontSize = size, Foreground = color, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            _values[m.Key] = value;
            if (row)
            {
                var pair = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(i == 0 ? 0 : 14, 0, 0, 0) };
                pair.Children.Add(label);
                pair.Children.Add(value);
                _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(pair, i);
                _grid.Children.Add(pair);
            }
            else
            {
                if (i == 0)
                {
                    _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = size * 5 });
                }
                _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                label.Margin = new Thickness(0, 1, 14, 1);
                value.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetRow(label, i);
                Grid.SetRow(value, i);
                Grid.SetColumn(value, 1);
                _grid.Children.Add(label);
                _grid.Children.Add(value);
            }
        }
        Refresh();
        Place();
    }

    private void Refresh()
    {
        var values = StatsSampler.Instance.Values;
        foreach (var (k, tb) in _values) tb.Text = values.TryGetValue(k, out var v) ? v : "—";
        // Games sometimes put themselves above other topmost windows; take the place back now and then.
        if (++_tick % 4 == 0) Place();
    }

    private void Place()
    {
        if (!IsVisible) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        var fg = GetForegroundWindow();
        var mon = MonitorFromWindow(fg != IntPtr.Zero ? fg : hwnd, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(mon, ref info)) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var w = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
        var h = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
        var margin = (int)(12 * dpi.DpiScaleX);
        var r = info.Monitor;
        var corner = _controller.Settings.StatsCorner;
        var x = corner.EndsWith("left") ? r.Left + margin : r.Right - w - margin;
        var y = corner.StartsWith("bottom") ? r.Bottom - h - margin : r.Top + margin;
        SetWindowPos(hwnd, new IntPtr(-1), x, y, 0, 0, 0x0001 | 0x0010); // NOSIZE | NOACTIVATE
    }

    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTransparent = 0x00000020;
    private const int WsExLayered = 0x00080000;
    private const uint WdaExcludeFromCapture = 0x11;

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
