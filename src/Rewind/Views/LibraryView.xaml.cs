using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Rewind.Services;
using Rewind.Utilities;

namespace Rewind.Views;

/// <summary>Library page: a responsive grid of saved clips with open / reveal / rename / delete.</summary>
public partial class LibraryView : UserControl, IDisposable
{
    public static readonly DependencyProperty CardColumnsProperty = DependencyProperty.Register(
        nameof(CardColumns), typeof(int), typeof(LibraryView), new PropertyMetadata(3));

    private const double MinCardWidth = 230;
    private const double CardGap = 14;

    private readonly AppSettings _settings;

    public LibraryView(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        Library = new ClipLibrary(settings);
        ClipsList.ItemsSource = Library.Clips;
        Library.Clips.CollectionChanged += OnClipsChanged;
        UpdateHeader();
    }

    /// <summary>The underlying clip collection (newest first).</summary>
    public ClipLibrary Library { get; }

    public int CardColumns
    {
        get => (int)GetValue(CardColumnsProperty);
        set => SetValue(CardColumnsProperty, value);
    }

    /// <summary>Re-targets to settings.ClipsFolder if it changed, then rescans the folder.</summary>
    public void Refresh()
    {
        var before = Library.Folder;
        Library.SetFolder(_settings.ClipsFolder);
        if (string.Equals(before, Library.Folder, StringComparison.OrdinalIgnoreCase)) Library.Rescan();
        UpdateHeader();
    }

    public void Dispose()
    {
        Library.Clips.CollectionChanged -= OnClipsChanged;
        Library.Dispose();
    }

    // ---------------------------------------------------------------- layout

    private void OnClipsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateHeader();

    private void UpdateHeader()
    {
        var n = Library.Clips.Count;
        CountText.Text = n == 0
            ? Library.Folder
            : $"{n} {TimeFormat.Plural(n, "клип", "клипа", "клипов")}  ·  {TimeFormat.Size(Library.TotalBytes)}  ·  {Library.Folder}";
        EmptyState.Visibility = n == 0 ? Visibility.Visible : Visibility.Collapsed;
        Scroller.Visibility = n == 0 ? Visibility.Collapsed : Visibility.Visible;
        CountText.ToolTip = Library.Folder;
        // Word joiners keep a hotkey such as "Alt+X" on one line.
        var hotkey = _settings.Hotkey.Replace("+", "⁠+⁠");
        EmptyHint.Text =
            $"Rewind непрерывно хранит последние {TimeFormat.BufferLength(_settings.BufferSeconds)} экрана и звука. " +
            $"Нажмите {hotkey}, и этот отрезок сохранится в клип, который сразу появится здесь.";
    }

    private void OnScrollerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Each card carries a right margin of CardGap, so the usable width includes one extra gap.
        var width = e.NewSize.Width - 10; // leave room for the scrollbar
        CardColumns = Math.Max(1, (int)((width + CardGap) / (MinCardWidth + CardGap)));
    }

    private void OnThumbSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not FrameworkElement thumb || !e.WidthChanged) return;
        var w = e.NewSize.Width;
        thumb.Height = Math.Round(w * 9 / 16);
        // Round only the top corners: the clip rectangle extends past the bottom edge.
        thumb.Clip = new RectangleGeometry(new Rect(0, 0, w, thumb.Height + 12), 11, 11);
    }

    // ---------------------------------------------------------------- opening

    private void OnThumbClick(object sender, MouseButtonEventArgs e)
    {
        if (ClipOf(sender) is { } clip) OpenClip(clip);
        e.Handled = true;
    }

    private void OnCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && ClipOf(sender) is { } clip)
        {
            OpenClip(clip);
            e.Handled = true;
        }
    }

    private void OpenClip(ClipItem clip)
    {
        if (!File.Exists(clip.Path))
        {
            ShowNotice($"Файл «{clip.FileName}» больше не существует.");
            Library.Rescan();
            return;
        }
        PlayerWindow.Open(clip.Path, _settings, Window.GetWindow(this));
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Library.Folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Library.Folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Logger.Warn($"Open clips folder failed: {ex.Message}");
            ShowNotice("Не удалось открыть папку: " + ex.Message);
        }
    }

    // ---------------------------------------------------------------- context menu

    private void OnMenuOpen(object sender, RoutedEventArgs e)
    {
        if (ClipOf(sender) is { } clip) OpenClip(clip);
    }

    private void OnMenuEdit(object sender, RoutedEventArgs e)
    {
        if (ClipOf(sender) is { } clip && File.Exists(clip.Path))
            EditorWindow.Open(_settings, Window.GetWindow(this), clip.Path);
    }

    private void OnOpenEditor(object sender, RoutedEventArgs e) => EditorWindow.Open(_settings, Window.GetWindow(this));

    private void OnMenuReveal(object sender, RoutedEventArgs e)
    {
        if (ClipOf(sender) is not { } clip) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{clip.Path}\"") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Logger.Warn($"Reveal clip failed: {ex.Message}");
            ShowNotice("Не удалось открыть проводник: " + ex.Message);
        }
    }

    private void OnMenuRename(object sender, RoutedEventArgs e)
    {
        if (ClipOf(sender) is not { } clip) return;
        var dialog = new LibraryRenameDialog(clip.Title, newTitle =>
        {
            try
            {
                Library.Rename(clip, newTitle);
                return null;
            }
            catch (IOException ex)
            {
                return ex.Message;
            }
        })
        { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();
    }

    private void OnMenuDelete(object sender, RoutedEventArgs e)
    {
        if (ClipOf(sender) is not { } clip) return;
        try
        {
            Library.Delete(clip);
            ShowNotice($"Клип «{clip.Title}» перемещён в корзину.");
        }
        catch (IOException ex)
        {
            ShowNotice(ex.Message);
        }
    }

    private void ShowNotice(string text)
    {
        NoticeText.Text = text;
        Notice.Visibility = Visibility.Visible;
    }

    private void OnCloseNotice(object sender, RoutedEventArgs e) => Notice.Visibility = Visibility.Collapsed;

    private static ClipItem? ClipOf(object sender)
    {
        // The context menu is shared between cards, so resolve the clip from the card it was opened on.
        if (sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement target } })
            return target.DataContext as ClipItem;
        return (sender as FrameworkElement)?.DataContext as ClipItem;
    }
}
