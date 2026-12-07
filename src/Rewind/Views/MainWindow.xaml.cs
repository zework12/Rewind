using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Rewind.Recording;
using Rewind.Services;

namespace Rewind.Views;

public partial class MainWindow : Window
{
    private readonly ReplayController _controller;
    private readonly DispatcherTimer _statusTimer;
    private LibraryView? _library;
    private SettingsView? _settingsView;
    private EditorView? _editor;
    private bool _maximizedForEditor;
    private bool _allowClose;

    public MainWindow(ReplayController controller)
    {
        InitializeComponent();
        _controller = controller;
        Rewind.Editing.ProjectStore.MigrateLegacy();

        WindowFrame.Apply(this);
        CaptionHost.Content = WindowFrame.CreateCaptionButtons(this);
        _controller.ClipSaved += _ => Dispatcher.InvokeAsync(() => _library?.Refresh());
        _controller.Recorder.StateChanged += () => Dispatcher.InvokeAsync(UpdateStatus);

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _statusTimer.Tick += (_, _) => UpdateStatus();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _statusTimer.Start();
            else _statusTimer.Stop();
        };

        var pulse = new DoubleAnimation(1, 0.25, TimeSpan.FromSeconds(0.9)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(pulse, 20); // a status dot does not need 144 Hz redraws
        RecDot.BeginAnimation(OpacityProperty, pulse);

        ShowPage();
        UpdateStatus();
    }

    private void OnNavChanged(object sender, RoutedEventArgs e)
    {
        if (IsInitialized) ShowPage();
    }

