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
        using (var enumerator = new MMDeviceEnumerator())
        {
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            _out = new WasapiOut(device, AudioClientShareMode.Shared, true, LatencyMs);
            _out.Init(DeviceFormat.Wrap(_mixer, device.AudioClient.MixFormat));
        }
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
    /// <param name="tempoReady">Called (on any thread) when a sped-up or slowed-down piece of sound becomes available.</param>
    public void SetTimeline(EditProject project, IReadOnlyDictionary<string, MediaSource> sources, Action? tempoReady = null)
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
            var wavs = src?.LaneWavs ?? new string?[Lanes.Count];
            var at = (long)Math.Round(s.In.TotalSeconds * SampleRate);
            if (s.IsFreeze || s.Disabled) wavs = new string?[Lanes.Count];
            else if (AudioCache.Needed(s.Speed, s.Sound) && src is not null)
            {
                // Speed and voice changes play pre-rendered sound (pitch kept unless asked otherwise).
                wavs = Enumerable.Range(0, Lanes.Count)
                    .Select(l => src.LaneWavs[l] is { } w ? AudioCache.Processed(w, s.In, s.SourceLength, s.Speed, s.Sound, tempoReady) : null)
                    .ToArray();
                at = 0;
            }
            items.Add(new TimelineMixer.Item(start, at, len, wavs, gains)
            {
                FadeIn = (long)Math.Round(Math.Min(s.FadeIn, s.Length.TotalSeconds / 2) * SampleRate),
                FadeOut = (long)Math.Round(Math.Min(s.FadeOut, s.Length.TotalSeconds / 2) * SampleRate),
            });
            start += len;
        }
        _mixer.SetItems(items);

        // Music, sound effects and voice-overs on their own tracks; they overlap the clips freely.
        var free = new List<TimelineMixer.FreeItem>();
        foreach (var o in project.Overlays)
        {
            if (!o.IsAudio || o.Disabled) continue;
            var decoded = AudioCache.Decoded(o.AudioPath, o.AudioStream, tempoReady);
            if (decoded is null) continue;
            var wav = decoded;
            var at = (long)Math.Round(o.AudioOffset * SampleRate);
            if (!o.Sound.IsNeutral)
            {
                wav = AudioCache.Processed(decoded, TimeSpan.FromSeconds(o.AudioOffset), o.Length, 1, o.Sound, tempoReady);
                if (wav is null) continue;
                at = 0;
            }
            var len = (long)Math.Round(o.Length.TotalSeconds * SampleRate);
            free.Add(new TimelineMixer.FreeItem((long)Math.Round(o.Start.TotalSeconds * SampleRate), at, len, wav,
                (float)Math.Clamp(o.Volume, 0, 2),
                (long)Math.Round(Math.Min(o.FadeIn, o.Length.TotalSeconds / 2) * SampleRate),
                (long)Math.Round(Math.Min(o.FadeOut, o.Length.TotalSeconds / 2) * SampleRate)));
        }
        _mixer.SetFree(free, ToFrame(project.Duration));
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

    /// <summary>
    /// Hands the device exactly its own mix format. Given a format it reports as "not supported" (plain float
    /// instead of the extensible form), NAudio inserts a converter that garbles the sound on some devices.
    /// </summary>
    private sealed class DeviceFormat : IWaveProvider
    {
        private readonly IWaveProvider _source;
        private DeviceFormat(IWaveProvider source, WaveFormat format) { _source = source; WaveFormat = format; }
        public WaveFormat WaveFormat { get; }
        public int Read(byte[] buffer, int offset, int count) => _source.Read(buffer, offset, count);

        public static IWaveProvider Wrap(ISampleProvider mixer, WaveFormat mix)
        {
            ISampleProvider p = mixer;
            if (mix.SampleRate != mixer.WaveFormat.SampleRate)
                p = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(p, mix.SampleRate);
            if (mix.Channels == 1) p = new NAudio.Wave.SampleProviders.StereoToMonoSampleProvider(p);
            else if (mix.Channels > 2) p = new SpreadChannels(p, mix.Channels);
            var isFloat = mix.Encoding == WaveFormatEncoding.IeeeFloat ||
                          (mix is WaveFormatExtensible x && x.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
            if (isFloat && mix.BitsPerSample == 32) return new DeviceFormat(p.ToWaveProvider(), mix);
            return p.ToWaveProvider16();
        }
    }

    /// <summary>Stereo into the first two of N device channels.</summary>
    private sealed class SpreadChannels : ISampleProvider
    {
        private readonly ISampleProvider _src;
        private readonly int _n;
        private float[] _tmp = [];
        public SpreadChannels(ISampleProvider src, int n) { _src = src; _n = n; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(src.WaveFormat.SampleRate, n); }
        public WaveFormat WaveFormat { get; }
        public int Read(float[] buffer, int offset, int count)
        {
            var frames = count / _n;
            if (_tmp.Length < frames * 2) _tmp = new float[frames * 2];
            var got = _src.Read(_tmp, 0, frames * 2) / 2;
            for (var i = offset; i < offset + count; i++) buffer[i] = 0; // not Array.Clear: NAudio passes a byte[] seen as float[]
            for (var f = 0; f < got; f++)
            {
                buffer[offset + f * _n] = _tmp[f * 2];
                buffer[offset + f * _n + 1] = _tmp[f * 2 + 1];
            }
            return got * _n;
        }
    }

    private static long ToFrame(TimeSpan t) => (long)Math.Round(t.TotalSeconds * SampleRate);

    /// <summary>Writes what playback would send to the speakers, without playing (diagnostics).</summary>
    public void DumpTo(string path, TimeSpan from, TimeSpan length)
    {
        _mixer.SeekFrame(ToFrame(from));
        using var w = new WaveFileWriter(path, _mixer.WaveFormat);
        var buf = new float[SampleRate / 100 * Channels];
        var total = ToFrame(length) * Channels;
        for (long done = 0; done < total; done += buf.Length)
        {
            var n = _mixer.Read(buf, 0, buf.Length);
            w.WriteSamples(buf, 0, n);
        }
    }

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
        public sealed record FreeItem(long Start, long In, long Length, string Wav, float Gain, long FadeIn, long FadeOut);

        private List<FreeItem> _free = new();
        private long _totalOverall;

        public void SetFree(List<FreeItem> items, long total)
        {
            lock (_sync)
            {
                _free = items;
                _totalOverall = total;
                TotalFrames = Math.Max(TotalFrames, total);
            }
        }

        public sealed record Item(long Start, long In, long Length, string?[] Wavs, float[] Gains)
        {
            public float[] Gains { get; set; } = Gains;
            public long FadeIn { get; init; }
            public long FadeOut { get; init; }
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
                TotalFrames = Math.Max(items.Count == 0 ? 0 : items[^1].Start + items[^1].Length, _totalOverall);
                // Close readers no longer referenced.
                var used = new HashSet<string>(items.SelectMany(i => i.Wavs).OfType<string>().Concat(_free.Select(f => f.Wav)),
                    StringComparer.OrdinalIgnoreCase);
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
                // Not Array.Clear: NAudio hands us a byte[] viewed as float[], and Array.Clear would clear only a quarter of it.
                for (var i = offset; i < offset + count; i++) buffer[i] = 0;
                var frames = count / Channels;
                var startFrame = _frame;
                var done = 0;
                while (done < frames)
                {
                    var item = Find(_frame);
                    if (item is null)
                    {
                        // A gap (items past the clips) stays silent while the clock keeps running.
                        var next = _items.FirstOrDefault(i => i.Start > _frame);
                        var gap = (int)Math.Min(frames - done, next is null ? frames - done : next.Start - _frame);
                        if (gap <= 0) break;
                        done += gap;
                        _frame += gap;
                        continue;
                    }
                    var local = _frame - item.Start;
                    var chunk = (int)Math.Min(frames - done, item.Length - local);
                    for (var lane = 0; lane < Lanes.Count; lane++)
                        MixLane(item, lane, local, chunk, buffer, offset + done * Channels);
                    done += chunk;
                    _frame += chunk;
                }
                foreach (var f in _free)
                {
                    var a = Math.Max(startFrame, f.Start);
                    var b = Math.Min(startFrame + frames, f.Start + f.Length);
                    if (b > a) MixFree(f, a - f.Start, (int)(b - a), buffer, offset + (int)(a - startFrame) * Channels);
                }
                if (_frame >= TotalFrames && TotalFrames > 0) _ended = true;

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
                if (fromStart < item.FadeIn) g *= fromStart / (float)item.FadeIn;
                if (toEnd < item.FadeOut) g *= toEnd / (float)item.FadeOut;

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

        private void MixFree(FreeItem item, long local, int frames, float[] buffer, int at)
        {
            var reader = Reader(item.Wav);
            if (reader is null) return;
            var block = reader.WaveFormat.BlockAlign;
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
            for (var f = 0; f < got; f++)
            {
                var g = item.Gain;
                var fromStart = local + f;
                var toEnd = item.Length - fromStart;
                if (fromStart < EdgeFadeFrames) g *= fromStart / (float)EdgeFadeFrames;
                else if (toEnd < EdgeFadeFrames) g *= toEnd / (float)EdgeFadeFrames;
                if (fromStart < item.FadeIn) g *= fromStart / (float)item.FadeIn;
                if (toEnd < item.FadeOut) g *= toEnd / (float)item.FadeOut;
                for (var c = 0; c < Channels; c++)
                    buffer[at + f * Channels + c] += BitConverter.ToInt16(_raw, f * block + c * 2) / 32768f * g;
            }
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
