using System.IO;
using System.Text.Json;

namespace Rewind.Services;

public enum VideoEncoder { Auto, IntelQsv, Nvidia, Cpu }

public enum VideoQuality { High, Balanced, Compact }

/// <summary>User settings persisted as JSON in %APPDATA%\Rewind\settings.json.</summary>
public sealed class AppSettings
{
    public static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Rewind");

    public static readonly string LocalDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rewind");

    private static readonly string SettingsFile = Path.Combine(DataDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    // Buffer
    public int BufferSeconds { get; set; } = 300;

    // Video
    public int Fps { get; set; } = 60;
    public int MonitorIndex { get; set; }
    /// <summary>Output height in pixels; 0 keeps the native resolution.</summary>
    public int OutputHeight { get; set; }
    public VideoQuality Quality { get; set; } = VideoQuality.Balanced;
    public VideoEncoder Encoder { get; set; } = VideoEncoder.Auto;
    /// <summary>Encoder chosen by the auto probe; reused until the probe is reset.</summary>
    public VideoEncoder? ProbedEncoder { get; set; }
    public bool DrawCursor { get; set; } = true;

    // Audio tracks
    public bool MicEnabled { get; set; } = true;
    /// <summary>WASAPI endpoint id; null means the default communications microphone.</summary>
    public string? MicDeviceId { get; set; }
    public bool VoiceEnabled { get; set; } = true;
    /// <summary>Process name (without .exe) captured as the voice chat track; empty means detect automatically.</summary>
    public string VoiceApp { get; set; } = "";
    public bool DesktopEnabled { get; set; } = true;

    // Behaviour
    public string Hotkey { get; set; } = "Alt+X";
    public string ClipsFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Rewind");
    public bool PlaySaveSound { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;
    public bool StartMinimized { get; set; } = true;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsFile), JsonOptions);
                if (loaded is not null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Settings load failed: {ex.Message}");
        }
        return new AppSettings();
    }

    /// <summary>When set (self-test), changes are never written to disk.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsTransient { get; set; }

    public void Save()
    {
        if (IsTransient) return;
        try
        {
            Normalize();
            Directory.CreateDirectory(DataDir);
            var tmp = SettingsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tmp, SettingsFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Settings save failed: {ex.Message}");
        }
    }

    public AppSettings Clone()
    {
        var copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;
        copy.IsTransient = IsTransient;
        return copy;
    }

    private void Normalize()
    {
        BufferSeconds = Math.Clamp(BufferSeconds, 15, 1200);
        Fps = Fps is 30 or 60 or 120 ? Fps : 60;
        OutputHeight = OutputHeight is 0 or 720 or 1080 or 1440 ? OutputHeight : 0;
        MonitorIndex = Math.Max(0, MonitorIndex);
        VoiceApp = (VoiceApp ?? "").Trim();
        if (VoiceApp.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) VoiceApp = VoiceApp[..^4];
        if (string.IsNullOrWhiteSpace(ClipsFolder))
            ClipsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Rewind");
        if (string.IsNullOrWhiteSpace(Hotkey)) Hotkey = "Alt+X";
    }
}
