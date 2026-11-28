using System.Diagnostics;
using System.IO;
using System.Text;

namespace Rewind.Services;

/// <summary>Locates ffmpeg/ffprobe and runs short ffmpeg jobs.</summary>
public static class Ffmpeg
{
    private static string? _ffmpeg;

    public static string FfmpegPath => _ffmpeg ??= Locate("ffmpeg.exe")
        ?? throw new FileNotFoundException("ffmpeg.exe не найден рядом с программой.");

    public static bool IsAvailable
    {
        get
        {
            try { _ = FfmpegPath; return true; }
            catch (FileNotFoundException) { return false; }
        }
    }

    private static string? Locate(string exe)
    {
        var baseDir = AppContext.BaseDirectory;
        foreach (var candidate in new[] { Path.Combine(baseDir, "tools", exe), Path.Combine(baseDir, exe) })
            if (File.Exists(candidate)) return candidate;

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var p = Path.Combine(dir.Trim('"'), exe);
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { /* malformed PATH entry */ }
        }

        var winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(winget))
        {
            foreach (var pkg in Directory.EnumerateDirectories(winget, "*FFmpeg*"))
            {
                var hit = Directory.EnumerateFiles(pkg, exe, SearchOption.AllDirectories).FirstOrDefault();
                if (hit is not null) return hit;
            }
        }
        return null;
    }

    public static ProcessStartInfo CreateStartInfo(string args) => new(FfmpegPath, args)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardError = true,
        RedirectStandardOutput = true,
        RedirectStandardInput = true,
        StandardErrorEncoding = Encoding.UTF8,
        StandardOutputEncoding = Encoding.UTF8,
    };

    /// <summary>Runs ffmpeg to completion and returns the exit code and stderr tail.</summary>
    public static async Task<(int ExitCode, string Log)> RunAsync(string args, CancellationToken ct = default,
        Action<string>? onStderrLine = null)
    {
        using var p = new Process { StartInfo = CreateStartInfo(args) };
        var log = new StringBuilder();
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (log)
            {
                log.AppendLine(e.Data);
                if (log.Length > 32_000) log.Remove(0, log.Length - 16_000);
            }
            onStderrLine?.Invoke(e.Data);
        };
        p.Start();
        ChildProcessGuard.Attach(p);
        p.BeginErrorReadLine();
        p.BeginOutputReadLine();
        try
        {
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        lock (log) return (p.ExitCode, log.ToString());
    }

    /// <summary>Quotes a path for the ffmpeg command line.</summary>
    public static string Q(string path) => "\"" + path.Replace("\"", "\\\"") + "\"";
}
