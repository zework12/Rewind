using System.Diagnostics;
using System.IO;
using Rewind.Services;

namespace Rewind.Editing;

/// <summary>Automatic edits from the sound: pauses to cut, loudest moments for a highlight reel, music beats.</summary>
public static class AutoEdit
{
    private const int PeaksPerSecond = 100;

    /// <summary>Loudest lane level per 10 ms bin of a source (0..1), or null if the sound is not analysed yet.</summary>
    private static float[]? Level(MediaSource src)
    {
        var lanes = src.LanePeaks.Where(p => p is { Length: > 0 }).Select(p => p!).ToList();
        if (lanes.Count == 0) return null;
        var n = lanes.Max(p => p.Length);
        var level = new float[n];
        foreach (var p in lanes)
            for (var i = 0; i < p.Length; i++)
                if (p[i] > level[i]) level[i] = p[i];
        return level;
    }

    /// <summary>
    /// Splits a clip into the parts where something is heard: pauses longer than <paramref name="minPause"/>
    /// seconds below <paramref name="threshold"/> (0..1 peak) are removed, keeping <paramref name="pad"/> seconds at each edge.
    /// </summary>
    public static List<Segment>? WithoutPauses(Segment s, MediaSource src, double threshold, double minPause, double pad = 0.15)
    {
        if (s.IsFreeze || Math.Abs(s.Speed - 1) > 0.001) return null;
        var level = Level(src);
        if (level is null) return null;
        var from = (int)(s.In.TotalSeconds * PeaksPerSecond);
        var to = Math.Min(level.Length, (int)(s.Out.TotalSeconds * PeaksPerSecond));
        var keep = new List<(int A, int B)>();
        var runStart = -1;
        var lastLoud = from;
        var minBins = (int)(minPause * PeaksPerSecond);
        var padBins = (int)(pad * PeaksPerSecond);
        var segStart = from;
        for (var i = from; i < to; i++)
        {
            var loud = level[i] >= threshold;
            if (!loud)
            {
                if (runStart < 0) runStart = i;
                continue;
            }
            if (runStart >= 0 && i - runStart >= minBins)
            {
                var cutA = runStart + padBins;
                var cutB = i - padBins;
                if (cutB > cutA)
                {
                    if (cutA > segStart) keep.Add((segStart, cutA));
                    segStart = cutB;
                }
            }
            runStart = -1;
            lastLoud = i;
        }
        if (runStart >= 0 && to - runStart >= minBins) keep.Add((segStart, Math.Min(to, runStart + padBins)));
        else keep.Add((segStart, to));

        var min = (int)(Segment.MinLength.TotalSeconds * PeaksPerSecond) + 1;
        keep = keep.Where(k => k.B - k.A >= min).ToList();
        if (keep.Count == 0 || (keep.Count == 1 && keep[0].A <= from + 1 && keep[0].B >= to - 1)) return null;
        return keep.Select((k, i) => s with
        {
            Id = i == 0 ? s.Id : Guid.NewGuid(),
            In = TimeSpan.FromSeconds((double)k.A / PeaksPerSecond),
            Out = TimeSpan.FromSeconds((double)k.B / PeaksPerSecond),
            Gains = (double[])s.Gains.Clone(),
            FadeIn = i == 0 ? s.FadeIn : 0,
            FadeOut = i == keep.Count - 1 ? s.FadeOut : 0,
            Look = s.Look with
            {
                AnimIn = i == 0 ? s.Look.AnimIn : "",
                AnimOut = i == keep.Count - 1 ? s.Look.AnimOut : "",
                Transition = i == 0 ? s.Look.Transition : "",
                Keys = i == 0 ? s.Look.Keys : [],
            },
        }).ToList();
    }

