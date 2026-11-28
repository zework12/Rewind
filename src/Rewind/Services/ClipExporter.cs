using System.Globalization;
using System.IO;
using System.Text;
using Rewind.Utilities;

namespace Rewind.Services;

/// <summary>
/// Exports a clip (optionally trimmed) with one freshly mixed AAC track built from the chosen separate tracks.
/// Video is stream-copied; trimming seeks on the input, so the cut snaps to the preceding keyframe (≤ 1 s).
/// </summary>
public static class ClipExporter
{
    public const string MixTitle = Rewind.Audio.TrackNames.Mix;

    /// <param name="input">Source clip.</param>
    /// <param name="output">Destination .mp4 (overwritten). Must differ from <paramref name="input"/>.</param>
    /// <param name="start">Trim start; <see cref="TimeSpan.Zero"/> for the beginning.</param>
    /// <param name="end">Trim end; a value ≤ start or ≥ the clip duration means "to the end".</param>
    /// <param name="tracks">Audio streams (ffmpeg 0:a:N index) with linear volume (1.0 = 100 %) and whether they go into the mix.</param>
    /// <param name="keepSeparateTracks">Also copy the listed source tracks unchanged after the mix.</param>
    public static async Task ExportAsync(string input, string output, TimeSpan start, TimeSpan end,
        IReadOnlyList<(int StreamIndex, double Volume, bool Enabled)> tracks, bool keepSeparateTracks,
        IProgress<double>? progress, CancellationToken ct)
    {
        if (string.Equals(Path.GetFullPath(input), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Нельзя сохранить клип поверх исходного файла. Выберите другое имя.");
        if (!File.Exists(input)) throw new FileNotFoundException("Исходный клип не найден.", input);

        var info = await ClipProbe.ProbeAsync(input, ct).ConfigureAwait(false);
        var total = info.Duration ?? TimeSpan.Zero;
        var audioCount = info.AudioStreams.Count;

        if (start < TimeSpan.Zero) start = TimeSpan.Zero;
        var trimEnd = end > start && (total == TimeSpan.Zero || end < total - TimeSpan.FromMilliseconds(20));
        var trimStart = start > TimeSpan.FromMilliseconds(20);
        var length = (trimEnd ? end : total) - (trimStart ? start : TimeSpan.Zero);
        if (total > TimeSpan.Zero && length <= TimeSpan.FromMilliseconds(100))
            throw new ArgumentException("Фрагмент слишком короткий.");

        var valid = tracks.Where(t => t.StreamIndex >= 0 && t.StreamIndex < audioCount)
                          .GroupBy(t => t.StreamIndex).Select(g => g.First()).ToList();

        var args = BuildArgs(input, output, trimStart ? start : null, trimEnd ? length : null,
            valid, keepSeparateTracks, info, audioCount);
        Logger.Info($"Export: ffmpeg {args}");

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        var totalUs = Math.Max(1.0, length.TotalMilliseconds * 1000.0);
        void OnLine(string line)
        {
            // -progress writes key=value lines; out_time_us (and the misnamed out_time_ms) are microseconds.
            if (progress is null) return;
            var eq = line.IndexOf('=');
            if (eq <= 0) return;
            var key = line.AsSpan(0, eq);
            if (key is "out_time_us" or "out_time_ms" &&
                long.TryParse(line.AsSpan(eq + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0)
                progress.Report(Math.Clamp(us / totalUs, 0, 1));
            else if (key is "progress" && line.AsSpan(eq + 1) is "end")
                progress.Report(1);
        }

        int code;
        string log;
        try
        {
            (code, log) = await Ffmpeg.RunAsync(args, ct, OnLine).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryDelete(output);
            throw;
        }

        if (code != 0 || !File.Exists(output))
        {
            TryDelete(output);
            var tail = string.Join(Environment.NewLine, log.Split('\n')
                .Select(l => l.TrimEnd('\r'))
                .Where(l => l.Length > 0 && !l.Contains('=', StringComparison.Ordinal))
                .TakeLast(6));
            Logger.Error($"Export failed (exit {code}): {tail}");
            throw new IOException($"ffmpeg завершился с ошибкой ({code}). {LastMeaningfulLine(tail)}".Trim());
        }
        progress?.Report(1);
        Logger.Info($"Export done: {output}");
    }

    private static string BuildArgs(string input, string output, TimeSpan? start, TimeSpan? length,
        List<(int StreamIndex, double Volume, bool Enabled)> tracks, bool keepSeparate, ClipInfo info, int audioCount)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder("-hide_banner -nostdin -y -nostats -loglevel error -progress pipe:2 ");
        if (start is { } s) sb.Append("-ss ").Append(s.TotalSeconds.ToString("0.000", inv)).Append(' ');
        if (length is { } l) sb.Append("-t ").Append(l.TotalSeconds.ToString("0.000", inv)).Append(' ');
        sb.Append("-i ").Append(Ffmpeg.Q(input)).Append(' ');

        var outAudio = 0;
        var maps = new StringBuilder();
        var codecs = new StringBuilder();
        if (info.HasVideo)
        {
            maps.Append("-map 0:v:0 ");
            codecs.Append("-c:v copy ");
        }

        if (audioCount > 0)
        {
            var mixed = tracks.Where(t => t.Enabled && t.Volume > 0.0001).ToList();
            var filter = new StringBuilder();
            if (mixed.Count == 0)
            {
                // Everything muted: keep the track layout but make the mix silent.
                var src = tracks.Count > 0 ? tracks[0].StreamIndex : 0;
                filter.Append($"[0:a:{src}]volume=0,aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo[mix]");
            }
            else
            {
                for (var i = 0; i < mixed.Count; i++)
                {
                    var v = Math.Clamp(mixed[i].Volume, 0, 4).ToString("0.###", inv);
                    filter.Append($"[0:a:{mixed[i].StreamIndex}]aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo,volume={v}[t{i}];");
                }
                for (var i = 0; i < mixed.Count; i++) filter.Append($"[t{i}]");
                filter.Append(mixed.Count > 1
                    ? $"amix=inputs={mixed.Count}:normalize=0:duration=longest:dropout_transition=0,"
                    : "anull,");
                filter.Append("alimiter=limit=0.97:attack=5:release=50:level=0,aresample=48000[mix]");
            }
            sb.Append("-filter_complex \"").Append(filter).Append("\" ");
            maps.Append("-map [mix] ");
            codecs.Append($"-c:a:0 aac -b:a:0 192k -ar:a:0 48000 -metadata:s:a:0 title={Ffmpeg.Q(MixTitle)} -disposition:a:0 default ");
            outAudio = 1;

            if (keepSeparate)
            {
                foreach (var t in tracks)
                {
                    if (audioCount > 1 && t.StreamIndex == 0) continue; // the original mix is replaced by ours
                    maps.Append($"-map 0:a:{t.StreamIndex} ");
                    var title = ClipProbe.TrackName(info.AudioStreams[t.StreamIndex], audioCount);
                    if (audioCount <= 1) title = "Исходный звук";
                    codecs.Append($"-c:a:{outAudio} copy -metadata:s:a:{outAudio} title={Ffmpeg.Q(title)} -disposition:a:{outAudio} 0 ");
                    outAudio++;
                }
            }
        }

        sb.Append(maps).Append(codecs);
        sb.Append("-map_metadata 0 -map_chapters -1 -movflags +faststart ");
        sb.Append(Ffmpeg.Q(output));
        return sb.ToString();
    }

    private static string LastMeaningfulLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Could not remove partial export '{path}': {ex.Message}");
        }
    }
}
