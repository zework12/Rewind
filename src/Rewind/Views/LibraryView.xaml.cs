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

/// <summary>A saved project as a card on the home page.</summary>
public sealed class ProjectCard
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required string Subtitle { get; init; }
    public required string DurationText { get; init; }
    public System.Windows.Media.ImageSource? Thumb { get; init; }
}

/// <summary>
/// Home page: «Создать проект», the saved projects and the replays. A replay opens straight in the editor as a new
/// project; the context menus rename, duplicate, reveal or delete.
/// </summary>
public partial class LibraryView : UserControl, IDisposable
{
    public static readonly DependencyProperty CardColumnsProperty = DependencyProperty.Register(
        nameof(CardColumns), typeof(int), typeof(LibraryView), new PropertyMetadata(3));
    public static readonly DependencyProperty ProjectColumnsProperty = DependencyProperty.Register(
        nameof(ProjectColumns), typeof(int), typeof(LibraryView), new PropertyMetadata(4));

    public int ProjectColumns
    {
        get => (int)GetValue(ProjectColumnsProperty);
        set => SetValue(ProjectColumnsProperty, value);
    }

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
        RefreshProjects();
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
        ClipsList.Visibility = n == 0 ? Visibility.Collapsed : Visibility.Visible;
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
        ProjectColumns = Math.Max(1, (int)((width + CardGap) / (190 + CardGap)));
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
            ShowNotice($"Файл «{clip.FileName}» больше не существует");
            Library.Rescan();
            return;
        }
        MainWindow.OpenInEditor(this, clip.Path);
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
        if (ClipOf(sender) is not { } clip || !File.Exists(clip.Path)) return;
        if (MainWindow.OpenProjectPath(this) is { } open) MainWindow.OpenProject(this, open, clip.Path);
        else MainWindow.OpenInEditor(this, clip.Path);
    }

    // ---------------------------------------------------------------- projects

    private void OnCreateProject(object sender, RoutedEventArgs e) => MainWindow.OpenInEditor(this);

    /// <summary>Re-reads the projects folder (after the editor saved or the page is shown again).</summary>
    public void RefreshProjects()
    {
        var thumbs = Library.Clips.ToDictionary(c => c.Path, c => c.Thumbnail, StringComparer.OrdinalIgnoreCase);
        var cards = Rewind.Editing.ProjectStore.List().Select(p => new ProjectCard
        {
            Path = p.Path,
            Name = p.Name,
            DurationText = TimeFormat.Clock(p.Duration),
            Subtitle = $"{p.Segments} {TimeFormat.Plural(p.Segments, "фрагмент", "фрагмента", "фрагментов")}  ·  {TimeFormat.Date(p.Modified)}",
            Thumb = p.FirstClip is { } f && thumbs.TryGetValue(f, out var t) ? t : null,
        }).ToList();
        ProjectsList.ItemsSource = cards;
        ProjectsEmpty.Visibility = cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ProjectsCount.Text = cards.Count == 0 ? "" : $"{cards.Count} {TimeFormat.Plural(cards.Count, "проект", "проекта", "проектов")}";
    }

    private static ProjectCard? ProjectOf(object sender)
    {
        if (sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement target } })
            return target.DataContext as ProjectCard;
        return (sender as FrameworkElement)?.DataContext as ProjectCard;
    }

    private void OnProjectClick(object sender, MouseButtonEventArgs e)
    {
        if (ProjectOf(sender) is { } p) MainWindow.OpenProject(this, p.Path);
    }

    private void OnProjectOpen(object sender, RoutedEventArgs e)
    {
        if (ProjectOf(sender) is { } p) MainWindow.OpenProject(this, p.Path);
    }

    private void OnProjectRename(object sender, RoutedEventArgs e)
    {
        if (ProjectOf(sender) is not { } p) return;
        var dialog = new LibraryRenameDialog(p.Name, name =>
        {
            if (string.IsNullOrWhiteSpace(name)) return "Введите название";
            try
            {
                Rewind.Editing.ProjectStore.Rename(p.Path, name);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                return ex.Message;
            }
        }) { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();
        RefreshProjects();
    }

    private void OnProjectDuplicate(object sender, RoutedEventArgs e)
    {
        if (ProjectOf(sender) is not { } p) return;
        try
        {
            Rewind.Editing.ProjectStore.Duplicate(p.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            ShowNotice("Не удалось дублировать проект: " + ex.Message);
        }
        RefreshProjects();
    }

    private void OnProjectDelete(object sender, RoutedEventArgs e)
    {
        if (ProjectOf(sender) is not { } p) return;
        if (string.Equals(MainWindow.OpenProjectPath(this), p.Path, StringComparison.OrdinalIgnoreCase))
        {
            ShowNotice("Этот проект сейчас открыт в монтаже. Откройте другой, затем удалите его.");
            return;
        }
        try
        {
            Rewind.Editing.ProjectStore.Delete(p.Path);
            ShowNotice($"Проект «{p.Name}» перемещён в корзину");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            ShowNotice("Не удалось удалить проект: " + ex.Message);
        }
        RefreshProjects();
    }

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
            ShowNotice($"Клип «{clip.Title}» перемещён в корзину");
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

    // ---- Sharing ----

    private static AppSettings Current => (Application.Current as App)?.Controller?.Settings ?? AppSettings.Load();

    private void OnClipMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        var s = Current;
        foreach (var item in menu.Items.OfType<FrameworkElement>())
            item.Visibility = item.Tag switch
            {
                "share" => s.ShareEnabled ? Visibility.Visible : Visibility.Collapsed,
                "vertical" => s.VerticalEnabled ? Visibility.Visible : Visibility.Collapsed,
                _ => Visibility.Visible,
            };
        // The separator only makes sense when something follows it.
        if (menu.Items.OfType<Separator>().FirstOrDefault() is { } sep)
            sep.Visibility = s.ShareEnabled || s.VerticalEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnMenuCopyFile(object sender, RoutedEventArgs e)
    {
        if (ClipOf(sender) is not { } clip) return;
        CopyFiles(clip.Path);
        ToastWindow.Show("Файл скопирован", "Вставьте его в чат Discord или Telegram сочетанием Ctrl+V");
    }

    private void OnMenuCompress10(object sender, RoutedEventArgs e) => _ = CompressAsync(ClipOf(sender), 10);

    private void OnMenuCompress50(object sender, RoutedEventArgs e) => _ = CompressAsync(ClipOf(sender), 50);

    private static async Task CompressAsync(ClipItem? clip, int mb)
    {
        if (clip is null) return;
        ToastWindow.Show("Сжатие…", $"«{clip.Title}» до {mb} МБ", sticky: true);
        try
        {
            var path = await ClipTools.CompressAsync(Current, clip.Path, mb);
            CopyFiles(path);
            ToastWindow.Show("Готово и скопировано", $"{TimeFormat.Size(new System.IO.FileInfo(path).Length)}. Вставьте в чат сочетанием Ctrl+V");
        }
        catch (Exception ex)
        {
            Logger.Warn($"Compress: {ex.Message}");
            ToastWindow.Show("Не удалось сжать", ex.Message, isError: true);
        }
    }

    private void OnMenuVertical(object sender, RoutedEventArgs e) => _ = VerticalAsync(ClipOf(sender));

    private static async Task VerticalAsync(ClipItem? clip)
    {
        if (clip is null) return;
        ToastWindow.Show("Вертикальный ролик", "Подготовка…", sticky: true);
        try
        {
            var path = await ClipTools.VerticalAsync(Current, clip.Path,
                new Progress<string>(text => ToastWindow.Show("Вертикальный ролик", text, sticky: true)));
            ToastWindow.Show("Вертикальный ролик готов", System.IO.Path.GetFileName(path));
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        catch (Exception ex)
        {
            Logger.Warn($"Vertical: {ex.Message}");
            ToastWindow.Show("Не удалось собрать ролик", ex.Message, isError: true);
        }
    }

    private static void CopyFiles(params string[] paths)
    {
        var list = new System.Collections.Specialized.StringCollection();
        list.AddRange(paths);
        try { Clipboard.SetFileDropList(list); }
        catch (System.Runtime.InteropServices.ExternalException ex) { Logger.Warn($"Clipboard: {ex.Message}"); }
    }

    private static ClipItem? ClipOf(object sender)
    {
        // The context menu is shared between cards, so resolve the clip from the card it was opened on.
        if (sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement target } })
            return target.DataContext as ClipItem;
        return (sender as FrameworkElement)?.DataContext as ClipItem;
    }
}
