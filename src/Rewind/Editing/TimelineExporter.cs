using System.Globalization;
using System.IO;
using System.Text;
using Rewind.Services;

namespace Rewind.Editing;

/// <summary>
/// Renders the edit to one MP4: segments are cut frame-accurately, scaled to a common frame, joined, and the
/// three lanes are mixed into the main sound track. Optionally the lanes are also written as separate tracks.
/// </summary>
public static class TimelineExporter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static async Task ExportAsync(EditProject project, IReadOnlyDictionary<string, MediaSource> sources,
        string output, bool keepSeparate, AppSettings settings, IProgress<double>? progress, CancellationToken ct)
    {
        var segs = project.Segments.Where(s => sources.ContainsKey(s.Source)).ToList();
        if (segs.Count == 0) throw new InvalidOperationException("На ленте нет фрагментов.");
        if (sources.Values.Any(s => string.Equals(s.Path, Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Нельзя сохранить поверх клипа, который используется в монтаже.");

        var first = segs.Select(s => sources[s.Source]).FirstOrDefault(s => s.Info.HasVideo)?.Info;
        var w = Even(first?.VideoWidth ?? 1920);
        var h = Even(first?.VideoHeight ?? 1080);
        // Rewind clips have a variable frame rate (a still screen averages a few fps), so use the recording rate.
        var fps = Math.Clamp(settings.Fps, 24, 120);

        var encoder = settings.Encoder != VideoEncoder.Auto ? settings.Encoder : settings.ProbedEncoder ?? VideoEncoder.Cpu;
        var dir = Path.Combine(AppSettings.LocalDir, "editor");
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, $"export-{Guid.NewGuid():N}.filter");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);

        try
        {
            var (inputs, graph, maps) = Build(project, segs, sources, w, h, fps, keepSeparate);
            await File.WriteAllTextAsync(script, graph, new UTF8Encoding(false), ct).ConfigureAwait(false);
            var total = segs.Aggregate(TimeSpan.Zero, (t, s) => t + s.Length);

            while (true)
            {
                var args = $"-hide_banner -nostdin -y -nostats -loglevel error -progress pipe:2 {inputs}" +
                           $"-/filter_complex {Ffmpeg.Q(script)} {maps}{VideoCodec(encoder, fps)} " +
                           $"-c:a aac -b:a 192k -ar 48000 -movflags +faststart {Ffmpeg.Q(output)}";
                Logger.Info($"Editor export ({encoder}, {segs.Count} segments, {w}x{h}@{fps}): ffmpeg {args}");
                var (code, log) = await Run(args, total, progress, ct).ConfigureAwait(false);
                if (code == 0 && File.Exists(output) && new FileInfo(output).Length > 0) break;

                TryDelete(output);
                if (encoder != VideoEncoder.Cpu)
                {
                    Logger.Warn($"Editor export with {encoder} failed ({code}), retrying on the processor: {Tail(log)}");
                    encoder = VideoEncoder.Cpu;
                    progress?.Report(0);
                    continue;
                }
                Logger.Error($"Editor export failed ({code}): {Tail(log)}");
                throw new IOException($"ffmpeg завершился с ошибкой ({code}). {Tail(log)}".Trim());
            }
            progress?.Report(1);
            Logger.Info($"Editor export done: {output}");
        }
        catch (OperationCanceledException)
        {
            TryDelete(output);
            throw;
        }
        finally
        {
            TryDelete(script);
        }
    }

    private static int Even(int v) => Math.Max(2, v - v % 2);

    private static (string Inputs, string Graph, string Maps) Build(EditProject project, List<Segment> segs,
        IReadOnlyDictionary<string, MediaSource> sources, int w, int h, double fps, bool keepSeparate)
    {
        var inputs = new StringBuilder();
        var g = new StringBuilder();
        var concat = new StringBuilder();
        var fpsText = fps.ToString("0.###", Inv);
        var lanePresent = new bool[Lanes.Count];

        for (var k = 0; k < segs.Count; k++)
        {
            var s = segs[k];
            var src = sources[s.Source];
            var len = S(s.Length);
            inputs.Append($"-ss {S(s.In)} -t {len} -i {Ffmpeg.Q(src.Path)} ");

            if (src.Info.HasVideo)
                g.Append($"[{k}:v:0]setpts=PTS-STARTPTS,fps={fpsText}," +
                         $"scale={w}:{h}:force_original_aspect_ratio=decrease:flags=bicubic," +
                         $"pad={w}:{h}:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1,format=yuv420p," +
                         $"tpad=stop_mode=clone:stop_duration=2,trim=duration={len},setpts=PTS-STARTPTS[v{k}];\n");
            else
                g.Append($"color=c=black:s={w}x{h}:r={fpsText}:d={len},format=yuv420p,setsar=1[v{k}];\n");
            concat.Append($"[v{k}]");

            var fadeOut = S(s.Length - TimeSpan.FromMilliseconds(4));
            for (var lane = 0; lane < Lanes.Count; lane++)
            {
                var stream = Lanes.StreamFor(lane, src.Info.AudioStreams.Count);
                if (stream >= 0)
                {
                    lanePresent[lane] = true;
                    var gain = project.EffectiveGain(s, lane).ToString("0.###", Inv);
                    g.Append($"[{k}:a:{stream}]aresample=48000,aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo," +
                             $"asetpts=PTS-STARTPTS,apad,atrim=duration={len},volume={gain}," +
                             $"afade=t=in:d=0.004,afade=t=out:st={fadeOut}:d=0.004[a{lane}_{k}];\n");
                }
                else
                {
                    g.Append($"anullsrc=r=48000:cl=stereo,atrim=duration={len},aformat=sample_fmts=fltp[a{lane}_{k}];\n");
                }
                concat.Append($"[a{lane}_{k}]");
            }
        }

        g.Append(concat).Append($"concat=n={segs.Count}:v=1:a={Lanes.Count}[v]");
        for (var lane = 0; lane < Lanes.Count; lane++) g.Append($"[l{lane}]");
        g.Append(";\n");

        var separate = keepSeparate ? Enumerable.Range(0, Lanes.Count).Where(l => lanePresent[l]).ToList() : new List<int>();
        for (var lane = 0; lane < Lanes.Count; lane++)
            g.Append(separate.Contains(lane) ? $"[l{lane}]asplit=2[m{lane}][o{lane}];\n" : $"[l{lane}]anull[m{lane}];\n");
        for (var lane = 0; lane < Lanes.Count; lane++) g.Append($"[m{lane}]");
        g.Append($"amix=inputs={Lanes.Count}:normalize=0:dropout_transition=0,alimiter=limit=0.97:attack=5:release=50:level=0[mix]");

        var maps = new StringBuilder("-map [v] -map [mix] ");
        maps.Append($"-metadata:s:a:0 title={Ffmpeg.Q(Rewind.Audio.TrackNames.Mix)} -disposition:a:0 default ");
        var outIndex = 1;
        foreach (var lane in separate)
        {
            maps.Append($"-map [o{lane}] -metadata:s:a:{outIndex} title={Ffmpeg.Q(Lanes.Names[lane])} -disposition:a:{outIndex} 0 ");
            outIndex++;
        }
        maps.Append("-map_metadata -1 -map_chapters -1 ");
        return (inputs.ToString(), g.ToString(), maps.ToString());
    }

    private static string S(TimeSpan t) => Math.Max(0, t.TotalSeconds).ToString("0.000###", Inv);

    private static string VideoCodec(VideoEncoder encoder, double fps)
    {
        var gop = Math.Max(1, (int)Math.Round(fps * 2));
        return encoder switch
        {
            VideoEncoder.Nvidia => $"-c:v h264_nvenc -preset p5 -tune hq -rc vbr -cq 21 -b:v 0 -pix_fmt yuv420p -g {gop}",
            VideoEncoder.IntelQsv => $"-c:v h264_qsv -preset medium -global_quality 22 -pix_fmt nv12 -g {gop}",
            _ => $"-c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -g {gop}",
        };
    }

    private static Task<(int, string)> Run(string args, TimeSpan total, IProgress<double>? progress, CancellationToken ct)
    {
        var totalUs = Math.Max(1.0, total.TotalMilliseconds * 1000.0);
        return Ffmpeg.RunAsync(args, ct, line =>
        {
            if (progress is null) return;
            var eq = line.IndexOf('=');
            if (eq <= 0) return;
            var key = line.AsSpan(0, eq);
            if (key is "out_time_us" &&
                long.TryParse(line.AsSpan(eq + 1), NumberStyles.Integer, Inv, out var us) && us >= 0)
                progress.Report(Math.Clamp(us / totalUs, 0, 0.995));
        });
    }

    private static string Tail(string log) => string.Join(" ", log.Split('\n')
        .Select(l => l.Trim())
        .Where(l => l.Length > 0 && !l.Contains('=', StringComparison.Ordinal))
        .TakeLast(3));

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Could not remove '{path}': {ex.Message}");
        }
    }
}
