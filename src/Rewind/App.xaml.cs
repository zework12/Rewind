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

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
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
            var code = await SelfTest.RunAsync(seconds, args.Contains("--sync"));
            Shutdown(code);
            return;
        }

        var edittest = Array.IndexOf(args, "--edittest");
        if (edittest >= 0 && edittest + 2 < args.Length)
        {
            Shutdown(await SelfTest.EditorExportAsync(args[edittest + 1], args[edittest + 2]));
            return;
        }

        var editorOnly = Array.IndexOf(args, "--editor");
        if (editorOnly >= 0)
        {
            // Standalone editor (for checks): no recorder, no tray.
            ShutdownMode = ShutdownMode.OnLastWindowClose;
            var standalone = AppSettings.Load();
            standalone.IsTransient = true;
            var editor = Rewind.Views.EditorWindow.Open(standalone, null, args.Skip(editorOnly + 1).Where(System.IO.File.Exists).ToArray());
            if (args.Contains("--demo")) await editor.RunDemoAsync();
            return;
        }

        _mutex = new Mutex(true, MutexName, out var isFirst);
        if (!isFirst)
        {
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); }
            catch (WaitHandleCannotBeOpenedException) { Logger.Warn("Running instance has no show event"); }
            Shutdown();
            return;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => Dispatcher.InvokeAsync(ShowMainWindow), null, -1, false);

        Logger.Info($"Rewind {typeof(App).Assembly.GetName().Version} starting");
        var settings = AppSettings.Load();
        if (settings.StartWithWindows) Autostart.Set(true);

        _controller = new ReplayController(settings);
        _controller.Recorder.StateChanged += () => Dispatcher.InvokeAsync(UpdateTray);
        CreateTray();
        _controller.Start();

        var minimized = args.Contains("--minimized") || (settings.StartMinimized && args.Contains("--autostart"));
        _window = new MainWindow(_controller);
        if (!minimized) ShowMainWindow();
        else ToastWindow.Show("Rewind работает", $"Запись последних минут активна. Сохранение повтора: {settings.Hotkey}");
    }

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
        menu.Items.Add("Папка с повторами", null, (_, _) => OpenClipsFolder());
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

    private void ShowMainWindow()
    {
        if (_window is null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void ExitApp()
    {
        _window?.AllowClose();
        _window?.Close();
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        _controller?.Dispose();
        Logger.Info("Rewind stopped");
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _controller?.Dispose();
        base.OnSessionEnding(e);
    }
}
