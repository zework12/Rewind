namespace Rewind.Audio;

public enum TrackKind { Mic, Voice, Desktop }

/// <summary>
/// One recorded audio track: a lock-protected ring of interleaved 48 kHz stereo float samples.
/// Capture sources write into it; the pacer drains it at real-time rate and fills gaps with silence.
/// </summary>
public sealed class AudioTrack
{
    public const int SampleRate = 48000;
    public const int Channels = 2;

    private const int Capacity = SampleRate * Channels * 2;            // 2 s
    private const int MaxLatencySamples = SampleRate * Channels * 3 / 10; // 300 ms
    private const int TargetLatencySamples = SampleRate * Channels / 20;  // 50 ms

    private readonly float[] _ring = new float[Capacity];
    private readonly object _sync = new();
    private int _read;
    private int _count;

    // Capture time (QPC, 100 ns) of the sample at _read; 0 = untimed (blocks are simply appended).
    private long _readTime;


    /// <summary>
    /// How far behind real time the pacer reads. Capture threads get starved under load (a game) and then hand
    /// over a backlog; this much buffered sound rides out such a stall without a gap.
    /// </summary>
    public const long JitterMicros = 80_000;

    /// <summary>Snapping to the capture timestamps only beyond this, so normal packet jitter is left alone.</summary>
    private const long Tolerance100ns = 150_000; // 15 ms

    public static long Now100ns() => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));

    private static long FramesTo100ns(long frames) => frames * 10_000_000 / SampleRate;
    private static long Ticks100nsToFrames(long t) => t * SampleRate / 10_000_000;
    private float _peak;

    public AudioTrack(TrackKind kind) => Kind = kind;

    public TrackKind Kind { get; }

    /// <summary>Human-readable description of what is being captured right now (for the UI).</summary>
    public string Status { get; set; } = "";

    public bool IsEnabled { get; set; } = true;

    /// <summary>Peak level since the last call, 0..1. Consumed by the UI meters.</summary>
    public float TakePeak()
    {
        lock (_sync)
        {
            var p = _peak;
            _peak = 0;
            return p;
        }
    }

    /// <summary>Environment.TickCount64 of the last non-zero sample; 0 = only digital silence so far.</summary>
    public long LastSignalTick { get; private set; }

    /// <summary>Total samples received from the capture source (diagnostics).</summary>
    public long SamplesWritten { get; private set; }

    public delegate void SamplesHandler(ReadOnlySpan<float> samples);

    /// <summary>Raised on the capture thread with every block written (voice commands listen here). Keep handlers cheap.</summary>
    public event SamplesHandler? Tap;

    public void Write(ReadOnlySpan<float> samples) => Write(samples, 0);

    /// <summary>
    /// <paramref name="captureTime"/> (QPC, 100 ns; 0 = unknown) places the block on the timeline: a block that
    /// arrives late (the pacer already played silence for that moment) loses the part that is in the past, and a
    /// block after a pause (nothing was playing) is preceded by silence. Either way the sound stays on time instead
    /// of drifting behind the picture.
    /// </summary>
    public void Write(ReadOnlySpan<float> samples, long captureTime)
    {
        if (!IsEnabled) return;
        Tap?.Invoke(samples);
        lock (_sync)
        {
            SamplesWritten += samples.Length;
            var any = false;
            var loud = false;
            foreach (var s in samples)
            {
                var a = Math.Abs(s);
                if (a > _peak) _peak = a;
                if (a > 0) any = true;
                if (a > LoudThreshold) loud = true;
            }
            if (any) LastSignalTick = Environment.TickCount64;
            if (loud) LastLoudTick = Environment.TickCount64;

            if (captureTime > 0 && _readTime > 0)
            {
                var expected = _readTime + FramesTo100ns(_count / Channels);
                var delta = captureTime - expected;
                if (delta < -Tolerance100ns)
                {
                    var late = (int)Math.Min(Ticks100nsToFrames(-delta) * Channels, samples.Length);
                    samples = samples[late..];
                }
                else if (delta > Tolerance100ns)
                {
                    var gap = (int)Math.Min(Ticks100nsToFrames(delta) * Channels, Capacity / 2);
                    AppendLocked(new float[gap]);
                }
            }
            AppendLocked(samples);
        }
    }

    private void AppendLocked(ReadOnlySpan<float> samples)
    {
        {
            if (samples.Length == 0) return;
            if (samples.Length >= Capacity)
            {
                samples = samples[^Capacity..];
                _read = 0;
                _count = 0;
            }
            var overflow = _count + samples.Length - Capacity;
            if (overflow > 0)
            {
                _read = (_read + overflow) % Capacity;
                _count -= overflow;
                if (_readTime > 0) _readTime += FramesTo100ns(overflow / Channels);
            }

            var write = (_read + _count) % Capacity;
            var first = Math.Min(samples.Length, Capacity - write);
            samples[..first].CopyTo(_ring.AsSpan(write));
            samples[first..].CopyTo(_ring);
            _count += samples.Length;
        }
    }

    /// <summary>Fills <paramref name="dest"/> with buffered audio, zero-padding when the source is behind.</summary>
    public void Read(Span<float> dest)
    {
        lock (_sync)
        {
            // A device clock running faster than real time slowly piles up latency; cut it back. Timed blocks are
            // already kept on time when written, so only a gross backlog is cut there.
            if (_count > (_readTime > 0 ? Capacity / 2 : MaxLatencySamples))
            {
                var drop = _count - TargetLatencySamples;
                drop -= drop % Channels;
                _read = (_read + drop) % Capacity;
                _count -= drop;
                if (_readTime > 0) _readTime += FramesTo100ns(drop / Channels);
            }
            if (_readTime > 0) _readTime += FramesTo100ns(dest.Length / Channels);

            var n = Math.Min(dest.Length, _count);
            var first = Math.Min(n, Capacity - _read);
            _ring.AsSpan(_read, first).CopyTo(dest);
            _ring.AsSpan(0, n - first).CopyTo(dest[first..]);
            _read = (_read + n) % Capacity;
            _count -= n;
            dest[n..].Clear();
        }
    }

    /// <summary>About −54 dBFS: speech clears it easily, a quiet room or a noise-suppressed mic does not.</summary>
    private const float LoudThreshold = 0.002f;

    /// <summary>Environment.TickCount64 of the last sample above speech level; 0 = none yet.</summary>
    public long LastLoudTick { get; private set; }

    /// <summary>Forget signal history (a new device is attached).</summary>
    public void ResetSignal()
    {
        LastSignalTick = 0;
        LastLoudTick = 0;
    }

    public void Clear()
    {
        lock (_sync)
        {
            _read = 0;
            _count = 0;
            _peak = 0;
        }
    }

    /// <summary>Empties the track and starts its timeline: the next read returns sound captured at <paramref name="start"/>.</summary>
    public void Clear(long start)
    {
        lock (_sync)
        {
            _read = 0;
            _count = 0;
            _readTime = start;
        }
    }
}
