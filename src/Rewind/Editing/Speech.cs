using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using Rewind.Services;

namespace Rewind.Editing;

/// <summary>A speech recognition model that can be downloaded once and then works offline.</summary>
public sealed record SpeechModel(string Id, string Name, string Description, string File, long Bytes)
{
    public string Url => "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/" + File;
    public string Path => System.IO.Path.Combine(Speech.ModelsDir, File);
    public bool Installed => System.IO.File.Exists(Path) && new FileInfo(Path).Length > Bytes * 9 / 10;
    public string SizeText => Bytes >= 1L << 30 ? $"{Bytes / (double)(1L << 30):0.0} ГБ" : $"{Bytes / (double)(1 << 20):0} МБ";
}

/// <summary>One recognised phrase on the timeline.</summary>
public sealed record SpeechLine(TimeSpan Start, TimeSpan End, string Text);

/// <summary>
/// Local speech-to-text through the whisper filter built into ffmpeg (whisper.cpp). The model is downloaded on first
/// use into the app's local folder; recognition itself runs on this computer, on the video card when it can.
/// </summary>
public static class Speech
{
    /// <summary>
    /// Next to the program when that folder is writable (models are large and the program often lives off the system
    /// disk), otherwise in the app's local folder.
    /// </summary>
    public static readonly string ModelsDir = PickModelsDir();

