using System.IO;
using System.Windows;
using Rewind.Recording;
using Rewind.Services;
using Rewind.Views;
using Forms = System.Windows.Forms;

namespace Rewind;

public partial class App : Application
{
    private const string MutexName = "Local\\Rewind.InstantReplay";
    private const string ShowEventName = "Local\\Rewind.InstantReplay.Show";
    private const string OverlayEventName = "Local\\Rewind.InstantReplay.Overlay";
    private const string RecordEventName = "Local\\Rewind.InstantReplay.Record.";

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private EventWaitHandle? _overlayEvent;
    private readonly List<EventWaitHandle> _commandEvents = new();
    private Forms.NotifyIcon? _tray;
    private Forms.ToolStripMenuItem? _pauseItem;
    private ReplayController? _controller;
    private MainWindow? _window;

    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            Logger.Error("UI exception", e.Exception);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Logger.Error("Fatal", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Logger.Error("Unobserved task", e.Exception);
            e.SetObserved();
        };
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;

        var selftest = Array.IndexOf(args, "--selftest");
        if (selftest >= 0)
        {
            var seconds = selftest + 1 < args.Length && int.TryParse(args[selftest + 1], out var s) ? s : 10;
            var code = await SelfTest.RunAsync(seconds, args.Contains("--sync"), args.Contains("--twice"));
            Shutdown(code);
            return;
        }

        var edittest = Array.IndexOf(args, "--edittest");
        if (edittest >= 0 && edittest + 2 < args.Length)
        {
            Shutdown(await SelfTest.EditorExportAsync(args[edittest + 1], args[edittest + 2]));
            return;
        }

        var playtest = Array.IndexOf(args, "--playtest");
        if (playtest >= 0 && playtest + 2 < args.Length)
        {
            Shutdown(await SelfTest.PlayTestAsync(args[playtest + 1], args[playtest + 2]));
            return;
        }

        var mixdump = Array.IndexOf(args, "--mixdump");
        if (mixdump >= 0 && mixdump + 2 < args.Length)
        {
            Shutdown(await SelfTest.MixDumpAsync(args[mixdump + 1], args[mixdump + 2]));
            return;
        }

        var edittools = Array.IndexOf(args, "--edittools");
        if (edittools >= 0 && edittools + 1 < args.Length)
        {
            Shutdown(await SelfTest.EditorToolsAsync(args[edittools + 1]));
            return;
        }

        var speechtest = Array.IndexOf(args, "--speechtest");
        if (speechtest >= 0 && speechtest + 1 < args.Length)
        {
            Shutdown(await SelfTest.SpeechAsync(args[speechtest + 1], speechtest + 2 < args.Length ? args[speechtest + 2] : "fast"));
            return;
        }

        if (args.Contains("--featuretest"))
        {
            Shutdown(await SelfTest.FeaturesAsync());
            return;
        }

        var filtertest = Array.IndexOf(args, "--filtertest");
        if (filtertest >= 0)
        {
            // Applies a game filter for a few seconds (to look at it), then removes it.
            var fs = AppSettings.Load();
            fs.FilterEnabled = true;
            fs.FilterPreset = filtertest + 1 < args.Length ? args[filtertest + 1] : "bw";
            var ok = ScreenFilter.Apply(fs);
            File.WriteAllText(Path.Combine(AppSettings.LocalDir, "selftest", "filter.txt"), $"applied: {ok}, active: {ScreenFilter.IsActive}");
            await Task.Delay(6000);
            ScreenFilter.Clear();
            Shutdown();
            return;
        }

        if (args.Contains("--overlaytest"))
        {
            // The in-game panel over the screen, no recording; writes selftest\overlay.png.
            var ovSettings = AppSettings.Load();
            ovSettings.IsTransient = true;
            var page = Array.IndexOf(args, "--overlaytest") + 1 < args.Length ? args[Array.IndexOf(args, "--overlaytest") + 1] : "";
            var w = await OverlayWindow.ShowForTestAsync(new ReplayController(ovSettings), page);
            var dir = Path.Combine(AppSettings.LocalDir, "selftest");
            Directory.CreateDirectory(dir);
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(w);
            var root = (FrameworkElement)w.Content;
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX),
                (int)(root.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render(root);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using (var fs = File.Create(Path.Combine(dir, $"overlay{(page.Length > 0 ? "-" + page : "")}.png"))) enc.Save(fs);
            File.WriteAllLines(Path.Combine(dir, "stats.txt"), Rewind.Services.Stats.StatsSampler.Instance.Values.Select(kv => $"{kv.Key} = {kv.Value}")
                .Append($"frames: {Rewind.Services.Stats.StatsSampler.Instance.Frames.Problem ?? "ok"}").Append($"gpu: {Rewind.Services.Stats.StatsSampler.Instance.GpuName}"));
            Shutdown();
            return;
        }

