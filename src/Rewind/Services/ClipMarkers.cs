using System.IO;
using System.Text.Json;

namespace Rewind.Services;

/// <summary>Moments marked during play, stored next to the clip as "&lt;clip&gt;.mp4.markers.json" (seconds from its start).</summary>
public static class ClipMarkers
{
    public static string PathOf(string clip) => clip + ".markers.json";

    public static void Write(string clip, IReadOnlyCollection<double> seconds)
    {
        if (seconds.Count == 0) return;
        try
        {
            File.WriteAllText(PathOf(clip), JsonSerializer.Serialize(seconds.Select(s => Math.Round(s, 3)).Order().ToArray()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Markers not saved for {clip}: {ex.Message}");
        }
    }

    public static IReadOnlyList<TimeSpan> Read(string clip)
    {
        try
        {
            var file = PathOf(clip);
            if (!File.Exists(file)) return [];
            return (JsonSerializer.Deserialize<double[]>(File.ReadAllText(file)) ?? []).Select(TimeSpan.FromSeconds).ToList();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Keeps the markers with the clip when it is renamed or deleted.</summary>
    public static void Move(string from, string to)
    {
        try
        {
            if (File.Exists(PathOf(from))) File.Move(PathOf(from), PathOf(to), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void Delete(string clip)
    {
        try { File.Delete(PathOf(clip)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
