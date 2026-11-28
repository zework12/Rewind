using System.IO;
using System.Windows;
using Rewind.Audio;
using Rewind.Recording;
using Rewind.Views;

namespace Rewind.Services;

/// <summary>Glue between the recorder, hotkey, tray and windows. All public members are called on the UI thread.</summary>
public sealed class ReplayController : IDisposable
{
    private readonly HotkeyService _hotkey = new();
    private bool _saving;

    public ReplayController(AppSettings settings)
    {
        Settings = settings;
        Audio = new AudioCaptureManager(settings);
        Recorder = new ReplayRecorder(settings, Audio);
        _hotkey.Pressed += () => _ = SaveReplayAsync();
        Audio.MicWarningRaised += text => System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            ToastWindow.Show("Микрофон не записывает голос", text, isError: true));
    }

    public AppSettings Settings { get; private set; }
    public AudioCaptureManager Audio { get; }
    public ReplayRecorder Recorder { get; }
    public bool IsHotkeyRegistered { get; private set; }
    public bool IsPaused { get; private set; }

    /// <summary>Raised after a clip file is written (path).</summary>
    public event Action<string>? ClipSaved;

    public void Start()
    {
        IsHotkeyRegistered = _hotkey.Register(Settings.Hotkey);
        Audio.Start();
        Recorder.Start();
        if (!IsHotkeyRegistered)
            ToastWindow.Show("Клавиша занята", $"{Settings.Hotkey} уже использует другая программа. Выберите другую в настройках.", isError: true);
    }

    /// <summary>Applies a changed copy of the settings to every component and persists it.</summary>
    public void ApplySettings(AppSettings updated)
    {
        var hotkeyChanged = updated.Hotkey != Settings.Hotkey;
        var autostartChanged = updated.StartWithWindows != Settings.StartWithWindows;
        var audioChanged = updated.MicEnabled != Settings.MicEnabled || updated.MicDeviceId != Settings.MicDeviceId ||
                           updated.VoiceEnabled != Settings.VoiceEnabled || updated.VoiceApp != Settings.VoiceApp ||
                           updated.DesktopEnabled != Settings.DesktopEnabled;
        updated.Save();
        Settings = updated;
        if (hotkeyChanged) IsHotkeyRegistered = _hotkey.Register(updated.Hotkey);
        if (autostartChanged) Autostart.Set(updated.StartWithWindows);
        if (audioChanged) Audio.ApplySettings(updated);
        if (!IsPaused) Recorder.ApplySettings(updated);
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
        _hotkey.Dispose();
        Recorder.Dispose();
        Audio.Dispose();
    }
}
