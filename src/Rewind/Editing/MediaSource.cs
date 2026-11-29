using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using NAudio.Wave;
using Rewind.Services;
using Rewind.Utilities;

namespace Rewind.Editing;

/// <summary>
/// A clip prepared for editing: its metadata, one WAV per audio lane, waveform peaks and a strip of thumbnails.
/// Everything is cached on disk next to other Rewind data, so reopening an edit is instant.
/// </summary>
public sealed class MediaSource
{
    public const int PeaksPerSecond = 100;
    public const double ThumbInterval = 2.0;
    public const int ThumbHeight = 72;

    public static readonly string CacheRoot = System.IO.Path.Combine(AppSettings.LocalDir, "editor", "cache");

    private MediaSource(string path, ClipInfo info, string dir)
    {
        Path = path;
        Info = info;
        Dir = dir;
        Duration = info.Duration ?? TimeSpan.Zero;
    }

    public string Path { get; }
    public string Title => System.IO.Path.GetFileNameWithoutExtension(Path);
    public ClipInfo Info { get; }
    public string Dir { get; }
    public TimeSpan Duration { get; private set; }

    /// <summary>Per lane: decoded 16-bit stereo 48 kHz WAV, or null when the clip has no such track.</summary>
    public string?[] LaneWavs { get; } = new string?[Lanes.Count];

    /// <summary>Per lane: peak (0..1) of every 10 ms, or null.</summary>
    public float[]?[] LanePeaks { get; } = new float[]?[Lanes.Count];

    /// <summary>Frames taken every <see cref="ThumbInterval"/> seconds; may be empty while loading or for audio-only files.</summary>
    public IReadOnlyList<BitmapSource> Thumbs { get; private set; } = Array.Empty<BitmapSource>();

