using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Rewind.Audio;
using Rewind.Recording;
using Rewind.Services;

namespace Rewind.Views;

/// <summary>
/// Side panel over the current screen, opened by its own hotkey from a game or any program:
/// recording state, save, recent replays, editor and audio tracks. Closes on Esc, the hotkey, or a click outside.
/// </summary>
public partial class OverlayWindow : Window
{
    private const uint WdaExcludeFromCapture = 0x11;
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);

    private const int ThumbCount = 4;

    private static OverlayWindow? _current;

    private readonly ReplayController _controller;
    private readonly DispatcherTimer _timer;
    private ClipLibrary? _library;
    private CheckBox? _recordingSwitch;
    private TextBlock? _recordingNote;
    private readonly List<(AudioTrack Track, CheckBox Switch, TextBlock Status, Border Meter, Border MeterTrack)> _tracks = new();
    private bool _updating;
    private bool _pinned;
    private Button? _statsRow;
    private Button? _shotRow;
    private Button? _recRow;
    private Button? _filtersRow;

    private OverlayWindow(ReplayController controller)
    {
        InitializeComponent();
        _controller = controller;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => UpdateLive();
        _controller.PauseChanged += () => Dispatcher.InvokeAsync(UpdateState);
        _controller.Recorder.StateChanged += () => Dispatcher.InvokeAsync(UpdateState);
        _controller.ClipSaved += _ => Dispatcher.InvokeAsync(() => _library?.Rescan());

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, GwlExStyle, GetWindowLong(hwnd, GwlExStyle) | WsExToolWindow);
            // The panel is for the player only: keep it out of the recording.
            SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
        };
        Activated += (_, _) =>
        {
            if (_commandPin) { _commandPin = false; _pinned = false; }
        };
        Deactivated += (_, _) =>
        {
            if (!_pinned) HidePanel();
        };
        PreviewKeyDown += OnKey;
        BuildRows();
    }

    public static bool IsOpen => _current is { IsVisible: true };

    /// <summary>Opens the panel on the monitor under the cursor, or closes it if it is open.</summary>
    public static void Toggle(ReplayController controller)
    {
        if (IsOpen) _current!.HidePanel();
        else (_current ??= new OverlayWindow(controller)).Open();
    }

    /// <summary>
    /// Opened from outside ("Rewind.exe --overlay"), Windows may refuse the panel the focus; then it must not close
    /// on losing a focus it never had. It stays until used, closed, or activated and left.
    /// </summary>
    public static void OpenFromCommand(ReplayController controller)
    {
        if (IsOpen) return;
        var w = _current ??= new OverlayWindow(controller);
        w._pinned = true;
        w._commandPin = true;
        w.Open();
        Logger.Info($"Overlay opened by command: visible {w.IsVisible}, active {w.IsActive}");
    }

    private bool _commandPin;

    public static void CloseIfOpen()
    {
        if (IsOpen) _current!.HidePanel();
    }

    private void Open()
    {
        _library ??= new ClipLibrary(_controller.Settings);
        _library.SetFolder(_controller.Settings.ClipsFolder);
        _library.Changed -= OnLibraryChanged;
        _library.Changed += OnLibraryChanged;
        FillThumbs();
        ShowMainPage();
        UpdateState();

        // Whole monitor under the cursor, taskbar included (a game is usually full screen anyway).
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        GetCursorPos(out var pt);
        var mon = MonitorFromPoint(pt, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfo(mon, ref info);
        var r = info.Monitor;
        Show();
        SetWindowPos(hwnd, HwndTopmost, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, SwpShowWindow);
        Activate();
        SaveButton.Focus();

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-Panel.Width, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        Scrim.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        _timer.Start();
    }

    private void HidePanel()
    {
        if (!IsVisible) return;
        _timer.Stop();
        LeaveSubPage();
        if (_commandPin) { _commandPin = false; _pinned = false; }
        Hide();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (SubScroll.Visibility == Visibility.Visible) ShowMainPage();
            else HidePanel();
        }
    }

    // ---------------------------------------------------------------- content

    private void BuildRows()
    {
        LibraryRow.Content = RowContent("", "Повторы", "Все сохранённые повторы и проекты", Chevron());

        _recordingSwitch = new CheckBox { Style = (Style)FindResource("Switch"), VerticalAlignment = VerticalAlignment.Center, Focusable = false, IsHitTestVisible = false };
        var recordingRow = Row("", "Мгновенный повтор", "", _recordingSwitch, () => _recordingSwitch.IsChecked = _recordingSwitch.IsChecked != true);
        _recordingNote = ((recordingRow.Content as DockPanel)!.Children.OfType<StackPanel>().First().Children[1] as TextBlock)!;
        _recordingSwitch.Checked += (_, _) => SetRecording(true);
        _recordingSwitch.Unchecked += (_, _) => SetRecording(false);
        ActionRows.Children.Add(recordingRow);
        _recRow = Row("\uE714", "Запись", "", Chevron(), () =>
        {
            if (!_controller.Recorder.IsFullRecording) ShowRecordPage();
            else _ = _controller.ToggleRecordingAsync();
        });
        ActionRows.Children.Add(_recRow);
        _shotRow = Row("\uE722", "Снимок экрана", "", Chevron(), () => _ = _controller.TakeScreenshotAsync());
        ActionRows.Children.Add(_shotRow);

        ActionRows.Children.Add(Row("", "Монтаж", "Новый проект в редакторе", Chevron(), () =>
        {
            ShowMain();
            MainWindow.OpenInEditor(this);
        }));
        _statsRow = Row("", "Статистика", "", Chevron(), ShowStatsPage);
        ActionRows.Children.Add(_statsRow);
        _filtersRow = Row("", "Игровые фильтры", "", Chevron(), ShowFiltersPage);
        ActionRows.Children.Add(_filtersRow);
        ActionRows.Children.Add(Row("", "Папка с повторами", "Открыть в проводнике", Chevron(), () =>
        {
            HidePanel();
            ((App)Application.Current).OpenClipsFolder();
        }));

        AddTrack(_controller.Audio.Mic, "", TrackNames.Microphone, "MicBrush");
        AddTrack(_controller.Audio.Voice, "", TrackNames.VoiceChat, "VoiceBrush");
        AddTrack(_controller.Audio.Desktop, "", TrackNames.System, "DesktopBrush");
    }

    private void AddTrack(AudioTrack track, string glyph, string title, string brushKey)
    {
        var sw = new CheckBox { Style = (Style)FindResource("Switch"), VerticalAlignment = VerticalAlignment.Center, Focusable = false, IsHitTestVisible = false };
        var meterTrack = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = (Brush)FindResource("Surface3Brush"), Margin = new Thickness(0, 6, 0, 0) };
        var meter = new Border { Width = 0, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(1.5), Background = (Brush)FindResource(brushKey) };
        meterTrack.Child = meter;
        var row = Row(glyph, title, "", sw, () => sw.IsChecked = sw.IsChecked != true, (Brush)FindResource(brushKey));
        var text = (row.Content as DockPanel)!.Children.OfType<StackPanel>().First();
        text.Children.Add(meterTrack);
        sw.Checked += (_, _) => SetTrack(track.Kind, true);
        sw.Unchecked += (_, _) => SetTrack(track.Kind, false);
        TrackRows.Children.Add(row);
        _tracks.Add((track, sw, (TextBlock)text.Children[1], meter, meterTrack));
    }

    private Button Row(string glyph, string title, string subtitle, UIElement right, Action onClick, Brush? iconBrush = null)
    {
        var b = new Button { Style = (Style)FindResource("RowButton"), Content = RowContent(glyph, title, subtitle, right, iconBrush) };
        b.Click += (_, _) => onClick();
        return b;
    }

    private DockPanel RowContent(string glyph, string title, string subtitle, UIElement right, Brush? iconBrush = null)
    {
        var dock = new DockPanel { LastChildFill = true };
        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = (FontFamily)FindResource("IconFont"),
            FontSize = 18,
            Width = 24,
            Margin = new Thickness(0, 1, 14, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Foreground = iconBrush ?? (Brush)FindResource("MutedBrush"),
        };
        DockPanel.SetDock(icon, Dock.Left);
        dock.Children.Add(icon);
        DockPanel.SetDock(right, Dock.Right);
        if (right is FrameworkElement fe) fe.Margin = new Thickness(12, 0, 0, 0);
        dock.Children.Add(right);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontSize = 14 });
        text.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 12,
            Foreground = (Brush)FindResource("MutedBrush"),
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        dock.Children.Add(text);
        return dock;
    }

    private static void SetSubtitle(Button? row, string text)
    {
        if (row?.Content is DockPanel d && d.Children.OfType<StackPanel>().FirstOrDefault() is { } t && t.Children[1] is TextBlock tb)
            tb.Text = text;
    }

    private TextBlock Chevron() => new()
    {
        Text = "",
        FontFamily = (FontFamily)FindResource("IconFont"),
        FontSize = 12,
        Foreground = (Brush)FindResource("FaintBrush"),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private void OnLibraryChanged(object? sender, EventArgs e) => FillThumbs();

    private void FillThumbs()
    {
        Thumbs.Children.Clear();
        var clips = _library?.Clips.Take(ThumbCount).ToList() ?? new List<ClipItem>();
        NoClips.Visibility = clips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Thumbs.Visibility = clips.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var clip in clips)
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            image.SetBinding(Image.SourceProperty, new Binding(nameof(ClipItem.Thumbnail)) { Source = clip });
            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x0F, 0x0F, 0x10)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4, 1, 4, 1),
                Margin = new Thickness(4),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
            };
            var duration = new TextBlock { FontSize = 11, FontFamily = (FontFamily)FindResource("MonoFont") };
            duration.SetBinding(TextBlock.TextProperty, new Binding(nameof(ClipItem.DurationText)) { Source = clip });
            badge.Child = duration;
            var grid = new Grid { Height = 50, ClipToBounds = true };
            grid.Children.Add(new Border { CornerRadius = new CornerRadius(4), ClipToBounds = true, Child = image });
            grid.Children.Add(badge);
            var b = new Button
            {
                Style = (Style)FindResource("Thumb"),
                Content = grid,
                Margin = new Thickness(0, 0, 6, 0),
                ToolTip = $"{clip.Title}\nОткрыть в редакторе",
            };
            var path = clip.Path;
            b.Click += (_, _) =>
            {
                ShowMain();
                MainWindow.OpenInEditor(this, path);
            };
            Thumbs.Children.Add(b);
        }
    }

    private void UpdateState()
    {
        var s = _controller.Settings;
        var r = _controller.Recorder;
        var recording = r.State == RecorderState.Recording && !_controller.IsPaused;

        _updating = true;
        _recordingSwitch!.IsChecked = !_controller.IsPaused;
        foreach (var t in _tracks)
            t.Switch.IsChecked = t.Track.Kind switch
            {
                TrackKind.Mic => s.MicEnabled,
                TrackKind.Voice => s.VoiceEnabled,
                _ => s.DesktopEnabled,
            };
        _updating = false;

        var limit = TimeSpan.FromSeconds(s.BufferSeconds);
        _recordingNote!.Text = _controller.IsPaused
            ? "Выключен, повторы не сохраняются"
            : $"Хранит последние {(s.BufferSeconds % 60 == 0 ? $"{s.BufferSeconds / 60} мин" : ReplayController.TimeText(s.BufferSeconds))}";
        SaveText.Text = $"Сохранить повтор   {s.Hotkey}";
        SaveButton.IsEnabled = recording;
        RecState.Text = _controller.IsPaused ? "Пауза" : r.State switch
        {
            RecorderState.Recording => "Запись",
            RecorderState.Starting => "Запуск…",
            RecorderState.Error => "Сбой",
            _ => "Остановлена",
        };
        RecDot.Fill = (Brush)FindResource(recording ? "AccentBrush" : "MutedBrush");
        RecPill.Background = (Brush)FindResource(recording ? "AccentSoftBrush" : "Surface3Brush");
        BufferOf.Text = $"из {(int)limit.TotalMinutes}:{limit.Seconds:00}";
        FooterHint.Text = $"{s.OverlayHotkey} или Esc — закрыть панель";
        _shotRow!.Visibility = s.ScreenshotEnabled ? Visibility.Visible : Visibility.Collapsed;
        SetSubtitle(_shotRow, $"{s.ScreenshotHotkey} — сохранить кадр экрана");
        _recRow!.Visibility = s.RecordingEnabled ? Visibility.Visible : Visibility.Collapsed;
        SetSubtitle(_statsRow, (s.StatsVisible ? "Показывается" : "Скрыта") + $" · {s.StatsHotkey} — показать или скрыть");
        SetSubtitle(_filtersRow, s.FilterEnabled
            ? Rewind.Services.ScreenFilter.Presets.FirstOrDefault(p => p.Key == s.FilterPreset)?.Title ?? "Включён"
            : "Выключены");
        UpdateLive();
    }

    private void UpdateLive()
    {
        var s = _controller.Settings;
        var buffered = _controller.IsPaused ? 0 : Math.Min(_controller.Recorder.BufferedSeconds, s.BufferSeconds);
        var held = TimeSpan.FromSeconds(Math.Round(buffered));
        BufferBig.Text = $"{(int)held.TotalMinutes}:{held.Seconds:00}";
        if (_recRow is not null)
        {
            var started = _controller.Recorder.FullRecordingStarted;
            var t = started is { } st ? DateTime.Now - st : TimeSpan.Zero;
            SetSubtitle(_recRow, started is null
                ? $"{s.RecordHotkey} — начать запись без ограничения"
                : $"Идёт {(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00} · {s.RecordHotkey} — остановить и сохранить");
        }
        var width = Math.Max(0, ((FrameworkElement)BufferFill.Parent).ActualWidth);
        BufferFill.Width = s.BufferSeconds > 0 ? width * buffered / s.BufferSeconds : 0;

        foreach (var t in _tracks)
        {
            var on = t.Switch.IsChecked == true;
            var status = t.Track.Kind == TrackKind.Mic && _controller.Audio.MicWarning is { } warn ? warn : t.Track.Status;
            t.Status.Text = on ? status : "Не записывается";
            var peak = on ? t.Track.TakePeak() : 0;
            var db = peak > 0 ? 20 * Math.Log10(peak) : -90;
            var target = Math.Clamp((db + 60) / 60, 0, 1) * t.MeterTrack.ActualWidth;
            t.Meter.Width = target > t.Meter.Width ? target : t.Meter.Width * 0.8 + target * 0.2;
        }
    }

    // ---------------------------------------------------------------- actions

    private void SetRecording(bool on)
    {
        if (_updating || on != _controller.IsPaused) return;
        _controller.TogglePause();
        UpdateState();
    }

    private void SetTrack(TrackKind kind, bool on)
    {
        if (_updating) return;
        var s = _controller.Settings.Clone();
        switch (kind)
        {
            case TrackKind.Mic: s.MicEnabled = on; break;
            case TrackKind.Voice: s.VoiceEnabled = on; break;
            default: s.DesktopEnabled = on; break;
        }
        _controller.ApplySettings(s);
        UpdateState();
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        HidePanel();
        await _controller.SaveReplayAsync();
    }

    private void OnLibraryClick(object sender, RoutedEventArgs e)
    {
        ShowMain();
        Application.Current.Windows.OfType<MainWindow>().FirstOrDefault()?.ShowLibraryPage();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        ShowMain();
        Application.Current.Windows.OfType<MainWindow>().FirstOrDefault()?.ShowSettingsPage();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => HidePanel();

    private void OnScrimClick(object sender, MouseButtonEventArgs e) => HidePanel();

    private void ShowMain()
    {
        HidePanel();
        (Application.Current as App)?.ShowMainWindow();
    }

    /// <summary>"--overlaytest": shows the panel and returns once it is laid out (for a screen capture).</summary>
    public static async Task<OverlayWindow> ShowForTestAsync(ReplayController controller, string page = "")
    {
        var w = _current ??= new OverlayWindow(controller);
        w._pinned = true;
        w.Open();
        if (page == "stats") w.ShowStatsPage();
        else if (page == "filters") w.ShowFiltersPage();
        else if (page == "record") w.ShowRecordPage();
        await Task.Delay(page == "stats" ? 2500 : 1200);
        return w;
    }

    // ---------------------------------------------------------------- native

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpShowWindow = 0x0040;
    private static readonly IntPtr HwndTopmost = new(-1);

    [StructLayout(LayoutKind.Sequential)] private struct Point32 { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect32 { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect32 Monitor; public Rect32 Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point32 p);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point32 p, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
