using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Rewind.Audio;
using Rewind.Services;

namespace Rewind.Views;

public partial class SettingsView : UserControl
{
    private sealed record Option(string Name, object? Value)
    {
        public override string ToString() => Name;
    }

    private readonly ReplayController _controller;
    private readonly DispatcherTimer _meterTimer;
    private bool _loading;
    private bool _capturingHotkey;

    public SettingsView(ReplayController controller)
    {
        InitializeComponent();
        _controller = controller;
        _meterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _meterTimer.Tick += (_, _) => UpdateMeters();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _meterTimer.Start();
            else _meterTimer.Stop();
        };
        Load();
    }

    public void OnShown() => UpdateMeters();

    private void Load()
    {
        _loading = true;
        var s = _controller.Settings;

        MicEnabled.IsChecked = s.MicEnabled;
        var mics = new List<Option> { new("Автоматически", null) };
        mics.AddRange(AudioCaptureManager.ListMicrophones().Select(m => new Option(m.Name, m.Id)));
        MicDevice.ItemsSource = mics;
        MicDevice.DisplayMemberPath = nameof(Option.Name);
        MicDevice.SelectedItem = mics.FirstOrDefault(m => (string?)m.Value == s.MicDeviceId) ?? mics[0];

        VoiceEnabled.IsChecked = s.VoiceEnabled;
        FillVoiceApps();
        DesktopEnabled.IsChecked = s.DesktopEnabled;

        Fill(BufferLength, [("30 секунд", 30), ("1 минута", 60), ("2 минуты", 120), ("3 минуты", 180), ("5 минут", 300),
            ("10 минут", 600), ("15 минут", 900), ("20 минут", 1200)], s.BufferSeconds);
        HotkeyBox.Content = s.Hotkey;
        FolderText.Text = s.ClipsFolder;

        Fill(FpsBox, [("30 кадров/с", 30), ("60 кадров/с", 60), ("120 кадров/с", 120)], s.Fps);
        Fill(ResolutionBox, [("Как на экране", 0), ("1440p", 1440), ("1080p", 1080), ("720p", 720)], s.OutputHeight);
        Fill(QualityBox, [("Высокое", VideoQuality.High), ("Сбалансированное", VideoQuality.Balanced),
            ("Компактное", VideoQuality.Compact)], s.Quality);
        Fill(EncoderBox, [("Автоматически", VideoEncoder.Auto), ("Видеоядро Intel (Quick Sync)", VideoEncoder.IntelQsv),
            ("Видеокарта NVIDIA (NVENC)", VideoEncoder.Nvidia), ("Процессор", VideoEncoder.Cpu)], s.Encoder);
        var screens = System.Windows.Forms.Screen.AllScreens;
        Fill(MonitorBox, screens.Select((sc, i) =>
            ($"Экран {i + 1}{(sc.Primary ? " (основной)" : "")} · {sc.Bounds.Width}×{sc.Bounds.Height}", (object)i)).ToArray(), s.MonitorIndex);
        CursorBox.IsChecked = s.DrawCursor;

        AutostartBox.IsChecked = s.StartWithWindows;
        SoundBox.IsChecked = s.PlaySaveSound;

        UpdateNotes();
        _loading = false;
    }

    private static void Fill<T>(ComboBox box, (string Name, T Value)[] items, T current)
    {
        var options = items.Select(i => new Option(i.Name, i.Value)).ToList();
        box.ItemsSource = options;
        box.SelectedItem = options.FirstOrDefault(o => Equals(o.Value, current)) ?? options[0];
    }

    private void FillVoiceApps()
    {
        var current = _controller.Settings.VoiceApp;
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in ProcessFinder.AppsWithAudio()) names.Add(n);
        foreach (var n in ProcessFinder.VoiceAppSuggestions.Take(4)) names.Add(n);
        if (!string.IsNullOrWhiteSpace(current)) names.Add(current);
        var options = new List<Option> { new("Автоматически", "") };
        options.AddRange(names.Select(n => new Option(n, n)));
        var wasLoading = _loading;
        _loading = true;
        VoiceApp.ItemsSource = options;
        VoiceApp.SelectedItem = options.FirstOrDefault(o => string.Equals((string?)o.Value, current, StringComparison.OrdinalIgnoreCase)) ?? options[0];
        _loading = wasLoading;
    }

    private void OnVoiceDropDown(object? sender, EventArgs e) => FillVoiceApps();

    private void OnSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = _controller.Settings.Clone();
        s.MicEnabled = MicEnabled.IsChecked == true;
        s.MicDeviceId = (MicDevice.SelectedItem as Option)?.Value as string;
        s.VoiceEnabled = VoiceEnabled.IsChecked == true;
        if (VoiceApp.SelectedItem is Option { Value: string app }) s.VoiceApp = app;
        s.DesktopEnabled = DesktopEnabled.IsChecked == true;
        s.BufferSeconds = Selected(BufferLength, s.BufferSeconds);
        s.Fps = Selected(FpsBox, s.Fps);
        s.OutputHeight = Selected(ResolutionBox, s.OutputHeight);
        s.Quality = Selected(QualityBox, s.Quality);
        var encoder = Selected(EncoderBox, s.Encoder);
        if (encoder != s.Encoder) s.ProbedEncoder = null;
        s.Encoder = encoder;
        s.MonitorIndex = Selected(MonitorBox, s.MonitorIndex);
        s.DrawCursor = CursorBox.IsChecked == true;
        s.StartWithWindows = AutostartBox.IsChecked == true;
        s.PlaySaveSound = SoundBox.IsChecked == true;
        _controller.ApplySettings(s);
        UpdateNotes();
    }

    private static T Selected<T>(ComboBox box, T fallback) =>
        box.SelectedItem is Option { Value: T v } ? v : fallback;

    private void UpdateNotes()
    {
        var s = _controller.Settings;
        HotkeyNote.Text = _controller.IsHotkeyRegistered
            ? "Работает в играх и любых программах. Нажмите на поле, чтобы задать другое сочетание."
            : "Это сочетание занято другой программой — выберите другое.";
        // Rough estimate of the rolling buffer on disk (H.264 at the chosen quality + 4 AAC tracks).
        var pixels = (s.OutputHeight == 0 ? 1080 : s.OutputHeight) / 1080.0;
        var mbps = s.Quality switch { VideoQuality.High => 16, VideoQuality.Compact => 5, _ => 9 } * pixels * pixels * (s.Fps / 60.0) + 0.7;
        var mb = mbps / 8 * s.BufferSeconds;
        VideoNote.Text = $"Буфер занимает на диске около {(mb >= 1000 ? $"{mb / 1024:0.0} ГБ" : $"{mb:0} МБ")} и перезаписывается по кругу. " +
                         "Кодирование выполняется аппаратно и практически не влияет на частоту кадров в играх.";
    }

    private void UpdateMeters()
    {
        var a = _controller.Audio;
        MicMeter.Value = Smooth(MicMeter.Value, a.Mic.TakePeak());
        VoiceMeter.Value = Smooth(VoiceMeter.Value, a.Voice.TakePeak());
        DesktopMeter.Value = Smooth(DesktopMeter.Value, a.Desktop.TakePeak());
        MicStatus.Text = a.MicWarning ?? a.Mic.Status;
        MicStatus.Foreground = (System.Windows.Media.Brush)FindResource(a.MicWarning is null ? "MutedBrush" : "VoiceBrush");
        VoiceStatus.Text = a.Voice.Status;
        DesktopStatus.Text = a.Desktop.Status;
    }

    private static double Smooth(double previous, float peak)
    {
        // Perceptual scale: -60 dBFS..0 dBFS mapped to 0..1, fast attack, slow release.
        var db = peak > 0 ? 20 * Math.Log10(peak) : -90;
        var target = Math.Clamp((db + 60) / 60, 0, 1);
        return target > previous ? target : previous * 0.85 + target * 0.15;
    }

    // ---- Hotkey capture ----

    private void OnHotkeyClick(object sender, RoutedEventArgs e)
    {
        _capturingHotkey = true;
        HotkeyBox.Content = "Нажмите сочетание…";
        HotkeyBox.Focus();
        Keyboard.Focus(HotkeyBox);
    }

    private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (!_capturingHotkey) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            EndHotkeyCapture();
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.None)
            return;

        var gesture = HotkeyService.Format(Keyboard.Modifiers, key);
        if (!HotkeyService.TryParse(gesture, out _, out _))
        {
            HotkeyBox.Content = "Нужен Ctrl, Alt или Shift (или F1–F24)";
            return;
        }
        _capturingHotkey = false;
        var s = _controller.Settings.Clone();
        s.Hotkey = gesture;
        _controller.ApplySettings(s);
        EndHotkeyCapture();
        (Window.GetWindow(this) as MainWindow)?.ResetLibrary(); // empty-state text mentions the hotkey
    }

    private void OnHotkeyLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_capturingHotkey) EndHotkeyCapture();
    }

    private void EndHotkeyCapture()
    {
        _capturingHotkey = false;
        HotkeyBox.Content = _controller.Settings.Hotkey;
        UpdateNotes();
    }

    // ---- Folder ----

    private void OnPickFolder(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Папка для повторов",
            InitialDirectory = _controller.Settings.ClipsFolder,
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        var s = _controller.Settings.Clone();
        s.ClipsFolder = dlg.FolderName;
        _controller.ApplySettings(s);
        FolderText.Text = s.ClipsFolder;
        (Window.GetWindow(this) as MainWindow)?.ResetLibrary();
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenClipsFolder();
}
