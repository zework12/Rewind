using NAudio.CoreAudioApi;
using Rewind.Services;

namespace Rewind.Audio;

/// <summary>
/// Keeps the three capture sources alive: microphone, the friend's app (process-tree loopback, include)
/// and everything else (process-tree loopback, exclude). Re-attaches when the app restarts,
/// the default microphone changes or a device disappears. All (re)starts run off the UI thread.
/// </summary>
public sealed class AudioCaptureManager : IDisposable
{
    private const int WatchdogMs = 3000;

    private readonly object _sync = new();
    private readonly Timer _watchdog;
    private AppSettings _settings;
    private WasapiSource? _mic;
    private WasapiSource? _friend;
    private WasapiSource? _desktop;
    private string? _micDefaultId;
    private int? _friendPid;
    private bool _started;
    private bool _disposed;

    public AudioCaptureManager(AppSettings settings)
    {
        _settings = settings;
        _watchdog = new Timer(_ => Check(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public AudioTrack Mic { get; } = new(TrackKind.Mic);
    public AudioTrack Friend { get; } = new(TrackKind.Friend);
    public AudioTrack Desktop { get; } = new(TrackKind.Desktop);

    public IReadOnlyList<AudioTrack> Tracks => [Mic, Friend, Desktop];

    /// <summary>Name shown in the friend track title, e.g. "Discord".</summary>
    public string FriendAppName => _settings.FriendApp;

    /// <summary>Starts capturing in the background; tracks deliver silence until their source is up.</summary>
    public void Start()
    {
        _started = true;
        Mic.Status = Friend.Status = Desktop.Status = "Подключение…";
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
        StopFriend();
        StopDesktop();
        StartMic();
        _friendPid = _settings.FriendEnabled ? ProcessFinder.FindRootProcess(_settings.FriendApp) : null;
        StartFriend();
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
            _mic = WasapiSource.StartMicrophone(_settings.MicDeviceId, Mic);
            Mic.Status = MicName(_settings.MicDeviceId) ?? "Микрофон";
        }
        catch (Exception ex)
        {
            Logger.Warn($"Mic start failed: {ex.Message}");
            Mic.Status = "Микрофон не найден";
        }
    }

    private void StartFriend()
    {
        Friend.IsEnabled = _settings.FriendEnabled;
        Friend.Clear();
        if (!_settings.FriendEnabled)
        {
            Friend.Status = "Выключен";
            return;
        }
        if (_friendPid is null)
        {
            Friend.Status = $"{_settings.FriendApp} не запущен — жду";
            return;
        }
        try
        {
            _friend = WasapiSource.StartProcess(_friendPid.Value, includeTree: true, Friend);
            Friend.Status = _settings.FriendApp;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Friend capture failed: {ex.Message}");
            Friend.Status = "Не удалось подключиться";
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
            // Exclude the friend's app so its voices never land in the desktop track twice.
            // Without it, excluding our own process still yields "all system audio".
            var exclude = _friendPid ?? Environment.ProcessId;
            _desktop = WasapiSource.StartProcess(exclude, includeTree: false, Desktop);
            Desktop.Status = _friendPid is null ? "Весь звук" : $"Весь звук, кроме {_settings.FriendApp}";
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

                if (s.MicEnabled &&
                    (_mic is null || _mic.HasFaulted || (s.MicDeviceId is null && DefaultMicId() != _micDefaultId)))
                {
                    StopMic();
                    StartMic();
                }

                var pid = s.FriendEnabled ? ProcessFinder.FindRootProcess(s.FriendApp) : null;
                if (pid != _friendPid)
                {
                    // The excluded process changes too, so both app sources are rebuilt together.
                    Logger.Info($"Friend app '{s.FriendApp}' pid {_friendPid?.ToString() ?? "-"} -> {pid?.ToString() ?? "-"}");
                    StopFriend();
                    StopDesktop();
                    _friendPid = pid;
                    StartFriend();
                    StartDesktop();
                }
                else
                {
                    if (s.FriendEnabled && _friendPid is not null && (_friend is null || _friend.HasFaulted))
                    {
                        StopFriend();
                        StartFriend();
                    }
                    if (s.DesktopEnabled && (_desktop is null || _desktop.HasFaulted))
                    {
                        StopDesktop();
                        StartDesktop();
                    }
                }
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

    private void StopFriend()
    {
        _friend?.Dispose();
        _friend = null;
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
            StopFriend();
            StopDesktop();
        }
    }
}
