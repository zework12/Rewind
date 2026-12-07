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
    /// <summary>Opens and closes the in-game panel (Alt+Z belongs to the NVIDIA overlay).</summary>
    public string OverlayHotkey { get; set; } = "Alt+C";
    /// <summary>Height of the editor's track area in pixels; 0 = all tracks visible.</summary>
    public double EditorTracksHeight { get; set; }
    /// <summary>Shows and hides the on-screen statistics (Alt+R belongs to the NVIDIA overlay).</summary>
    public string StatsHotkey { get; set; } = "Alt+V";

    public string ScreenshotHotkey { get; set; } = "Alt+S";
    public string RecordHotkey { get; set; } = "Alt+B";

    /// <summary>What a recording favours: "video" (smooth footage, the game may stutter) or "game".</summary>
    public string RecordPriority { get; set; } = "video";
    public string MicHotkey { get; set; } = "Alt+M";
    public string MarkerHotkey { get; set; } = "Alt+N";

    // Features the user can switch off
    public bool ScreenshotEnabled { get; set; } = true;
    public bool RecordingEnabled { get; set; } = true;
    public bool MicHotkeyEnabled { get; set; } = true;
    public bool IndicatorEnabled { get; set; } = true;
    /// <summary>topleft, topright, bottomleft, bottomright.</summary>
    public string IndicatorCorner { get; set; } = "topleft";
    public bool MarkersEnabled { get; set; } = true;
    public bool ShareEnabled { get; set; } = true;
    public bool VerticalEnabled { get; set; } = true;
    public bool VerticalSubtitles { get; set; } = true;
    /// <summary>Saving a replay by voice: off by default, speech recognition keeps the GPU busy.</summary>
    public bool VoiceCommandEnabled { get; set; }
    public string VoiceCommandPhrase { get; set; } = "сохрани";

    // On-screen statistics
    public bool StatsVisible { get; set; }
    /// <summary>basic, extended or custom.</summary>
    public string StatsMode { get; set; } = "basic";
    public List<string> StatsCustom { get; set; } = ["fps", "gpu", "cpu"];
    /// <summary>topleft, topright, bottomleft, bottomright.</summary>
    public string StatsCorner { get; set; } = "topright";
    /// <summary>row or column.</summary>
    public string StatsLayout { get; set; } = "row";
    /// <summary>Background opacity, 0–100.</summary>
    public int StatsBackground { get; set; } = 50;
    /// <summary>small, normal, large.</summary>
    public string StatsSize { get; set; } = "normal";
    /// <summary>white, green, yellow, cyan.</summary>
    public string StatsColor { get; set; } = "white";

    // Game filter (colour matrix over the screen)
    public bool FilterEnabled { get; set; }
    public string FilterPreset { get; set; } = "none";
    public int FilterIntensity { get; set; } = 100;
    public int FilterBrightness { get; set; }
    public int FilterContrast { get; set; }
    public int FilterSaturation { get; set; }
    public int FilterTemperature { get; set; }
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
        if (string.IsNullOrWhiteSpace(OverlayHotkey) || OverlayHotkey == Hotkey) OverlayHotkey = Hotkey == "Alt+C" ? "Alt+Q" : "Alt+C";
        if (string.IsNullOrWhiteSpace(StatsHotkey) || StatsHotkey == Hotkey || StatsHotkey == OverlayHotkey)
            StatsHotkey = Hotkey != "Alt+V" && OverlayHotkey != "Alt+V" ? "Alt+V" : "Alt+B";
        StatsCustom ??= ["fps", "gpu", "cpu"];
        if (string.IsNullOrWhiteSpace(VoiceCommandPhrase)) VoiceCommandPhrase = "сохрани";
        VoiceCommandPhrase = VoiceCommandPhrase.Trim().ToLowerInvariant();
        StatsBackground = Math.Clamp(StatsBackground, 0, 100);
        FilterIntensity = Math.Clamp(FilterIntensity, 0, 100);
        FilterBrightness = Math.Clamp(FilterBrightness, -100, 100);
        FilterContrast = Math.Clamp(FilterContrast, -100, 100);
        FilterSaturation = Math.Clamp(FilterSaturation, -100, 100);
        FilterTemperature = Math.Clamp(FilterTemperature, -100, 100);
    }
}
