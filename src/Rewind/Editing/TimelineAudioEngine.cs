using NAudio.CoreAudioApi;
using NAudio.Wave;
using Rewind.Services;

namespace Rewind.Editing;

/// <summary>
/// Plays the edit: reads every segment's lane WAVs back to back with lane and segment gains, through one WASAPI
/// output. It is the editor's master clock; the picture follows it.
/// </summary>
public sealed class TimelineAudioEngine : IDisposable
{
    public const int SampleRate = 48000;
    private const int Channels = 2;
    private const int LatencyMs = 60;
    private const int EdgeFadeFrames = 96; // 2 ms ramps at every cut, so cuts never click

    private readonly TimelineMixer _mixer = new();
    private readonly WasapiOut _out;
    private readonly object _clock = new();
    private TimeSpan _seekBase;
    private bool _disposed;

    public TimelineAudioEngine()
    {
        _out = new WasapiOut(AudioClientShareMode.Shared, true, LatencyMs);
        _out.Init(_mixer);
    }

    public TimeSpan Duration => TimeSpan.FromSeconds(_mixer.TotalFrames / (double)SampleRate);
    public bool IsPlaying => _out.PlaybackState == PlaybackState.Playing;
    public bool ReachedEnd => _mixer.Ended;

    public TimeSpan Position
    {
        get
        {
            lock (_clock)
            {
                if (_disposed) return _seekBase;
                double played = 0;
                if (_out.PlaybackState != PlaybackState.Stopped && _out.OutputWaveFormat is { AverageBytesPerSecond: > 0 } f)
                    played = _out.GetPosition() / (double)f.AverageBytesPerSecond;
                var t = _seekBase + TimeSpan.FromSeconds(played);
                var d = Duration;
                return t > d ? d : t;
            }
        }
    }

    /// <summary>Loads a new arrangement. Keeps the clock where it was; call <see cref="Seek"/> to resync.</summary>
    public void SetTimeline(EditProject project, IReadOnlyDictionary<string, MediaSource> sources)
    {
        var items = new List<TimelineMixer.Item>();
        long start = 0;
        foreach (var s in project.Segments)
        {
            var len = (long)Math.Round(s.Length.TotalSeconds * SampleRate);
            if (len <= 0) continue;
            sources.TryGetValue(s.Source, out var src);
            var gains = new float[Lanes.Count];
            for (var l = 0; l < Lanes.Count; l++) gains[l] = (float)project.EffectiveGain(s, l);
            items.Add(new TimelineMixer.Item(start, (long)Math.Round(s.In.TotalSeconds * SampleRate), len,
                src?.LaneWavs ?? new string?[Lanes.Count], gains));
            start += len;
        }
        _mixer.SetItems(items);
    }

    /// <summary>Updates gains only (lane slider, mute) without touching playback.</summary>
    public void SetGains(EditProject project) =>
        _mixer.UpdateGains(project.Segments.Select(s =>
            Enumerable.Range(0, Lanes.Count).Select(l => (float)project.EffectiveGain(s, l)).ToArray()).ToList());

    public float TakePeak(int lane) => _mixer.TakePeak(lane);

    public void Play()
    {
        if (_disposed) return;
        if (_mixer.Ended) Seek(TimeSpan.Zero);
        _out.Play();
    }

    public void Pause()
    {
        if (_disposed || _out.PlaybackState != PlaybackState.Playing) return;
        var at = Position;
        lock (_clock)
        {
            _out.Stop();
            _mixer.SeekFrame(ToFrame(at));
            _seekBase = at;
        }
    }

