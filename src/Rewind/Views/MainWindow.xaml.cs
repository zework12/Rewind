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
    private bool _allowClose;

    public MainWindow(ReplayController controller)
    {
        InitializeComponent();
        _controller = controller;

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
        }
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