    private static string PickModelsDir()
    {
        var local = System.IO.Path.Combine(AppSettings.LocalDir, "models");
        if (HasModels(local)) return local;
        try
        {
            var dir = System.IO.Path.Combine(AppContext.BaseDirectory, "models");
            Directory.CreateDirectory(dir);
            var probe = System.IO.Path.Combine(dir, ".write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return dir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return local;
        }
    }

    private static bool HasModels(string dir) =>
        Directory.Exists(dir) && Directory.EnumerateFiles(dir, "ggml-*.bin").Any();

    public static readonly SpeechModel[] Models =
    {
        new("fast", "Быстрая", "Подходит для чёткой речи, работает за секунды", "ggml-base-q5_1.bin", 59_707_625),
        new("accurate", "Точная", "Лучше разбирает быструю речь, шум и сленг", "ggml-large-v3-turbo-q5_0.bin", 574_041_195),
    };

    public static readonly (string Id, string Name)[] Languages =
    {
        ("auto", "Определить"), ("ru", "Русский"), ("en", "Английский"), ("uk", "Украинский"), ("de", "Немецкий"),
    };

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Phrases whisper tends to invent over silence or music.</summary>
    private static readonly Regex Hallucination = new(
        @"^[\s\.\-…]*$|субтитры (сделал|делал|создавал|подготовил)|редактор субтитров|продолжение следует|спасибо за просмотр|подписывайтесь|подпишись|ставьте лайк|" +
        @"thanks for watching|subscribe|amara\.org|^\[.*\]$|^\(.*\)$|^♪",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SrtTime = new(@"(\d+):(\d+):(\d+)[,.](\d+)\s*-->\s*(\d+):(\d+):(\d+)[,.](\d+)", RegexOptions.Compiled);

    public static async Task DownloadAsync(SpeechModel model, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(ModelsDir);
        var part = model.Path + ".part";
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Rewind");
        using (var response = await http.GetAsync(model.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? model.Bytes;
            await using var src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true);
            var buffer = new byte[1 << 16];
            long done = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                progress?.Report(Math.Clamp(done / (double)total, 0, 1));
            }
        }
        if (new FileInfo(part).Length < model.Bytes * 9 / 10)
        {
            File.Delete(part);
            throw new IOException("Модель скачалась не полностью. Проверьте подключение и попробуйте снова.");
        }
        File.Move(part, model.Path, overwrite: true);
    }

    /// <summary>
    /// Recognises the speech of every playing clip on the timeline. <paramref name="lanes"/> picks the sound tracks
    /// to listen to (null: all). Times come back on the timeline, already adjusted for clip speed.
    /// </summary>
    public static async Task<List<SpeechLine>> TranscribeAsync(EditProject project, IReadOnlyDictionary<string, MediaSource> sources,
        SpeechModel model, string language, int[]? lanes, IProgress<double>? progress, CancellationToken ct)
    {
        var result = new List<SpeechLine>();
        var jobs = new List<(Segment Seg, TimeSpan Start, string[] Wavs)>();
        for (var i = 0; i < project.Segments.Count; i++)
        {
            var seg = project.Segments[i];
            if (seg.Disabled || seg.IsFreeze || !sources.TryGetValue(seg.Source, out var src)) continue;
            var wavs = Enumerable.Range(0, Lanes.Count)
                .Where(l => (lanes is null || lanes.Contains(l)) && src.LaneWavs[l] is { } w && File.Exists(w) && seg.Gain(l) > 0.01)
                .Select(l => src.LaneWavs[l]!).ToArray();
            if (wavs.Length > 0) jobs.Add((seg, project.StartOf(i), wavs));
        }
        if (jobs.Count == 0) return result;

        var total = jobs.Sum(j => j.Seg.Length.TotalSeconds);
        var before = 0.0;
        var gpu = true;
        var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rewind-speech-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            for (var j = 0; j < jobs.Count; j++)
            {
                ct.ThrowIfCancellationRequested();
                var (seg, start, wavs) = jobs[j];
                var srt = System.IO.Path.Combine(tmp, $"part{j}.srt");
                var length = seg.Length.TotalSeconds;
                var share = before;
                void Report(string line)
                {
                    if (progress is null || !line.StartsWith("out_time_us=", StringComparison.Ordinal)) return;
                    if (long.TryParse(line.AsSpan(12), NumberStyles.Integer, Inv, out var us) && us > 0)
                        progress.Report(Math.Clamp((share + Math.Min(us / 1e6, length)) / total, 0, 1));
                }

                var (code, log) = await Ffmpeg.RunAsync(Args(seg, wavs, model, language, srt, gpu), ct, Report).ConfigureAwait(false);
                if (code != 0 && gpu)
                {
                    // Some video cards fail to start whisper; the processor is slower but always works.
                    Logger.Warn($"Speech: GPU run failed ({code}), retrying on CPU: {Tail(log)}");
                    gpu = false;
                    (code, log) = await Ffmpeg.RunAsync(Args(seg, wavs, model, language, srt, gpu), ct, Report).ConfigureAwait(false);
                }
                if (code != 0) throw new IOException($"Не удалось распознать речь ({code}): {Tail(log)}");
                if (File.Exists(srt))
                    foreach (var line in ParseSrt(await File.ReadAllTextAsync(srt, ct).ConfigureAwait(false)))
                    {
                        var a = start + line.Start;
                        var b = start + (line.End > seg.Length ? seg.Length : line.End);
                        if (b - a >= TimeSpan.FromMilliseconds(300)) result.Add(new SpeechLine(a, b, line.Text));
                    }
                before += length;
                progress?.Report(Math.Clamp(before / total, 0, 1));
            }
        }
        finally
        {
            try { Directory.Delete(tmp, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return Tidy(result);
    }

    private static string Args(Segment seg, string[] wavs, SpeechModel model, string language, string srt, bool gpu)
    {
        var sb = new StringBuilder("-hide_banner -nostdin -y -nostats -loglevel error -progress pipe:2 ");
        var from = seg.In.TotalSeconds.ToString("0.###", Inv);
        var len = seg.SourceLength.TotalSeconds.ToString("0.###", Inv);
        foreach (var w in wavs) sb.Append($"-ss {from} -t {len} -i {Ffmpeg.Q(w)} ");
        var graph = new StringBuilder();
        for (var i = 0; i < wavs.Length; i++) graph.Append($"[{i}:a]");
        graph.Append(wavs.Length > 1 ? $"amix=inputs={wavs.Length}:normalize=0," : "anull,");
        var tempo = AudioCache.Atempo(seg.Speed);
        if (tempo.Length > 0) graph.Append(tempo).Append(',');
        graph.Append("aresample=16000,aformat=channel_layouts=mono,");
        graph.Append($"whisper=model={P(model.Path)}:language={language}:queue={Math.Min(1800, Math.Ceiling(seg.Length.TotalSeconds) + 5).ToString(Inv)}:format=srt:use_gpu={(gpu ? 1 : 0)}:destination={P(srt)}");
        sb.Append($"-filter_complex \"{graph}\" -f null -");
        return sb.ToString();
    }

    private static string P(string path) => "'" + path.Replace('\\', '/').Replace("'", "").Replace(":", "\\:") + "'";

    private static string Tail(string log)
    {
        var t = log.Trim();
        return t.Length > 400 ? t[^400..] : t;
    }

    public static List<SpeechLine> ParseSrt(string text)
    {
        var list = new List<SpeechLine>();
        foreach (var block in Regex.Split(text.Replace("\r", ""), @"\n\s*\n"))
        {
            var lines = block.Split('\n').Where(l => l.Trim().Length > 0).ToList();
            var ti = lines.FindIndex(l => SrtTime.IsMatch(l));
            if (ti < 0) continue;
            var m = SrtTime.Match(lines[ti]);
            TimeSpan T(int k) => new(0, int.Parse(m.Groups[k].Value, Inv), int.Parse(m.Groups[k + 1].Value, Inv),
                int.Parse(m.Groups[k + 2].Value, Inv), int.Parse(m.Groups[k + 3].Value.PadRight(3, '0')[..3], Inv));
            var body = Regex.Replace(string.Join(" ", lines.Skip(ti + 1)), "<[^>]+>", "").Trim();
            if (body.Length == 0 || Hallucination.IsMatch(body)) continue;
            list.Add(new SpeechLine(T(1), T(5), body));
        }
        return list;
    }

    /// <summary>Drops repeats, keeps phrases from overlapping and splits long ones into readable lines.</summary>
    private static List<SpeechLine> Tidy(List<SpeechLine> lines)
    {
        var sorted = lines.OrderBy(l => l.Start).ToList();
        var output = new List<SpeechLine>();
        foreach (var line in sorted)
        {
            // whisper sometimes repeats the last phrase of a chunk; a real repeat comes after a pause.
            if (output.Count > 0 && line.Start - output[^1].End < TimeSpan.FromSeconds(1)
                && string.Equals(output[^1].Text, line.Text, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var piece in Split(line))
            {
                var p = piece;
                if (output.Count > 0 && output[^1].End > p.Start)
                    output[^1] = output[^1] with { End = p.Start };
                if (p.End - p.Start >= TimeSpan.FromMilliseconds(300)) output.Add(p);
            }
        }
        return output;
    }

    /// <summary>
    /// Splits a phrase into subtitle-sized pieces: first at sentence ends, then at word boundaries so no piece is longer
    /// than about one line. Time is shared by text length.
    /// </summary>
    private static IEnumerable<SpeechLine> Split(SpeechLine line)
    {
        const int max = 42;
        var parts = new List<string>();
        foreach (var sentence in Regex.Split(line.Text, @"(?<=[.!?…])\s+"))
        {
            var cur = new StringBuilder();
            foreach (var w in sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (cur.Length > 0 && cur.Length + 1 + w.Length > max)
                {
                    parts.Add(cur.ToString());
                    cur.Clear();
                }
                if (cur.Length > 0) cur.Append(' ');
                cur.Append(w);
            }
            if (cur.Length > 0) parts.Add(cur.ToString());
        }
        // A lone short word reads badly; glue it to the piece before when that still fits on two lines.
        for (var i = parts.Count - 1; i > 0; i--)
            if (parts[i].Length < 12 && parts[i - 1].Length + 1 + parts[i].Length <= max * 2)
            {
                parts[i - 1] += " " + parts[i];
                parts.RemoveAt(i);
            }
        if (parts.Count <= 1)
        {
            yield return line;
            yield break;
        }
        var totalChars = parts.Sum(p => p.Length);
        var t = line.Start;
        var span = line.End - line.Start;
        foreach (var p in parts)
        {
            var end = t + TimeSpan.FromTicks(span.Ticks * p.Length / totalChars);
            yield return new SpeechLine(t, end, p);
            t = end;
        }
    }
}
