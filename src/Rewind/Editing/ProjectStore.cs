using System.IO;
using System.Text.Json;
using Rewind.Services;

namespace Rewind.Editing;

/// <summary>A saved edit as listed on the home page.</summary>
public sealed record ProjectInfo(string Path, string Name, DateTime Modified, TimeSpan Duration, int Segments, string? FirstClip);

/// <summary>
/// Edits live as separate JSON files in %LOCALAPPDATA%\Rewind\editor\projects; the home page lists them and the
/// editor opens one at a time. The single edit of earlier versions (editor\project.json) becomes the first project.
/// </summary>
public static class ProjectStore
{
    public static readonly string Dir = System.IO.Path.Combine(AppSettings.LocalDir, "editor", "projects");

    /// <summary>Moves the pre-project edit into the projects folder once.</summary>
    public static void MigrateLegacy()
    {
        try
        {
            if (!File.Exists(EditProject.DefaultPath)) return;
            Directory.CreateDirectory(Dir);
            var target = NewPath();
            File.Move(EditProject.DefaultPath, target);
            Logger.Info($"Editor: earlier edit moved to {target}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Editor: legacy project not moved: {ex.Message}");
        }
    }

    public static string NewPath()
    {
        Directory.CreateDirectory(Dir);
        return System.IO.Path.Combine(Dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.json");
    }

    /// <summary>Next free default name: «Проект 1», «Проект 2», …</summary>
    public static string NextName()
    {
        var used = List().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var n = 1; ; n++)
            if (!used.Contains($"Проект {n}")) return $"Проект {n}";
    }

    /// <summary>Saved projects, most recently changed first. Unreadable files are skipped.</summary>
    public static List<ProjectInfo> List()
    {
        var list = new List<ProjectInfo>();
        if (!Directory.Exists(Dir)) return list;
        foreach (var file in Directory.EnumerateFiles(Dir, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                var name = root.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
                var duration = 0.0;
                var count = 0;
                string? first = null;
                if (root.TryGetProperty("Segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in segs.EnumerateArray())
                    {
                        count++;
                        var freeze = s.TryGetProperty("FreezeSec", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetDouble() : 0;
                        var speed = s.TryGetProperty("Speed", out var sp) && sp.ValueKind == JsonValueKind.Number && sp.GetDouble() > 0 ? sp.GetDouble() : 1;
                        var inS = s.TryGetProperty("In", out var i) ? i.GetDouble() : 0;
                        var outS = s.TryGetProperty("Out", out var o) ? o.GetDouble() : 0;
                        duration += freeze > 0 ? freeze : (outS - inS) / speed;
                        first ??= s.TryGetProperty("Source", out var src) ? src.GetString() : null;
                    }
                }
                list.Add(new ProjectInfo(file, string.IsNullOrWhiteSpace(name) ? "Без названия" : name,
                    File.GetLastWriteTime(file), TimeSpan.FromSeconds(Math.Max(0, duration)), count, first));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
            {
                Logger.Warn($"Project '{file}' unreadable: {ex.Message}");
            }
        }
        return list.OrderByDescending(p => p.Modified).ToList();
    }

    public static void Delete(string path)
    {
        if (File.Exists(path)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
    }

    /// <summary>Changes the name stored inside a project file.</summary>
    public static void Rename(string path, string name)
    {
        var p = new EditProject();
        p.Load(path);
        p.Name = name.Trim();
        p.Save(path);
    }

    public static string Duplicate(string path)
    {
        var p = new EditProject();
        p.Load(path);
        p.Name = $"{p.Name} — копия";
        var target = NewPath();
        p.Save(target);
        return target;
    }
}
