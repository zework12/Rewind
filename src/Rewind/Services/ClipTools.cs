using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Rewind.Editing;

namespace Rewind.Services;

/// <summary>Screenshots and ready-to-send versions of clips (compressed for messengers, vertical for short-video sites).</summary>
public static class ClipTools
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string ScreenshotsDir(AppSettings s) => Path.Combine(s.ClipsFolder, "Снимки экрана");
    public static string ShareDir(AppSettings s) => Path.Combine(s.ClipsFolder, "Для отправки");
    public static string VerticalDir(AppSettings s) => Path.Combine(s.ClipsFolder, "Вертикальные");

    /// <summary>One frame of the recorded monitor as PNG, through the same desktop capture as the recording.</summary>
    public static async Task<string> ScreenshotAsync(AppSettings s, CancellationToken ct = default)
    {
        var dir = ScreenshotsDir(s);
        Directory.CreateDirectory(dir);
        var path = Unique(dir, $"Снимок {DateTime.Now:yyyy-MM-dd HH-mm-ss}", ".png");
        var args = $"-hide_banner -loglevel error -y -filter_complex \"ddagrab=output_idx={s.MonitorIndex}:framerate=10:draw_mouse=0,hwdownload,format=bgra\" " +
                   $"-frames:v 1 -update 1 {Ffmpeg.Q(path)}";
        var (code, log) = await Ffmpeg.RunAsync(args, ct).ConfigureAwait(false);
        if (code != 0 || !File.Exists(path))
        {
            Logger.Warn($"Screenshot failed ({code}): {log}");
            throw new IOException("Не удалось сделать снимок экрана");
        }
        return path;
    }

    /// <summary>
    /// Re-encodes a clip to fit <paramref name="targetMb"/> (only the mixed audio track, which messengers play).
    /// Lower bitrates also lower the resolution and frame rate so the picture stays clean.
    /// </summary>
    public static async Task<string> CompressAsync(AppSettings s, string clip, int targetMb, CancellationToken ct = default)
    {
        var duration = await DurationAsync(clip, ct).ConfigureAwait(false);
        if (duration <= 0) throw new IOException("Не удалось прочитать длительность клипа");
        var dir = ShareDir(s);
        Directory.CreateDirectory(dir);
        var output = Unique(dir, $"{Path.GetFileNameWithoutExtension(clip)} ({targetMb} МБ)", ".mp4");

        const int audioKbps = 96;
        var factor = 0.92;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var videoKbps = (int)(targetMb * 8192.0 * factor / duration) - audioKbps;
            if (videoKbps < 150) throw new IOException($"Клип слишком длинный для {targetMb} МБ: обрежьте его в редакторе");
            var height = videoKbps switch { < 700 => 480, < 1800 => 720, _ => 1080 };
            var fps = videoKbps < 1200 ? 30 : 60;
            var args = string.Create(Inv,
                $"-hide_banner -loglevel error -y -i {Ffmpeg.Q(clip)} -map 0:v:0 -map 0:a:0 " +
                $"-vf \"scale=-2:'min({height},ih)':flags=lanczos,fps={fps},format=yuv420p\" " +
                $"-c:v libx264 -preset veryfast -b:v {videoKbps}k -maxrate {videoKbps * 3 / 2}k -bufsize {videoKbps * 2}k " +
                $"-c:a aac -b:a {audioKbps}k -ac 2 -movflags +faststart {Ffmpeg.Q(output)}");
            var (code, log) = await Ffmpeg.RunAsync(args, ct).ConfigureAwait(false);
            if (code != 0 || !File.Exists(output))
            {
                Logger.Warn($"Compress failed ({code}): {log}");
                throw new IOException("Не удалось сжать клип");
            }
            if (new FileInfo(output).Length <= targetMb * 1024L * 1024) return output;
            factor *= 0.82;
        }
        return output;
    }

    /// <summary>
    /// 9:16 video for TikTok, Shorts and Reels: the whole frame in the middle over a blurred copy of itself,
    /// with subtitles from local speech recognition when a model is installed.
    /// </summary>
    public static async Task<string> VerticalAsync(AppSettings s, string clip, IProgress<string>? status = null, CancellationToken ct = default)
    {
        var dir = VerticalDir(s);
        Directory.CreateDirectory(dir);
        var output = Unique(dir, Path.GetFileNameWithoutExtension(clip) + " (вертикальный)", ".mp4");

        string? srt = null;
        var model = Speech.Models.FirstOrDefault(m => m.Installed);
        if (s.VerticalSubtitles && model is not null)
        {
            status?.Report("Распознавание речи…");
            srt = Path.Combine(AppSettings.LocalDir, $"vertical_{Guid.NewGuid():N}.srt");
            var whisper = $"-hide_banner -nostdin -loglevel error -y -i {Ffmpeg.Q(clip)} -map 0:a:0 " +
                          $"-af \"aresample=16000,aformat=channel_layouts=mono,whisper=model={FilterPath(model.Path)}:language=auto:queue=20:format=srt:use_gpu=1:destination={FilterPath(srt)}\" -f null -";
            var (code, _) = await Ffmpeg.RunAsync(whisper, ct).ConfigureAwait(false);
            if (code != 0) (code, _) = await Ffmpeg.RunAsync(whisper.Replace("use_gpu=1", "use_gpu=0"), ct).ConfigureAwait(false);
            if (code != 0 || !File.Exists(srt) || new FileInfo(srt).Length == 0) srt = null;
            else CleanSrt(srt);
        }

        status?.Report("Сборка вертикального ролика…");
        var graph = "[0:v]split[a][b];" +
                    "[a]scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920,boxblur=24:2,eq=brightness=-0.08[bg];" +
                    "[b]scale=1080:-2:flags=lanczos[fg];" +
                    "[bg][fg]overlay=(W-w)/2:(H-h)/2,format=yuv420p";
        if (srt is not null)
            graph += $",subtitles={FilterPath(srt)}:force_style='FontName=Segoe UI Semibold,FontSize=13,PrimaryColour=&H00FFFFFF,OutlineColour=&H00000000,BorderStyle=1,Outline=1.6,Shadow=0,Alignment=2,MarginV=70'";
        graph += "[v]";
        try
        {
            var args = $"-hide_banner -loglevel error -y -i {Ffmpeg.Q(clip)} -filter_complex \"{graph}\" -map [v] -map 0:a:0 " +
                       $"-r 60 -c:v libx264 -preset veryfast -crf 21 -c:a aac -b:a 160k -movflags +faststart {Ffmpeg.Q(output)}";
            var (code, log) = await Ffmpeg.RunAsync(args, ct).ConfigureAwait(false);
            if (code != 0 || !File.Exists(output))
            {
                Logger.Warn($"Vertical failed ({code}): {log}");
                throw new IOException("Не удалось собрать вертикальный ролик");
            }
            return output;
        }
        finally
        {
            if (srt is not null) try { File.Delete(srt); } catch (IOException) { }
        }
    }

    /// <summary>Length of a media file in seconds (ffmpeg prints it while probing).</summary>
    public static async Task<double> DurationAsync(string file, CancellationToken ct = default)
    {
        var (_, log) = await Ffmpeg.RunAsync($"-hide_banner -i {Ffmpeg.Q(file)}", ct).ConfigureAwait(false);
        var m = Regex.Match(log, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
        return m.Success
            ? int.Parse(m.Groups[1].Value, Inv) * 3600 + int.Parse(m.Groups[2].Value, Inv) * 60 + double.Parse(m.Groups[3].Value, Inv)
            : 0;
    }

    /// <summary>Drops lines speech recognition invents in silence ("[музыка]", "Продолжение следует…").</summary>
    private static void CleanSrt(string srt)
    {
        var lines = Speech.ParseSrt(File.ReadAllText(srt))
            .Where(l => !string.IsNullOrWhiteSpace(l.Text) && !Regex.IsMatch(l.Text, @"^\s*[\[\(].*[\]\)]\s*$"))
            .ToList();
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < lines.Count; i++)
            sb.Append(i + 1).Append('\n').Append(Srt(lines[i].Start)).Append(" --> ").Append(Srt(lines[i].End)).Append('\n')
              .Append(lines[i].Text.Trim()).Append("\n\n");
        File.WriteAllText(srt, sb.ToString());
    }

    private static string Srt(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";

    /// <summary>A path inside an ffmpeg filter graph: forward slashes, escaped drive colon, single quotes.</summary>
    public static string FilterPath(string path) => "'" + path.Replace('\\', '/').Replace("'", "").Replace(":", "\\:") + "'";

    private static string Unique(string dir, string name, string ext)
    {
        var path = Path.Combine(dir, name + ext);
        for (var i = 2; File.Exists(path); i++) path = Path.Combine(dir, $"{name} ({i}){ext}");
        return path;
    }
}