    /// <summary>
    /// Highlight reel: the <paramref name="count"/> loudest non-overlapping moments of <paramref name="length"/> seconds
    /// across the clips, moments marked during play first; returned in recording order.
    /// </summary>
    public static List<Segment> Highlights(IEnumerable<MediaSource> sources, int count, double length)
    {
        var candidates = new List<(MediaSource Src, double Start, double Score)>();
        foreach (var src in sources)
        {
            var dur = src.Duration.TotalSeconds;
            if (dur < 1) continue;
            var len = Math.Min(length, dur);
            foreach (var m in ClipMarkers.Read(src.Path))
            {
                // A marker is pressed right after the moment: take mostly what came before it.
                var start = Math.Clamp(m.TotalSeconds - len * 0.7, 0, dur - len);
                candidates.Add((src, start, 1000));
            }
            var level = Level(src);
            if (level is null) continue;
            var win = (int)(len * PeaksPerSecond);
            var step = PeaksPerSecond / 2;
            for (var a = 0; a + win <= level.Length; a += step)
            {
                // Mean of the loudest quarter: a burst of action scores above steady background noise.
                var slice = level.AsSpan(a, win).ToArray();
                Array.Sort(slice);
                var top = slice.AsSpan(slice.Length * 3 / 4).ToArray();
                candidates.Add((src, (double)a / PeaksPerSecond, top.Average()));
            }
        }

        var picked = new List<(MediaSource Src, double Start, double Len)>();
        foreach (var c in candidates.OrderByDescending(c => c.Score))
        {
            if (picked.Count >= count) break;
            var len = Math.Min(length, c.Src.Duration.TotalSeconds);
            if (picked.Any(p => p.Src == c.Src && c.Start < p.Start + p.Len && p.Start < c.Start + len)) continue;
            picked.Add((c.Src, c.Start, len));
        }
        return picked.OrderBy(p => p.Src.Path).ThenBy(p => p.Start)
            .Select(p => Segment.Create(p.Src.Path, TimeSpan.FromSeconds(p.Start), TimeSpan.FromSeconds(p.Start + p.Len)) with { FadeIn = 0.15, FadeOut = 0.15 })
            .ToList();
    }

    /// <summary>
    /// Beat times (seconds from <paramref name="offset"/> in the file, up to <paramref name="length"/>) of a music file:
    /// onset strength from the energy rise in 10 ms frames, tempo from its autocorrelation, beats phase-aligned to the strongest onsets.
    /// </summary>
    public static async Task<List<double>> BeatsAsync(string file, int stream, double offset, double length, CancellationToken ct = default)
    {
        const int rate = 11025;
        const int hop = 110; // ~10 ms
        var psi = Ffmpeg.CreateStartInfo(FormattableString.Invariant(
            $"-hide_banner -nostdin -loglevel error -ss {offset:0.###} -t {length + 1:0.###} -i {Ffmpeg.Q(file)} -map 0:a:{stream} -ac 1 -ar {rate} -f f32le -"));
        psi.StandardOutputEncoding = null;
        using var p = Process.Start(psi) ?? throw new IOException("ffmpeg не запустился");
        p.BeginErrorReadLine();
        using var ms = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(ms, ct).ConfigureAwait(false);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        var bytes = ms.ToArray();
        var samples = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 4);
        var frames = samples.Length / hop;
        if (frames < 300) return [];

        var energy = new double[frames];
        for (var f = 0; f < frames; f++)
        {
            double e = 0;
            for (var i = f * hop; i < (f + 1) * hop; i++) e += samples[i] * samples[i];
            energy[f] = Math.Log(1e-9 + e);
        }
        var onset = new double[frames];
        for (var f = 1; f < frames; f++) onset[f] = Math.Max(0, energy[f] - energy[f - 1]);

        // Tempo between 70 and 180 BPM: the lag with the strongest autocorrelation.
        int minLag = (int)(60.0 / 180 * 100), maxLag = (int)(60.0 / 70 * 100);
        var bestLag = minLag;
        var best = double.MinValue;
        for (var lag = minLag; lag <= maxLag; lag++)
        {
            double sum = 0;
            for (var f = lag; f < frames; f++) sum += onset[f] * onset[f - lag];
            if (sum > best)
            {
                best = sum;
                bestLag = lag;
            }
        }
        // Phase: the offset whose beat grid collects the most onset energy.
        var bestPhase = 0;
        best = double.MinValue;
        for (var ph = 0; ph < bestLag; ph++)
        {
            double sum = 0;
            for (var f = ph; f < frames; f += bestLag) sum += onset[f];
            if (sum > best)
            {
                best = sum;
                bestPhase = ph;
            }
        }
        var beats = new List<double>();
        for (var f = bestPhase; f < frames && f / 100.0 <= length; f += bestLag) beats.Add(f / 100.0);
        return beats;
    }
}
