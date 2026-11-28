using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Rewind.Views;

/// <summary>Small dark dialog that asks for a new clip name. <c>apply</c> returns an error message or null on success.</summary>
public sealed class LibraryRenameDialog : Window
{
    private readonly Func<string, string?> _apply;
    private readonly TextBox _box;
    private readonly TextBlock _error;

    public LibraryRenameDialog(string currentTitle, Func<string, string?> apply)
    {
        _apply = apply;
        Title = "Переименовать клип";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = (Brush)FindResource("SurfaceBrush");
        Foreground = (Brush)FindResource("TextBrush");
        FontFamily = (FontFamily)FindResource("UiFont");

        _box = new TextBox { Text = currentTitle, Margin = new Thickness(0, 8, 0, 0) };
        _error = new TextBlock
        {
            Foreground = (Brush)FindResource("AccentBrush"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed,
        };
        var ok = new Button { Content = "Переименовать", Style = (Style)FindResource("AccentButton"), IsDefault = true,
                              Margin = new Thickness(8, 0, 0, 0) };
        var cancel = new Button { Content = "Отмена", IsCancel = true };
        ok.Click += (_, _) => Apply();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                                       Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);

        var root = new StackPanel { Margin = new Thickness(20, 0, 20, 20) };
        root.Children.Add(new TextBlock { Text = "Новое название", Style = (Style)FindResource("Muted") });
        root.Children.Add(_box);
        root.Children.Add(_error);
        root.Children.Add(buttons);

        // Own caption instead of the system title bar: title on the left, close button on the right.
        WindowFrame.Apply(this);
        var caption = new Grid { Height = WindowFrame.CaptionHeight };
        caption.Children.Add(new TextBlock
        {
            Text = Title, Margin = new Thickness(20, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13.5, FontWeight = FontWeights.Medium,
        });
        var close = new Button { Content = "\uE8BB", ToolTip = "Закрыть", Style = (Style)FindResource("CloseCaptionButton"),
                                 HorizontalAlignment = HorizontalAlignment.Right, IsCancel = false };
        close.Click += (_, _) => Close();
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        caption.Children.Add(close);

        var shell = new DockPanel();
        DockPanel.SetDock(caption, Dock.Top);
        shell.Children.Add(caption);
        shell.Children.Add(root);
        Content = new Border
        {
            Child = shell, BorderBrush = (Brush)FindResource("CardBorderBrush"), BorderThickness = new Thickness(1),
        };

        _box.TextChanged += (_, _) => _error.Visibility = Visibility.Collapsed;
        Loaded += (_, _) =>
        {
            _box.Focus();
            _box.SelectAll();
            Keyboard.Focus(_box);
        };
    }

    private void Apply()
    {
        var error = _apply(_box.Text);
        if (error is null)
        {
            DialogResult = true;
            return;
        }
        _error.Text = error;
        _error.Visibility = Visibility.Visible;
    }
}