    public void Seek(TimeSpan t)
    {
        if (_disposed) return;
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t > Duration) t = Duration;
        lock (_clock)
        {
            var playing = _out.PlaybackState == PlaybackState.Playing;
            if (_out.PlaybackState != PlaybackState.Stopped) _out.Stop();
            _mixer.SeekFrame(ToFrame(t));
            _seekBase = t;
            if (playing) _out.Play();
        }
    }

    private static long ToFrame(TimeSpan t) => (long)Math.Round(t.TotalSeconds * SampleRate);

    public void Dispose()
    {
        lock (_clock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _out.Stop(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Logger.Warn($"Editor audio stop failed: {ex.Message}");
        }
        _out.Dispose();
        _mixer.Dispose();
    }

    private sealed class TimelineMixer : ISampleProvider, IDisposable
    {
        public sealed record Item(long Start, long In, long Length, string?[] Wavs, float[] Gains)
        {
            public float[] Gains { get; set; } = Gains;
        }

        private readonly object _sync = new();
        private readonly Dictionary<string, WaveFileReader> _readers = new(StringComparer.OrdinalIgnoreCase);
        private readonly float[] _peak = new float[Lanes.Count];
        private List<Item> _items = new();
        private long _frame;
        private byte[] _raw = Array.Empty<byte>();
        private volatile bool _ended;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);
        public long TotalFrames { get; private set; }
        public bool Ended => _ended;

        public void SetItems(List<Item> items)
        {
            lock (_sync)
            {
                _items = items;
                TotalFrames = items.Count == 0 ? 0 : items[^1].Start + items[^1].Length;
                // Close readers no longer referenced.
                var used = new HashSet<string>(items.SelectMany(i => i.Wavs).OfType<string>(), StringComparer.OrdinalIgnoreCase);
                foreach (var key in _readers.Keys.Where(k => !used.Contains(k)).ToList())
                {
                    _readers[key].Dispose();
                    _readers.Remove(key);
                }
                _ended = _frame >= TotalFrames && TotalFrames > 0;
            }
        }

        public void UpdateGains(List<float[]> gains)
        {
            lock (_sync)
            {
                for (var i = 0; i < _items.Count && i < gains.Count; i++) _items[i].Gains = gains[i];
            }
        }

        public void SeekFrame(long frame)
        {
            lock (_sync)
            {
                _frame = Math.Clamp(frame, 0, TotalFrames);
                _ended = false;
                Array.Clear(_peak);
            }
        }

        public float TakePeak(int lane)
        {
            lock (_sync)
            {
                var p = _peak[lane];
                _peak[lane] = 0;
                return p;
            }
        }

        private WaveFileReader? Reader(string? wav)
        {
            if (wav is null) return null;
            if (_readers.TryGetValue(wav, out var r)) return r;
            try
            {
                r = new WaveFileReader(wav);
                _readers[wav] = r;
                return r;
            }
            catch (Exception ex) when (ex is System.IO.IOException or FormatException or UnauthorizedAccessException)
            {
                Logger.Warn($"Editor audio: cannot open '{wav}': {ex.Message}");
                return null;
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            lock (_sync)
            {
                Array.Clear(buffer, offset, count);
                var frames = count / Channels;
                var done = 0;
                while (done < frames)
                {
                    var item = Find(_frame);
                    if (item is null)
                    {
                        if (_frame >= TotalFrames) _ended = true;
                        break; // rest stays silent; the clock keeps running
                    }
                    var local = _frame - item.Start;
                    var chunk = (int)Math.Min(frames - done, item.Length - local);
                    for (var lane = 0; lane < Lanes.Count; lane++)
                        MixLane(item, lane, local, chunk, buffer, offset + done * Channels);
                    done += chunk;
                    _frame += chunk;
                }

                for (var i = offset; i < offset + count; i++)
                {
                    var v = buffer[i];
                    if (v > 1f) buffer[i] = 1f;
                    else if (v < -1f) buffer[i] = -1f;
                }
                return count;
            }
        }

        private Item? Find(long frame)
        {
            var items = _items;
            int lo = 0, hi = items.Count - 1;
            while (lo <= hi)
            {
                var mid = (lo + hi) >> 1;
                var it = items[mid];
                if (frame < it.Start) hi = mid - 1;
                else if (frame >= it.Start + it.Length) lo = mid + 1;
                else return it;
            }
            return null;
        }

        private void MixLane(Item item, int lane, long local, int frames, float[] buffer, int at)
        {
            var reader = Reader(item.Wavs[lane]);
            if (reader is null) return;
            var block = reader.WaveFormat.BlockAlign; // 4 bytes: 16-bit stereo
            var pos = (item.In + local) * block;
            if (pos >= reader.Length) return;
            if (reader.Position != pos) reader.Position = pos;
            var bytes = frames * block;
            if (_raw.Length < bytes) _raw = new byte[bytes];
            var read = 0;
            while (read < bytes)
            {
                var n = reader.Read(_raw, read, bytes - read);
                if (n <= 0) break;
                read += n;
            }
            var got = read / block;
            var gain = item.Gains[lane];
            var peak = _peak[lane];
            for (var f = 0; f < got; f++)
            {
                // Short ramps at both ends of the segment.
                var g = gain;
                var fromStart = local + f;
                var toEnd = item.Length - fromStart;
                if (fromStart < EdgeFadeFrames) g *= fromStart / (float)EdgeFadeFrames;
                else if (toEnd < EdgeFadeFrames) g *= toEnd / (float)EdgeFadeFrames;

                for (var c = 0; c < Channels; c++)
                {
                    var s = BitConverter.ToInt16(_raw, f * block + c * 2) / 32768f;
                    var a = s < 0 ? -s : s;
                    if (a * gain > peak) peak = a * gain;
                    buffer[at + f * Channels + c] += s * g;
                }
            }
            _peak[lane] = peak;
        }

        public void Dispose()
        {
            lock (_sync)
            {
                foreach (var r in _readers.Values) r.Dispose();
                _readers.Clear();
            }
        }
    }
}
