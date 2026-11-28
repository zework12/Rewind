using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Rewind.Views;

/// <summary>Small click-through notification in the top-right corner that never takes focus from a game.</summary>
public partial class ToastWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTransparent = 0x00000020;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int index, int value);

    private static ToastWindow? _current;
    private readonly DispatcherTimer _timer;

    private ToastWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _timer.Tick += (_, _) => FadeOut();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, GwlExStyle, GetWindowLong(hwnd, GwlExStyle) | WsExNoActivate | WsExToolWindow | WsExTransparent);
        };
    }

    public static void Show(string title, string body, bool isError = false, bool sticky = false)
    {
        var w = _current ??= new ToastWindow();
        w.TitleText.Text = title;
        w.BodyText.Text = body;
        w.BodyText.Visibility = string.IsNullOrEmpty(body) ? Visibility.Collapsed : Visibility.Visible;
        w.Dot.Background = isError ? Brushes.Orange : (Brush)w.FindResource("AccentBrush");
        w.BeginAnimation(OpacityProperty, null);
        w.Opacity = 1;
        if (!w.IsVisible) w.Show();
        w.UpdateLayout();
        var area = SystemParameters.WorkArea;
        w.Left = area.Right - w.ActualWidth - 8;
        w.Top = area.Top + 8;
        w._timer.Stop();
        if (!sticky) w._timer.Start();
    }

    private void FadeOut()
    {
        _timer.Stop();
        var anim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(350));
        anim.Completed += (_, _) =>
        {
            if (Opacity < 0.01) Hide();
        };
        BeginAnimation(OpacityProperty, anim);
    }
}
