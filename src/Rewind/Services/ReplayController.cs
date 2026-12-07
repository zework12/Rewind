using System.IO;
using System.Windows;
using Rewind.Audio;
using Rewind.Recording;
using Rewind.Views;

namespace Rewind.Services;

/// <summary>Glue between the recorder, hotkey, tray and windows. All public members are called on the UI thread.</summary>
public sealed class ReplayController : IDisposable
{
    private readonly Dictionary<string, HotkeyService> _keys = new();
    private readonly Dictionary<string, string> _keyGestures = new();
    private readonly Dictionary<string, bool> _keyOk = new();
    private bool _saving;

    public ReplayController(AppSettings settings)
    {
        Settings = settings;
        Audio = new AudioCaptureManager(settings);
        Recorder = new ReplayRecorder(settings, Audio);
        for (var i = 0; i < HotkeyActions.All.Length; i++)
        {
            var id = HotkeyActions.All[i].Id;
            var hk = new HotkeyService(0x5257 + i);
            hk.Pressed += () => OnHotkey(id);
            _keys[id] = hk;
        }
        Voice = new VoiceCommand(Audio.Mic, () =>
        {
            if (Settings.IndicatorEnabled) IndicatorWindow.Flash(this, "Команда услышана: сохраняю повтор");
            _ = SaveReplayAsync();
        });
        Audio.MicWarningRaised += text => System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            ToastWindow.Show("Микрофон не записывает голос", text, isError: true));
    }

    public AppSettings Settings { get; private set; }
    public AudioCaptureManager Audio { get; }
    public ReplayRecorder Recorder { get; }
    public VoiceCommand Voice { get; }
    public bool IsHotkeyRegistered => IsRegistered("save");
    public bool IsOverlayHotkeyRegistered => IsRegistered("overlay");
    public bool IsStatsHotkeyRegistered => IsRegistered("stats");

    /// <summary>False when another program owns the shortcut (a switched-off feature counts as fine).</summary>
    public bool IsRegistered(string id) => !_keyOk.TryGetValue(id, out var ok) || ok;

    /// <summary>Raised when a full recording starts or stops.</summary>
    public event Action? RecordingChanged;

    /// <summary>The statistics hotkey was pressed.</summary>
    public event Action? StatsToggleRequested;

    /// <summary>Raised after settings were applied (on the UI thread).</summary>
    public event Action? SettingsChanged;
    public bool IsPaused { get; private set; }

    /// <summary>The panel hotkey was pressed.</summary>
    public event Action? OverlayRequested;

    /// <summary>Raised after pause or resume.</summary>
    public event Action? PauseChanged;

    /// <summary>Raised after a clip file is written (path).</summary>
    public event Action<string>? ClipSaved;

    public void Start()
    {
        RegisterHotkeys();
        Audio.Start();
        Voice.Apply(Settings);
        Recorder.Start();
        if (!IsHotkeyRegistered)
            ToastWindow.Show("Клавиша занята", $"{Settings.Hotkey} уже использует другая программа. Выберите другую в настройках.", isError: true);
        else if (!IsOverlayHotkeyRegistered)
            ToastWindow.Show("Клавиша панели занята", $"{Settings.OverlayHotkey} уже использует другая программа. Выберите другую в настройках.", isError: true);
    }

    /// <summary>Applies a changed copy of the settings to every component and persists it.</summary>
    public void ApplySettings(AppSettings updated)
    {
        var autostartChanged = updated.StartWithWindows != Settings.StartWithWindows;
        var audioChanged = updated.MicEnabled != Settings.MicEnabled || updated.MicDeviceId != Settings.MicDeviceId ||
                           updated.VoiceEnabled != Settings.VoiceEnabled || updated.VoiceApp != Settings.VoiceApp ||
                           updated.DesktopEnabled != Settings.DesktopEnabled;
        updated.Save();
        Settings = updated;
        RegisterHotkeys();
        if (autostartChanged) Autostart.Set(updated.StartWithWindows);
        if (audioChanged) Audio.ApplySettings(updated);
        if (!IsPaused) Recorder.ApplySettings(updated);
        Voice.Apply(updated);
        IndicatorWindow.Update(this);
        SettingsChanged?.Invoke();
    }

    /// <summary>(Re)registers every shortcut whose key or on/off state changed.</summary>
    private void RegisterHotkeys()
    {
        // Unregister changed ones first so two actions can swap keys.
        var wanted = HotkeyActions.All.ToDictionary(a => a.Id, a => a.IsOn(Settings) ? a.Get(Settings) : "");
        foreach (var (id, gesture) in wanted)
            if (!_keyGestures.TryGetValue(id, out var old) || old != gesture) _keys[id].Unregister();
        foreach (var (id, gesture) in wanted)
        {
            if (_keyGestures.TryGetValue(id, out var old) && old == gesture) continue;
            _keyGestures[id] = gesture;
            _keyOk[id] = gesture.Length == 0 || _keys[id].Register(gesture);
        }
    }

    private void OnHotkey(string id)
    {
        switch (id)
        {
            case "save": _ = SaveReplayAsync(); break;
            case "overlay": OverlayRequested?.Invoke(); break;
            case "stats": StatsToggleRequested?.Invoke(); break;
            case "screenshot": _ = TakeScreenshotAsync(); break;
            case "record": _ = ToggleRecordingAsync(); break;
            case "mic": ToggleMic(); break;
            case "marker": AddMarker(); break;
        }
    }

    public async Task TakeScreenshotAsync()
    {
        try
        {
            var path = await ClipTools.ScreenshotAsync(Settings);
            if (Settings.PlaySaveSound) Chime.Play();
            IndicatorWindow.Flash(this, "Снимок экрана сохранён", Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            Logger.Error("Screenshot failed", ex);
            ToastWindow.Show("Снимок не сохранён", ex.Message, isError: true);
        }
    }

    private bool _recordingBusy;

    /// <summary>Starts a recording without a length limit, or stops it and saves the file.</summary>
    public async Task ToggleRecordingAsync()
    {
        if (_recordingBusy) return;
        _recordingBusy = true;
        try
        {
            if (!Recorder.IsFullRecording)
            {
                if (IsPaused || Recorder.State != RecorderState.Recording)
                {
                    ToastWindow.Show("Запись не началась", IsPaused ? "Запись на паузе." : "Захват экрана ещё запускается.", isError: true);
                    return;
                }
                Recorder.StartFullRecording();
                if (!Settings.IndicatorEnabled) ToastWindow.Show("Запись началась", $"Остановить: {Settings.RecordHotkey}");
            }
            else
            {
                RecordingChanged?.Invoke();
                IndicatorWindow.Update(this);
                ToastWindow.Show("Сохранение записи…", "", sticky: true);
                var path = await Recorder.StopFullRecordingAsync();
                if (Settings.PlaySaveSound) Chime.Play();
                ToastWindow.Show("Запись сохранена", Path.GetFileName(path));
                ClipSaved?.Invoke(path);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Recording failed", ex);
            ToastWindow.Show("Ошибка записи", ex.Message, isError: true);
        }
        finally
        {
            _recordingBusy = false;
            RecordingChanged?.Invoke();
            IndicatorWindow.Update(this);
        }
    }

    /// <summary>Starts a recording favouring "video" or "game" (remembered for the shortcut), or stops the running one.</summary>
    public Task ToggleRecordingAsync(string priority)
    {
        if (!Recorder.IsFullRecording && Settings.RecordPriority != priority)
        {
            var s = Settings.Clone();
            s.RecordPriority = priority;
            ApplySettings(s);
        }
        return ToggleRecordingAsync();
    }

    public void ToggleMic()
    {
        var s = Settings.Clone();
        s.MicEnabled = !s.MicEnabled;
        ApplySettings(s);
        if (!s.IndicatorEnabled || s.MicEnabled)
            IndicatorWindow.Flash(this, s.MicEnabled ? "Микрофон снова записывается" : "Микрофон выключен в записи");
    }

    public void AddMarker()
    {
        if (!Settings.MarkersEnabled) return;
        Recorder.AddMarker();
        IndicatorWindow.Flash(this, "Метка поставлена", "Будет видна на ленте в редакторе");
    }

    public void TogglePause()
    {
        IsPaused = !IsPaused;
        if (IsPaused)
        {
            Recorder.Stop(RecorderState.Paused);
            ToastWindow.Show("Запись на паузе", "Повторы не сохраняются, пока запись выключена.");
        }
        else
        {
            Recorder.ApplySettings(Settings);
            Recorder.Start();
            ToastWindow.Show("Запись продолжается", $"Сохранить повтор: {Settings.Hotkey}");
        }
        PauseChanged?.Invoke();
    }

    public async Task SaveReplayAsync()
    {
        if (_saving) return;
        if (IsPaused || Recorder.State != RecorderState.Recording)
        {
            ToastWindow.Show("Повтор не сохранён", IsPaused ? "Запись на паузе." : "Запись ещё не началась.", isError: true);
            return;
        }
        _saving = true;
        try
        {
            var seconds = Math.Min(Recorder.BufferedSeconds, Settings.BufferSeconds);
            ToastWindow.Show("Сохранение повтора…", $"Последние {TimeText(seconds)}", sticky: true);
            var path = await Recorder.SaveReplayAsync(TimeSpan.FromSeconds(Settings.BufferSeconds));
            if (Settings.PlaySaveSound) Chime.Play();
            ToastWindow.Show("Повтор сохранён", $"{TimeText(seconds)} · {Path.GetFileName(path)}");
            ClipSaved?.Invoke(path);
        }
        catch (Exception ex)
        {
            Logger.Error("Save failed", ex);
            ToastWindow.Show("Не удалось сохранить", ex.Message, isError: true);
        }
        finally
        {
            _saving = false;
        }
    }

    public static string TimeText(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}:{t.Seconds:00} мин" : $"{t.Seconds} с";
    }

    public void Dispose()
    {
        foreach (var hk in _keys.Values) hk.Dispose();
        Voice.Dispose();
        Recorder.Dispose();
        Audio.Dispose();
    }
}