        if (args.Contains("--uitest"))
        {
            // Main window with player and editor pages, no recording (for checks); writes selftest\ui-*.png.
            var uiSettings = AppSettings.Load();
            uiSettings.IsTransient = true;
            var ui = new MainWindow(new ReplayController(uiSettings)) { WindowState = WindowState.Normal };
            ui.Show();
            await ui.RunUiTestAsync();
            ui.AllowClose();
            Shutdown();
            return;
        }

        var editorOnly = Array.IndexOf(args, "--editor");
        if (editorOnly >= 0)
        {
            // Standalone editor (for checks): no recorder, no tray.
            ShutdownMode = ShutdownMode.OnLastWindowClose;
            var standalone = AppSettings.Load();
            standalone.IsTransient = true;
            var editor = new Rewind.Views.EditorView(standalone) { DemoMode = args.Contains("--demo") };
            var host = new Window
            {
                Title = "Монтаж — Rewind",
                Content = editor,
                Width = 1320,
                Height = 860,
                MinWidth = 1000,
                MinHeight = 640,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                WindowState = WindowState.Maximized,
                Background = (System.Windows.Media.Brush)FindResource("BgBrush"),
                Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Rewind;component/Assets/rewind.ico")),
            };
            Rewind.Views.WindowFrame.Apply(host);
            editor.SetCaptionButtons(Rewind.Views.WindowFrame.CreateCaptionButtons(host));
            host.Closing += (_, _) => editor.Shutdown();
            if (Environment.GetEnvironmentVariable("REWIND_OFFSCREEN") == "1")
            {
                host.WindowState = WindowState.Normal; host.WindowStartupLocation = WindowStartupLocation.Manual;
                host.Left = -5000; host.Top = 0; host.Width = 1920; host.Height = 1040; host.ShowActivated = false; host.ShowInTaskbar = false;
            }
            host.Show();
            await editor.NewProjectAsync(args.Skip(editorOnly + 1).Where(System.IO.File.Exists).ToArray());
            if (args.Contains("--demo")) await editor.RunDemoAsync();
            if (args.Contains("--autoplay")) { await Task.Delay(3000); editor.DiagAutoplay(); }
            var tab = Array.IndexOf(args, "--tab");
            if (tab >= 0 && tab + 1 < args.Length) editor.OpenLeftTab(args[tab + 1]);
            return;
        }

        _mutex = new Mutex(true, MutexName, out var isFirst);
        if (!isFirst)
        {
            // "--overlay" opens the in-game panel of the running copy (for shortcuts and automation).
            // We were just started by the user, so we may hand the foreground on; otherwise the panel opens and loses focus at once.
            AllowSetForegroundWindow(-1);
            // "--record video|game" starts or stops a recording in the running copy.
            var rec = Array.IndexOf(args, "--record");
            var target = rec >= 0 ? RecordEventName + (rec + 1 < args.Length && args[rec + 1] == "game" ? "game" : "video")
                : args.Contains("--overlay") ? OverlayEventName : ShowEventName;
            try { EventWaitHandle.OpenExisting(target).Set(); }
            catch (WaitHandleCannotBeOpenedException) { Logger.Warn("Running instance has no show event"); }
            Shutdown();
            return;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => Dispatcher.InvokeAsync(ShowMainWindow), null, -1, false);

        Logger.Info($"Rewind {typeof(App).Assembly.GetName().Version} starting");
        var settings = AppSettings.Load();
        if (settings.StartWithWindows) Autostart.Set(true);
        // A fallback found earlier (say after a driver hiccup) is not forever: probe the best encoder again.
        if (settings.Encoder == VideoEncoder.Auto && settings.ProbedEncoder is VideoEncoder.Cpu or VideoEncoder.Nvidia)
        {
            Logger.Info($"Encoder: re-probing after earlier fallback to {settings.ProbedEncoder}");
            settings.ProbedEncoder = null;
        }

