using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Rewind.Recording;
using Rewind.Services;

namespace Rewind.Views;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private readonly ReplayController _controller;
    private readonly DispatcherTimer _statusTimer;
    private LibraryView? _library;
    private SettingsView? _settingsView;
    private bool _allowClose;

    public MainWindow(ReplayController controller)
    {
        InitializeComponent();
        _controller = controller;

        SourceInitialized += (_, _) => ApplyDarkTitleBar();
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

    private void ApplyDarkTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var on = 1;
        DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));          // DWMWA_USE_IMMERSIVE_DARK_MODE
        var caption = 0x001C1614;                                         // COLORREF of SurfaceBrush (#14161C)
        DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));       // DWMWA_CAPTION_COLOR (Win 11)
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
        HotkeyHint.Text = _controller.IsHotkeyRegistered ? s.Hotkey : "";
        var recording = r.State == RecorderState.Recording;
        RecState.Text = _controller.IsPaused ? "Запись на паузе" : r.State switch
        {
            RecorderState.Recording => "Идёт запись",
            RecorderState.Starting => "Запуск записи…",
            RecorderState.Error => "Сбой записи",
            _ => "Запись остановлена",
        };
        RecDot.Fill = (System.Windows.Media.Brush)FindResource(recording ? "AccentBrush" : "MutedBrush");
        var buffered = r.BufferedSeconds;
        var encoder = r.ActiveEncoder switch
        {
            VideoEncoder.IntelQsv => "Intel Quick Sync",
            VideoEncoder.Nvidia => "NVIDIA NVENC",
            VideoEncoder.Cpu => "процессор",
            _ => "",
        };
        RecDetails.Text = recording
            ? $"В буфере {ReplayController.TimeText(buffered)} из {ReplayController.TimeText(s.BufferSeconds)}\n{s.Fps} кадров/с · {encoder}"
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