    public static async Task<MediaSource> PrepareAsync(string path, IProgress<double>? progress, CancellationToken ct)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("Клип не найден.", path);
        var info = await ClipProbe.ProbeAsync(path, ct).ConfigureAwait(false);
        var dir = System.IO.Path.Combine(CacheRoot, KeyOf(file));
        Directory.CreateDirectory(dir);
        Touch(dir);
        var src = new MediaSource(file.FullName, info, dir);
        await src.ExtractAudioAsync(progress, ct).ConfigureAwait(false);
        await src.ComputePeaksAsync(ct).ConfigureAwait(false);
        await src.ExtractThumbsAsync(ct).ConfigureAwait(false);
        progress?.Report(1);
        return src;
    }

    private static string KeyOf(FileInfo f)
    {
        var raw = $"{f.FullName.ToUpperInvariant()}|{f.Length}|{f.LastWriteTimeUtc.Ticks}";
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(raw)))[..16].ToLowerInvariant();
    }

    private static void Touch(string dir)
    {
        try { Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task ExtractAudioAsync(IProgress<double>? progress, CancellationToken ct)
    {
        var count = Info.AudioStreams.Count;
        var args = new StringBuilder($"-hide_banner -nostdin -y -nostats -loglevel error -progress pipe:2 -i {Ffmpeg.Q(Path)} ");
        var pending = new List<string>();
        for (var lane = 0; lane < Lanes.Count; lane++)
        {
            var stream = Lanes.StreamFor(lane, count);
            if (stream < 0) continue;
            var wav = System.IO.Path.Combine(Dir, $"lane{lane}.wav");
            LaneWavs[lane] = wav;
            if (File.Exists(wav) && new FileInfo(wav).Length > 44) continue;
            var part = wav + ".part.wav";
            pending.Add(part);
            args.Append($"-map 0:a:{stream} -vn -c:a pcm_s16le -ar 48000 -ac 2 -f wav {Ffmpeg.Q(part)} ");
        }
        if (pending.Count == 0) return;

        var totalUs = Math.Max(1, Duration.TotalMilliseconds * 1000);
        var (code, log) = await Ffmpeg.RunAsync(args.ToString(), ct, line =>
        {
            if (progress is null || !line.StartsWith("out_time_us=", StringComparison.Ordinal)) return;
            if (long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us > 0)
                progress.Report(Math.Clamp(us / totalUs * 0.9, 0, 0.9));
        }).ConfigureAwait(false);
        if (code != 0 || pending.Any(p => !File.Exists(p)))
            throw new IOException($"Не удалось извлечь звук ({code}): {log.Trim()}");
        foreach (var p in pending) File.Move(p, p[..^".part.wav".Length], overwrite: true);
    }

    private async Task ComputePeaksAsync(CancellationToken ct)
    {
        for (var lane = 0; lane < Lanes.Count; lane++)
        {
            if (LaneWavs[lane] is not { } wav) continue;
            var cache = System.IO.Path.Combine(Dir, $"lane{lane}.peaks");
            LanePeaks[lane] = await Task.Run(() => LoadOrComputePeaks(wav, cache, ct), ct).ConfigureAwait(false);
        }
        // The decoded audio is the most exact length when the container reports none.
        if (Duration <= TimeSpan.Zero && LaneWavs.FirstOrDefault(w => w is not null) is { } any)
        {
            using var r = new WaveFileReader(any);
            Duration = r.TotalTime;
        }
    }

    private static float[] LoadOrComputePeaks(string wav, string cache, CancellationToken ct)
    {
        if (File.Exists(cache) && File.GetLastWriteTimeUtc(cache) >= File.GetLastWriteTimeUtc(wav))
        {
            var bytes = File.ReadAllBytes(cache);
            var cached = new float[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, cached, 0, cached.Length * 4);
            return cached;
        }

        using var reader = new WaveFileReader(wav);
        var frameSize = reader.WaveFormat.BlockAlign;
        var channels = reader.WaveFormat.Channels;
        var perBin = reader.WaveFormat.SampleRate / PeaksPerSecond;
        var bins = (int)Math.Ceiling(reader.Length / (double)frameSize / perBin);
        var peaks = new float[Math.Max(1, bins)];
        var buffer = new byte[perBin * frameSize * 100];
        long frame = 0;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var samples = read / 2;
            for (var i = 0; i < samples; i++)
            {
                var v = Math.Abs(BitConverter.ToInt16(buffer, i * 2) / 32768f);
                var bin = (int)Math.Min(peaks.Length - 1, (frame + i / channels) / perBin);
                if (v > peaks[bin]) peaks[bin] = v;
            }
            frame += samples / channels;
        }

        var outBytes = new byte[peaks.Length * 4];
        Buffer.BlockCopy(peaks, 0, outBytes, 0, outBytes.Length);
        File.WriteAllBytes(cache, outBytes);
        return peaks;
    }

    private async Task ExtractThumbsAsync(CancellationToken ct)
    {
        if (!Info.HasVideo) return;
        var dir = System.IO.Path.Combine(Dir, "thumbs");
        var done = System.IO.Path.Combine(dir, "done");
        if (!File.Exists(done))
        {
            Directory.CreateDirectory(dir);
            foreach (var old in Directory.EnumerateFiles(dir, "*.jpg")) File.Delete(old);
            var rate = (1 / ThumbInterval).ToString("0.####", CultureInfo.InvariantCulture);
            var (code, log) = await Ffmpeg.RunAsync(
                $"-hide_banner -nostdin -y -loglevel error -skip_frame nokey -i {Ffmpeg.Q(Path)} -an " +
                $"-vf \"fps={rate},scale=-2:{ThumbHeight}:flags=bilinear\" -q:v 5 {Ffmpeg.Q(System.IO.Path.Combine(dir, "t%05d.jpg"))}",
                ct).ConfigureAwait(false);
            if (code != 0)
            {
                Logger.Warn($"Editor thumbnails failed for '{Path}': {log.Trim()}");
                return;
            }
            await File.WriteAllTextAsync(done, "", ct).ConfigureAwait(false);
        }

        var list = new List<BitmapSource>();
        foreach (var f in Directory.EnumerateFiles(dir, "t*.jpg").Order(StringComparer.Ordinal))
        {
            try
            {
                var img = new BitmapImage();
                img.BeginInit();
                img.CacheOption = BitmapCacheOption.OnLoad;
                img.UriSource = new Uri(f, UriKind.Absolute);
                img.EndInit();
                img.Freeze();
                list.Add(img);
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException)
            {
                Logger.Warn($"Editor thumbnail '{f}' unreadable: {ex.Message}");
            }
        }
        Thumbs = list;
    }

    /// <summary>Drops cached sources that no edit has used for a week.</summary>
    public static void CleanupCache(IEnumerable<string> keep)
    {
        try
        {
            if (!Directory.Exists(CacheRoot)) return;
            var keepDirs = new HashSet<string>(keep.Where(File.Exists)
                .Select(p => System.IO.Path.Combine(CacheRoot, KeyOf(new FileInfo(p)))), StringComparer.OrdinalIgnoreCase);
            foreach (var d in new DirectoryInfo(CacheRoot).EnumerateDirectories())
            {
                if (keepDirs.Contains(d.FullName)) continue;
                if (DateTime.UtcNow - d.LastWriteTimeUtc < TimeSpan.FromDays(7)) continue;
                d.Delete(recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Editor cache cleanup: {ex.Message}");
        }
    }
}
