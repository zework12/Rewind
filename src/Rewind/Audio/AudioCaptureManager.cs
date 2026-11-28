using NAudio.CoreAudioApi;
using Rewind.Services;

namespace Rewind.Audio;

/// <summary>
/// Keeps the three capture sources alive: microphone, the voice's app (process-tree loopback, include)
/// and everything else (process-tree loopback, exclude). Re-attaches when the app restarts,
/// the default microphone changes or a device disappears. All (re)starts run off the UI thread.
/// </summary>
public sealed class AudioCaptureManager : IDisposable
{
    private const int WatchdogMs = 1500;

    private readonly object _sync = new();
    private readonly Timer _watchdog;
    private AppSettings _settings;
    private WasapiSource? _mic;
    private WasapiSource? _voice;
    private WasapiSource? _desktop;
    private string? _micDefaultId;
    private int? _voicePid;
    private bool _started;
    private bool _disposed;

    public AudioCaptureManager(AppSettings settings)
    {
        _settings = settings;
        _watchdog = new Timer(_ => Check(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public AudioTrack Mic { get; } = new(TrackKind.Mic);
    public AudioTrack Voice { get; } = new(TrackKind.Voice);
    public AudioTrack Desktop { get; } = new(TrackKind.Desktop);

    public IReadOnlyList<AudioTrack> Tracks => [Mic, Voice, Desktop];

    /// <summary>App currently captured as the voice chat track (chosen in settings or detected), e.g. "Discord".</summary>
    public string VoiceAppName => _voiceApp ?? "";

    private bool IsAutoVoice => string.IsNullOrWhiteSpace(_settings.VoiceApp);

    private string? _voiceApp;
    private string? _pendingApp;
    private int _pendingCount;

    /// <summary>
    /// The app to capture: the one from settings, or in automatic mode the detected one. A program that has just
    /// taken the microphone (a call started) is switched to at once, so the first words of a call are not lost.
    /// Any other change must hold for two checks in a row (about 3 s) so a notification sound never steals the track.
    /// </summary>
    private string? ResolveVoiceApp()
    {
        if (!_settings.VoiceEnabled) return null;
        if (!IsAutoVoice) return _settings.VoiceApp;

        var detected = ProcessFinder.DetectVoiceApp(_voiceApp, out var detectedUsesMic);
        _voiceInCall = detectedUsesMic;
        if (string.Equals(detected, _voiceApp, StringComparison.OrdinalIgnoreCase))
        {
            _pendingApp = null;
            return _voiceApp;
        }
        var currentGone = _voiceApp is null || ProcessFinder.FindRootProcess(_voiceApp) is null;
        if (currentGone || detectedUsesMic || detected is null && _voiceApp is null)
        {
            _pendingApp = null;
            return detected;
        }

        if (string.Equals(detected, _pendingApp, StringComparison.OrdinalIgnoreCase)) _pendingCount++;
        else
        {
            _pendingApp = detected;
            _pendingCount = 1;
        }
        return _pendingCount >= 2 ? detected : _voiceApp;
    }

    /// <summary>Starts capturing in the background; tracks deliver silence until their source is up.</summary>
    public void Start()
    {
        _started = true;
        Mic.Status = Voice.Status = Desktop.Status = "Подключение…";
        Task.Run(() =>
        {
            lock (_sync)
            {
                if (_disposed) return;
                RestartAll();
            }
            Arm();
        });
    }

    public void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        if (!_started) return;
        Task.Run(() =>
        {
            lock (_sync)
            {
                if (!_disposed) RestartAll();
            }
        });
    }

    private void Arm()
    {
        try { _watchdog.Change(WatchdogMs, Timeout.Infinite); }
        catch (ObjectDisposedException) { /* shutting down */ }
    }

    private void RestartAll()
    {
        StopMic();
        StopVoice();
        StopDesktop();
        StartMic();
        _voiceApp = ResolveVoiceApp();
        _voicePid = _voiceApp is null ? null : ProcessFinder.FindRootProcess(_voiceApp);
        StartVoice();
        StartDesktop();
    }

    private void StartMic()
    {
        Mic.IsEnabled = _settings.MicEnabled;
        Mic.Clear();
        if (!_settings.MicEnabled)
        {
            Mic.Status = "Выключен";
            return;
        }
        try
        {
            _micDefaultId = _settings.MicDeviceId is null ? DefaultMicId() : null;
            var deviceId = _settings.MicDeviceId ?? PickAutoMic();
            _micActiveId = deviceId;
            _micStartedTick = Environment.TickCount64;
            Mic.ResetSignal();
            _mic = WasapiSource.StartMicrophone(deviceId, Mic);
            var name = MicName(deviceId) ?? "Микрофон";
            Mic.Status = _settings.MicDeviceId is not null || _silentMics.Count == 0
                ? name
                : $"{name} — выбран автоматически";
        }
        catch (Exception ex)
        {
            Logger.Warn($"Mic start failed: {ex.Message}");
            Mic.Status = "Микрофон не найден";
        }
    }

    private bool _voiceInCall;
    private long _callStartTick;
    private string? _micWarningKind;

    private const long SilentDeviceMs = 15_000;   // exact zeros this long: the device is muted or not in use
    private const long QuietInCallMs = 90_000;    // a call in progress but no speech on the mic this long

    /// <summary>Current microphone problem in plain words, or null when the microphone works.</summary>
    public string? MicWarning { get; private set; }

    /// <summary>Raised (on a worker thread) when a new microphone problem appears.</summary>
    public event Action<string>? MicWarningRaised;

    private void CheckMicHealth()
    {
        var now = Environment.TickCount64;
        if (_voiceInCall) { if (_callStartTick == 0) _callStartTick = now; }
        else _callStartTick = 0;

        string? kind = null, text = null;
        if (_settings.MicEnabled && _mic is { HasFaulted: false } && now - _micStartedTick > SilentDeviceMs)
        {
            var name = MicName(_micActiveId) ?? "Микрофон";
            if (Mic.LastSignalTick == 0)
            {
                kind = "silent";
                text = $"«{name}» не передаёт звук. Проверьте, не выключен ли микрофон на гарнитуре, или выберите другой в разделе «Запись и звук».";
            }
            else if (_callStartTick != 0)
            {
                var since = Math.Max(Math.Max(_callStartTick, _micStartedTick), Mic.LastLoudTick);
                if (now - since > QuietInCallMs)
                {
                    kind = "quiet";
                    text = $"Идёт разговор в {_voiceApp}, но «{name}» не слышит голос уже полторы минуты. Возможно, выбран не тот микрофон.";
                }
            }
        }

        MicWarning = text;
        if (kind is not null && kind != _micWarningKind)
        {
            Logger.Warn($"Mic warning ({kind}): {text}");
            try { MicWarningRaised?.Invoke(text!); }
            catch (Exception ex) { Logger.Warn($"MicWarningRaised handler: {ex.Message}"); }
        }
        _micWarningKind = kind;
    }

    private string? _micActiveId;
    private long _micStartedTick;
    /// <summary>Microphones that delivered only digital silence (muted headset, unused device).</summary>
    private readonly HashSet<string> _silentMics = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Automatic microphone: the Windows default, unless it was found to deliver only digital zeros; then the
    /// first other active microphone, preferring NVIDIA Broadcast (a processed voice feed set up deliberately).
    /// </summary>
    private string? PickAutoMic()
    {
        var def = DefaultMicId();
        if (def is not null && !_silentMics.Contains(def)) return def;
        var alternatives = ListMicrophones()
            .Where(m => !_silentMics.Contains(m.Id))
            .OrderByDescending(m => m.Name.Contains("Broadcast", StringComparison.OrdinalIgnoreCase))
            .ToList();
        return alternatives.Count > 0 ? alternatives[0].Id : def;
    }

    private void StartVoice()
    {
        Voice.IsEnabled = _settings.VoiceEnabled;
        Voice.Clear();
        if (!_settings.VoiceEnabled)
        {
            Voice.Status = "Выключен";
            return;
        }
        if (_voicePid is null)
        {
            Voice.Status = IsAutoVoice
                ? "Автоматически: программа голосового чата не обнаружена"
                : $"{_settings.VoiceApp} не запущен, ожидание запуска";
            return;
        }
        try
        {
            _voice = WasapiSource.StartProcess(_voicePid.Value, includeTree: true, Voice);
            Voice.Status = IsAutoVoice ? $"Автоматически: {_voiceApp}" : _voiceApp!;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Voice capture failed: {ex.Message}");
            Voice.Status = "Не удалось подключиться";
        }
    }

    private void StartDesktop()
    {
        Desktop.IsEnabled = _settings.DesktopEnabled;
        Desktop.Clear();
        if (!_settings.DesktopEnabled)
        {
            Desktop.Status = "Выключен";
            return;
        }
        try
        {
            // Exclude the voice chat app so conversation audio never lands in the system track twice.
            // Without it, excluding our own process still yields "all system audio".
            var exclude = _voicePid ?? Environment.ProcessId;
            _desktop = WasapiSource.StartProcess(exclude, includeTree: false, Desktop);
            Desktop.Status = _voicePid is null ? "Весь системный звук" : $"Весь системный звук, кроме {_voiceApp}";
        }
        catch (Exception ex)
        {
            Logger.Warn($"Desktop capture failed: {ex.Message}");
            Desktop.Status = "Не удалось подключиться";
        }
    }

    private void Check()
    {
        try
        {
            lock (_sync)
            {
                if (_disposed || !_started) return;
                var s = _settings;

                var defaultChanged = s.MicDeviceId is null && DefaultMicId() != _micDefaultId;
                if (defaultChanged) _silentMics.Clear(); // a new default deserves a fresh chance

                // In automatic mode a device that gives exact zeros for 5 s is muted or unused: try another one.
                var silentTooLong = s.MicEnabled && s.MicDeviceId is null && _mic is { HasFaulted: false } &&
                                    _micActiveId is not null && Mic.LastSignalTick == 0 &&
                                    Environment.TickCount64 - _micStartedTick > 5000 &&
                                    ListMicrophones().Any(m => !_silentMics.Contains(m.Id) && m.Id != _micActiveId);
                if (silentTooLong)
                {
                    Logger.Info($"Microphone {MicName(_micActiveId)} delivers only silence; switching");
                    _silentMics.Add(_micActiveId!);
                }

                if (s.MicEnabled && (_mic is null || _mic.HasFaulted || defaultChanged || silentTooLong))
                {
                    StopMic();
                    StartMic();
                }

                var app = ResolveVoiceApp();
                var pid = app is null ? null : ProcessFinder.FindRootProcess(app);
                if (pid != _voicePid)
                {
                    // The excluded process changes too, so both app sources are rebuilt together.
                    Logger.Info($"Voice app '{_voiceApp ?? "-"}' ({_voicePid?.ToString() ?? "-"}) -> '{app ?? "-"}' ({pid?.ToString() ?? "-"})");
                    StopVoice();
                    StopDesktop();
                    _voiceApp = app;
                    _voicePid = pid;
                    StartVoice();
                    StartDesktop();
                }
                else
                {
                    if (s.VoiceEnabled && _voicePid is not null && (_voice is null || _voice.HasFaulted))
                    {
                        StopVoice();
                        StartVoice();
                    }
                    if (s.DesktopEnabled && (_desktop is null || _desktop.HasFaulted))
                    {
                        StopDesktop();
                        StartDesktop();
                    }
                }

                CheckMicHealth();
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Audio watchdog: {ex.Message}");
        }
        finally
        {
            if (!_disposed) Arm(); // one-shot re-arm: a slow check never piles up timer callbacks
        }
    }

    private static string? DefaultMicId()
    {
        try
        {
            using var e = new MMDeviceEnumerator();
            if (!e.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console)) return null;
            using var d = e.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            return d.ID;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Default mic query failed: {ex.Message}");
            return null;
        }
    }

    private static string? MicName(string? id)
    {
        try
        {
            using var e = new MMDeviceEnumerator();
            using var d = id is null ? e.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console) : e.GetDevice(id);
            return d.FriendlyName;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Mic name query failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Active microphones as (id, name) for the settings page.</summary>
    public static List<(string Id, string Name)> ListMicrophones()
    {
        var list = new List<(string, string)>();
        try
        {
            using var e = new MMDeviceEnumerator();
            foreach (var d in e.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (d) list.Add((d.ID, d.FriendlyName));
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Mic enumeration failed: {ex.Message}");
        }
        return list;
    }

    private void StopMic()
    {
        _mic?.Dispose();
        _mic = null;
    }

    private void StopVoice()
    {
        _voice?.Dispose();
        _voice = null;
    }

    private void StopDesktop()
    {
        _desktop?.Dispose();
        _desktop = null;
    }

    public void Dispose()
    {
        _disposed = true;
        _watchdog.Dispose();
        lock (_sync)
        {
            StopMic();
            StopVoice();
            StopDesktop();
        }
    }
}
