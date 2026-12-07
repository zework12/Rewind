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
    private Button? _capturingHotkey;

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
        BuildHotkeyRows();
        BuildFeatureRows();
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
        foreach (var (id, (box, note)) in _hotkeyBoxes)
        {
            var action = HotkeyActions.Find(id);
            box.Content = _capturingHotkey == box ? box.Content : action.Get(s);
            box.IsEnabled = action.IsOn(s);
            note.Text = !action.IsOn(s) ? "Функция отключена в разделе «Возможности»"
                : _controller.IsRegistered(id) ? action.Note
                : "Это сочетание занято другой программой — выберите другое";
            note.Foreground = (System.Windows.Media.Brush)FindResource(_controller.IsRegistered(id) || !action.IsOn(s) ? "MutedBrush" : "VoiceBrush");
        }
        if (_voiceStatus is not null)
            _voiceStatus.Text = !s.VoiceCommandEnabled ? ""
                : _controller.Voice.Problem ?? $"Слушает микрофон. Скажите «{s.VoiceCommandPhrase}», чтобы сохранить повтор";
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

    // ---- Hotkeys ----

    private readonly Dictionary<string, (Button Box, TextBlock Note)> _hotkeyBoxes = new();
    private TextBlock? _voiceStatus;

    private void BuildHotkeyRows()
    {
        HotkeyRows.Children.Clear();
        _hotkeyBoxes.Clear();
        foreach (var action in HotkeyActions.All)
        {
            var box = new Button { Width = 220, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0), Tag = action.Id };
            box.Click += OnHotkeyClick;
            box.PreviewKeyDown += OnHotkeyKeyDown;
            box.LostKeyboardFocus += OnHotkeyLostFocus;
            var note = new TextBlock { Style = (Style)FindResource("Muted"), Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = action.Title, Style = (Style)FindResource("RowLabel") });
            text.Children.Add(note);
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 8) };
            DockPanel.SetDock(box, Dock.Right);
            row.Children.Add(box);
            row.Children.Add(text);
            HotkeyRows.Children.Add(row);
            _hotkeyBoxes[action.Id] = (box, note);
        }
    }

    private void BuildFeatureRows()
    {
        FeatureRows.Children.Clear();
        var s = _controller.Settings;
        void Switch(string title, string note, bool value, Action<AppSettings, bool> set, int indent = 0)
        {
            var label = new StackPanel();
            label.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("RowLabel") });
            label.Children.Add(new TextBlock { Text = note, Style = (Style)FindResource("Muted"), Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
            var box = new CheckBox { Style = (Style)FindResource("Switch"), Content = label, IsChecked = value, Margin = new Thickness(indent, 8, 0, 8) };
            box.Click += (_, _) =>
            {
                var c = _controller.Settings.Clone();
                set(c, box.IsChecked == true);
                _controller.ApplySettings(c);
                UpdateNotes();
            };
            FeatureRows.Children.Add(box);
        }

        Switch("Снимок экрана", "Кадр экрана по клавише, файлы в папке «Снимки экрана»", s.ScreenshotEnabled, (c, v) => c.ScreenshotEnabled = v);
        Switch("Запись по кнопке", "Обычная запись без ограничения по длительности, в дополнение к повтору", s.RecordingEnabled, (c, v) => c.RecordingEnabled = v);
        Switch("Выключение микрофона клавишей", "Быстро убирает ваш голос из записи и включает его обратно", s.MicHotkeyEnabled, (c, v) => c.MicHotkeyEnabled = v);
        Switch("Метки", "Отметка момента по клавише; метки видны на ленте в редакторе", s.MarkersEnabled, (c, v) => c.MarkersEnabled = v);
        Switch("Значок на экране", "Показывает поверх игры идущую запись, выключенный микрофон, метки и снимки. В видео не попадает", s.IndicatorEnabled, (c, v) => c.IndicatorEnabled = v);

        var corner = new ComboBox { Style = (Style)FindResource("Field"), Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Left };
        Fill(corner, [("Значок: сверху слева", "topleft"), ("Значок: сверху справа", "topright"), ("Значок: снизу слева", "bottomleft"), ("Значок: снизу справа", "bottomright")], s.IndicatorCorner);
        corner.SelectionChanged += (_, _) =>
        {
            var c = _controller.Settings.Clone();
            c.IndicatorCorner = Selected(corner, c.IndicatorCorner);
            _controller.ApplySettings(c);
        };
        FeatureRows.Children.Add(corner);

        Switch("Сжатие для отправки", "В меню повтора: сжать до 10 или 50 МБ и скопировать, чтобы вставить в Discord или Telegram", s.ShareEnabled, (c, v) => c.ShareEnabled = v);
        Switch("Вертикальные ролики", "В меню повтора: ролик 9:16 для TikTok, YouTube Shorts и Reels", s.VerticalEnabled, (c, v) => c.VerticalEnabled = v);
        Switch("Субтитры в вертикальных роликах", "Распознаются на этом компьютере, если в редакторе скачана модель речи", s.VerticalSubtitles, (c, v) => c.VerticalSubtitles = v);
        Switch("Сохранение голосом", "Скажите фразу в микрофон, и повтор сохранится. Распознавание идёт на компьютере и нагружает видеокарту", s.VoiceCommandEnabled, (c, v) => c.VoiceCommandEnabled = v);

        var phrase = new TextBox { Text = s.VoiceCommandPhrase, Width = 260, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 4) };
        phrase.LostKeyboardFocus += (_, _) =>
        {
            var c = _controller.Settings.Clone();
            c.VoiceCommandPhrase = phrase.Text;
            _controller.ApplySettings(c);
            phrase.Text = _controller.Settings.VoiceCommandPhrase;
            UpdateNotes();
        };
        var phraseRow = new StackPanel { Orientation = Orientation.Horizontal };
        phraseRow.Children.Add(new TextBlock { Text = "Фраза:", Style = (Style)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 4) });
        phraseRow.Children.Add(phrase);
        FeatureRows.Children.Add(phraseRow);
        _voiceStatus = new TextBlock { Style = (Style)FindResource("Muted"), TextWrapping = TextWrapping.Wrap };
        FeatureRows.Children.Add(_voiceStatus);
    }

    private void OnHotkeyClick(object sender, RoutedEventArgs e)
    {
        if (_capturingHotkey is not null && _capturingHotkey != sender) EndHotkeyCapture();
        var box = (Button)sender;
        _capturingHotkey = box;
        box.Content = "Нажмите сочетание…";
        box.Focus();
        Keyboard.Focus(box);
    }

    private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingHotkey != sender) return;
        var box = _capturingHotkey;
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
            box.Content = "Нужен Ctrl, Alt или Shift (или F1–F24)";
            return;
        }
        var s = _controller.Settings.Clone();
        var id = (string)box.Tag;
        if (HotkeyActions.All.Any(a => a.Id != id && a.IsOn(s) && a.Get(s) == gesture))
        {
            box.Content = "Уже занято другим действием Rewind";
            return;
        }
        HotkeyActions.Find(id).Set(s, gesture);
        _controller.ApplySettings(s);
        EndHotkeyCapture();
        if (id == "save") (Window.GetWindow(this) as MainWindow)?.ResetLibrary(); // empty-state text mentions the hotkey
    }

    private void OnHotkeyLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_capturingHotkey == sender) EndHotkeyCapture();
    }

    private void EndHotkeyCapture()
    {
        _capturingHotkey = null;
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
