using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Shell;

namespace Rewind.Views;

/// <summary>
/// Replaces the system title bar with the app's own: the content draws to the top edge, a caption strip
/// stays draggable, and Windows keeps snap, resize, shadow and (on Windows 11) rounded corners.
/// </summary>
public static class WindowFrame
{
    public const double CaptionHeight = 40;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void Apply(Window window)
    {
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = CaptionHeight,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0, 0, 0, 1), // keeps the DWM drop shadow
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            var on = 1;
            DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)); // dark frame for the shadow/border
            var round = 2;
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int)); // DWMWCP_ROUND (Windows 11)
            var border = 0x002C2A2A;                                // graphite hairline (#2A2A2C as BGR)
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));
        };

        // A maximized chrome window overhangs the screen by the resize border; pad it back in.
        void UpdatePadding() => window.BorderThickness = window.WindowState == WindowState.Maximized
            ? new Thickness(7)
            : new Thickness(0);
        window.StateChanged += (_, _) => UpdatePadding();
        UpdatePadding();
    }

    /// <summary>Minimise / maximise / close buttons for the top-right corner of a framed window.</summary>
    public static FrameworkElement CreateCaptionButtons(Window window, bool canMaximize = true, Action? onClose = null)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
        };

        Button Make(string glyph, string tip, string styleKey, RoutedEventHandler click)
        {
            var b = new Button { Content = glyph, ToolTip = tip, Style = (Style)Application.Current.FindResource(styleKey) };
            b.Click += click;
            WindowChrome.SetIsHitTestVisibleInChrome(b, true);
            AutomationProperties(b, tip);
            panel.Children.Add(b);
            return b;
        }

        Make("", "Свернуть", "CaptionButton", (_, _) => window.WindowState = WindowState.Minimized);
        if (canMaximize)
        {
            var max = Make("", "Развернуть", "CaptionButton", (_, _) =>
                window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
            void Sync()
            {
                var maximized = window.WindowState == WindowState.Maximized;
                max.Content = maximized ? "" : "";
                max.ToolTip = maximized ? "Свернуть в окно" : "Развернуть";
            }
            window.StateChanged += (_, _) => Sync();
            Sync();
        }
        Make("", "Закрыть", "CloseCaptionButton", (_, _) =>
        {
            if (onClose is not null) onClose();
            else window.Close();
        });
        return panel;
    }

    private static void AutomationProperties(UIElement element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);
}
