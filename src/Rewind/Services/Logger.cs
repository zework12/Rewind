using System.IO;

namespace Rewind.Services;

/// <summary>Thread-safe file logger: %LOCALAPPDATA%\Rewind\rewind.log, rotated at 5 MB.</summary>
public static class Logger
{
    private static readonly object Sync = new();
    private static readonly string LogPath;

    static Logger()
    {
        Directory.CreateDirectory(AppSettings.LocalDir);
        LogPath = Path.Combine(AppSettings.LocalDir, "rewind.log");
        try
        {
            var fi = new FileInfo(LogPath);
            if (fi.Exists && fi.Length > 5 * 1024 * 1024)
                File.Move(LogPath, LogPath + ".old", overwrite: true);
        }
        catch (IOException) { /* another instance may hold it; keep appending */ }
    }

    public static string FilePath => LogPath;

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}";
        lock (Sync)
        {
            try { File.AppendAllText(LogPath, line); }
            catch (IOException) { /* logging must never crash the app */ }
        }
        System.Diagnostics.Debug.Write(line);
    }
}