    private void ShowPage()
    {
        if (EditorHost.Visibility == Visibility.Visible)
        {
            EditorHost.Visibility = Visibility.Collapsed;
            // The editor maximised the window for itself; give the home page back the size it had.
            if (_maximizedForEditor && WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            _maximizedForEditor = false;
        }
        if (NavSettings.IsChecked == true)
        {
            _settingsView ??= new SettingsView(_controller);
            PageHost.Content = _settingsView;
            _settingsView.OnShown();
        }
        else
        {
            _library ??= new LibraryView(_controller.Settings);
            PageHost.Content = _library;
            _library.RefreshProjects();
        }
    }

    // ---------------------------------------------------------------- editor

    private static MainWindow? Of(DependencyObject from) =>
        Window.GetWindow(from) as MainWindow ?? Application.Current.Windows.OfType<MainWindow>().FirstOrDefault();

    /// <summary>Starts a new project, with <paramref name="clips"/> on its timeline, and shows the editor.</summary>
    public static void OpenInEditor(DependencyObject from, params string[] clips)
    {
        if (Of(from) is not { } main) return;
        main.ShowEditor();
        _ = main._editor!.NewProjectAsync(clips);
    }

    /// <summary>Opens a saved project in the editor.</summary>
    public static void OpenProject(DependencyObject from, string path, params string[] addClips)
    {
        if (Of(from) is not { } main) return;
        main.ShowEditor();
        _ = OpenAndAdd(main._editor!, path, addClips);
    }

    private static async Task OpenAndAdd(EditorView editor, string path, string[] clips)
    {
        await editor.OpenProjectAsync(path);
        editor.Add(clips);
    }

    /// <summary>Project open in the editor, so the home page does not delete it from under it.</summary>
    public static string? OpenProjectPath(DependencyObject from) => Of(from)?._editor?.ProjectPath;

    private void ShowEditor()
    {
        if (_editor is null)
        {
            _editor = new EditorView(_controller.Settings);
            // Closing the editor returns to the home page; the window itself stays.
            _editor.SetCaptionButtons(WindowFrame.CreateCaptionButtons(this, onClose: () => _editor.GoHome()));
            _editor.BackRequested += () =>
            {
                if (NavLibrary.IsChecked != true) NavLibrary.IsChecked = true;
                else ShowPage();
            };
            _editor.SettingsRequested += () =>
            {
                _editor.GoHome();
                NavSettings.IsChecked = true;
            };
            EditorHost.Content = _editor;
        }
        if (WindowState == WindowState.Normal && EditorHost.Visibility != Visibility.Visible)
        {
            WindowState = WindowState.Maximized;
            _maximizedForEditor = true;
        }
        EditorHost.Visibility = Visibility.Visible;
    }

    /// <summary>"--uitest": home page, a clip opened in a new project, back home; saves a picture of each step.</summary>
    public async Task RunUiTestAsync()
    {
        var dir = System.IO.Path.Combine(AppSettings.LocalDir, "selftest");
        System.IO.Directory.CreateDirectory(dir);
        var log = new List<string>();

        async Task Shot(string name)
        {
            await Task.Delay(2500);
            var root = (FrameworkElement)Content;
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX),
                (int)(root.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY,
                System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render(root);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            await using var fs = System.IO.File.Create(System.IO.Path.Combine(dir, $"ui-{name}.png"));
            enc.Save(fs);
            log.Add($"{name}: windows {Application.Current.Windows.Count}, editor {EditorHost.Visibility}, " +
                    $"nav lib {NavLibrary.IsChecked}, state {WindowState}, project {_editor?.ProjectPath}");
        }

        await Shot("home");
        var clip = _library?.Library.Clips.FirstOrDefault();
        if (clip is not null)
        {
            OpenInEditor(this, clip.Path);
            await Shot("editor");
            _editor!.GoHome();
            await Shot("back");
            if (_editor.ProjectPath is { } made)
            {
                Rewind.Editing.ProjectStore.Delete(made);
                log.Add("test project removed");
            }
        }
        else log.Add("no clips in the library");
        await System.IO.File.WriteAllLinesAsync(System.IO.Path.Combine(dir, "ui.txt"), log);
    }

    /// <summary>Home page with replays and projects (from the in-game panel).</summary>
    public void ShowLibraryPage()
    {
        if (EditorHost.Visibility == Visibility.Visible) _editor?.GoHome();
        if (NavLibrary.IsChecked != true) NavLibrary.IsChecked = true;
    }

    /// <summary>Settings page (from the in-game panel).</summary>
    public void ShowSettingsPage()
    {
        if (EditorHost.Visibility == Visibility.Visible) _editor?.GoHome();
        NavSettings.IsChecked = true;
    }

    /// <summary>Called by the settings page when the clips folder changed.</summary>
    public void ResetLibrary()
    {
        _library?.Dispose();
        _library = null;
        if (NavLibrary.IsChecked == true) ShowPage();
    }

    private void UpdateStatus()
    {
        var r = _controller.Recorder;
        var s = _controller.Settings;
        HotkeyHint.Text = s.Hotkey;
        HotkeyChip.Visibility = _controller.IsHotkeyRegistered ? Visibility.Visible : Visibility.Collapsed;
        var recording = r.State == RecorderState.Recording;
        RecState.Text = _controller.IsPaused ? "Запись на паузе" : r.State switch
        {
            RecorderState.Recording => "Идёт запись",
            RecorderState.Starting => "Запуск записи…",
            RecorderState.Error => "Сбой записи",
            _ => "Запись остановлена",
        };
        RecDot.Fill = (System.Windows.Media.Brush)FindResource(recording ? "AccentBrush" : "MutedBrush");
        RecPill.Background = (System.Windows.Media.Brush)FindResource(recording ? "AccentSoftBrush" : "Surface3Brush");
        var buffered = r.BufferedSeconds;
        var encoder = r.ActiveEncoder switch
        {
            VideoEncoder.IntelQsv => "Intel Quick Sync",
            VideoEncoder.Nvidia => "NVIDIA NVENC",
            VideoEncoder.Cpu => "процессор",
            _ => "",
        };
        var held = TimeSpan.FromSeconds(Math.Round(buffered));
        var limit = TimeSpan.FromSeconds(s.BufferSeconds);
        BufferBig.Text = $"{(int)held.TotalMinutes}:{held.Seconds:00}";
        RecDetails.Text = recording
            ? $"из {(int)limit.TotalMinutes}:{limit.Seconds:00} в буфере · {s.Fps} кадров/с\n{encoder}"
            : r.StatusText;
        BufferBar.Value = s.BufferSeconds > 0 ? buffered / s.BufferSeconds : 0;
        SaveButton.IsEnabled = recording && !_controller.IsPaused;
        PauseButton.Content = _controller.IsPaused ? "Продолжить запись" : "Пауза записи";
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e) => await _controller.SaveReplayAsync();

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        _controller.TogglePause();
        UpdateStatus();
    }

    public void AllowClose()
    {
        _allowClose = true;
        _editor?.Shutdown();
        _library?.Dispose();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing the window keeps recording in the tray; exit is in the tray menu.
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }
}