        _controller = new ReplayController(settings);
        _controller.Recorder.StateChanged += () => Dispatcher.InvokeAsync(UpdateTray);
        _controller.PauseChanged += UpdateTray;
        _controller.OverlayRequested += () => OverlayWindow.Toggle(_controller);
        foreach (var mode in new[] { "video", "game" })
        {
            var ev = new EventWaitHandle(false, EventResetMode.AutoReset, RecordEventName + mode);
            _commandEvents.Add(ev);
            ThreadPool.RegisterWaitForSingleObject(ev, (_, _) => Dispatcher.InvokeAsync(() => _controller.ToggleRecordingAsync(mode)), null, -1, false);
        }
        _overlayEvent = new EventWaitHandle(false, EventResetMode.AutoReset, OverlayEventName);
        ThreadPool.RegisterWaitForSingleObject(_overlayEvent, (_, _) => Dispatcher.InvokeAsync(() => { Logger.Info("Overlay requested by command"); OverlayWindow.OpenFromCommand(_controller); }), null, -1, false);
        _controller.StatsToggleRequested += () => StatsHudWindow.Toggle(_controller);
        _controller.SettingsChanged += () =>
        {
            StatsHudWindow.Sync(_controller);
            ScreenFilter.Apply(_controller.Settings);
        };
        CreateTray();
        _controller.Start();
        StatsHudWindow.Sync(_controller);
        ScreenFilter.Apply(settings);

        var minimized = args.Contains("--minimized") || (settings.StartMinimized && args.Contains("--autostart"));
        _window = new MainWindow(_controller);
        if (!minimized) ShowMainWindow();
        else ToastWindow.Show("Rewind работает", $"Сохранение повтора: {settings.Hotkey}. Панель: {settings.OverlayHotkey}");
    }

    /// <summary>The running recorder (null in check modes).</summary>
    public ReplayController? Controller => _controller;

    private void CreateTray()
    {
        var iconStream = GetResourceStream(new Uri("pack://application:,,,/Rewind;component/Assets/rewind.ico"))?.Stream;
        _tray = new Forms.NotifyIcon
        {
            Text = "Rewind — мгновенный повтор",
            Icon = iconStream is null ? System.Drawing.SystemIcons.Application : new System.Drawing.Icon(iconStream),
            Visible = true,
        };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Сохранить повтор", null, (_, _) => _ = _controller?.SaveReplayAsync());
        menu.Items.Add("Открыть Rewind", null, (_, _) => ShowMainWindow());
        menu.Items.Add("Панель Rewind", null, (_, _) => { if (_controller is not null) OverlayWindow.Toggle(_controller); });
        menu.Items.Add("Папка с повторами", null, (_, _) => OpenClipsFolder());
        menu.Items.Add("Начать или остановить запись", null, (_, _) => { if (_controller is not null) _ = _controller.ToggleRecordingAsync(); });
        menu.Items.Add(new Forms.ToolStripSeparator());
        _pauseItem = new Forms.ToolStripMenuItem("Поставить запись на паузу", null, (_, _) =>
        {
            _controller?.TogglePause();
            UpdateTray();
        });
        menu.Items.Add(_pauseItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;
        _tray.MouseClick += (_, me) =>
        {
            if (me.Button == Forms.MouseButtons.Left) ShowMainWindow();
        };
    }

    private void UpdateTray()
    {
        if (_tray is null || _controller is null) return;
        var r = _controller.Recorder;
        _pauseItem!.Text = _controller.IsPaused ? "Продолжить запись" : "Поставить запись на паузу";
        var text = $"Rewind — {r.StatusText}";
        _tray.Text = text.Length > 63 ? text[..63] : text;
    }

    public void OpenClipsFolder()
    {
        if (_controller is null) return;
        Directory.CreateDirectory(_controller.Settings.ClipsFolder);
        System.Diagnostics.Process.Start("explorer.exe", $"\"{_controller.Settings.ClipsFolder}\"");
    }

    public void ShowMainWindow()
    {
        if (_window is null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void ExitApp()
    {
        if (_controller?.Recorder.IsFullRecording == true)
        {
            // Do not lose a running recording on exit: save it first.
            _ = FinishAndExitAsync();
            return;
        }
        _window?.AllowClose();
        _window?.Close();
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        ScreenFilter.Clear();
        _controller?.Dispose();
        Logger.Info("Rewind stopped");
        Shutdown();
    }

    private async Task FinishAndExitAsync()
    {
        await _controller!.ToggleRecordingAsync();
        ExitApp();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        ScreenFilter.Clear();
        _controller?.Dispose();
        base.OnSessionEnding(e);
    }
}
