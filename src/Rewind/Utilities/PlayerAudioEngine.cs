using NAudio.CoreAudioApi;
using NAudio.Wave;
using Rewind.Services;

namespace Rewind.Utilities;

/// <summary>
/// Plays several equally long WAV tracks in lock-step through one WASAPI output with per-track gain,
/// and serves as the player's master clock. All tracks are read by a single mixer, so they can never drift apart.
/// </summary>
public sealed class PlayerAudioEngine : IDisposable
{
    private const int LatencyMs = 60;

    private readonly WaveFileReader[] _readers;
    private readonly ISampleProvider[] _sources;
    private readonly SyncedMixer _mixer;
    private readonly WasapiOut _out;
    private readonly object _clockSync = new();
    private TimeSpan _seekBase;
    private bool _disposed;

    public PlayerAudioEngine(IReadOnlyList<string> wavPaths)
    {
        if (wavPaths.Count == 0) throw new ArgumentException("No tracks.", nameof(wavPaths));
        _readers = new WaveFileReader[wavPaths.Count];
        _sources = new ISampleProvider[wavPaths.Count];
        try
        {
            WaveFormat? format = null;
            for (var i = 0; i < wavPaths.Count; i++)
            {
                _readers[i] = new WaveFileReader(wavPaths[i]);
                var sp = _readers[i].ToSampleProvider();
                format ??= sp.WaveFormat;
                if (sp.WaveFormat.SampleRate != format.SampleRate || sp.WaveFormat.Channels != format.Channels)
                    throw new InvalidOperationException("Дорожки клипа имеют разный формат звука.");
                _sources[i] = sp;
            }
            Duration = _readers.Max(r => r.TotalTime);
            _mixer = new SyncedMixer(_sources, format!);
            _out = new WasapiOut(AudioClientShareMode.Shared, true, LatencyMs);
            _out.Init(_mixer);
        }
        catch
        {
            foreach (var r in _readers) r?.Dispose();
            throw;
        }
    }

    public int TrackCount => _readers.Length;
    public TimeSpan Duration { get; }
    public bool IsPlaying => _out.PlaybackState == PlaybackState.Playing;

    /// <summary>True once every track has run out while playing.</summary>
    public bool ReachedEnd => _mixer.Ended;

    /// <summary>Audible position: what the speakers are playing right now.</summary>
    public TimeSpan Position
    {
        get
        {
            lock (_clockSync)
            {
                if (_disposed) return _seekBase;
                double played = 0;
                if (_out.PlaybackState != PlaybackState.Stopped)
                {
                    var fmt = _out.OutputWaveFormat;
                    if (fmt is not null && fmt.AverageBytesPerSecond > 0)
                        played = _out.GetPosition() / (double)fmt.AverageBytesPerSecond;
                }
                var t = _seekBase + TimeSpan.FromSeconds(played);
                return t > Duration ? Duration : t;
            }
        }
    }

    public void Play()
    {
        if (_disposed) return;
        if (_mixer.Ended) Seek(TimeSpan.Zero);
        _out.Play();
    }

    /// <summary>
    /// Stops at the audible position. The device is stopped (not paused) so that buffered audio is discarded
    /// and the clock freezes exactly; resuming refills from this position.
    /// </summary>
    public void Pause()
    {
        if (_disposed || _out.PlaybackState != PlaybackState.Playing) return;
        var at = Position;
        lock (_clockSync)
        {
            _out.Stop();
            _mixer.SeekAll(_readers, at);
            _seekBase = at;
        }
    }

    /// <summary>Moves all tracks together. Restarts the device so no stale buffered audio is heard.</summary>
    public void Seek(TimeSpan position)
    {
        if (_disposed) return;
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        if (position > Duration) position = Duration;
        lock (_clockSync)
        {
            var wasPlaying = _out.PlaybackState == PlaybackState.Playing;
            if (_out.PlaybackState != PlaybackState.Stopped) _out.Stop();
            _mixer.SeekAll(_readers, position);
            _seekBase = position;
            if (wasPlaying) _out.Play();
        }
    }

    /// <summary>Linear gain for a track (0 = silent, 1 = original, 2 = +6 dB).</summary>
    public void SetGain(int track, float gain) => _mixer.SetGain(track, Math.Clamp(gain, 0f, 4f));

    /// <summary>Peak (0..1+) of the track's source signal since the previous call.</summary>
    public float TakePeak(int track) => _mixer.TakePeak(track);

    public void Dispose()
    {
        lock (_clockSync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _out.Stop(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Logger.Warn($"Player audio stop failed: {ex.Message}");
        }
        _out.Dispose();
        foreach (var r in _readers) r.Dispose();
    }

    /// <summary>Sums all sources with smoothed per-track gains; pads with silence after the end so the clock keeps running.</summary>
    private sealed class SyncedMixer : ISampleProvider
    {
        private readonly ISampleProvider[] _sources;
        private readonly float[] _targetGain;
        private readonly float[] _currentGain;
        private readonly float[] _peak;
        private readonly object _sync = new();
        private float[] _scratch = Array.Empty<float>();
        private volatile bool _ended;

        public SyncedMixer(ISampleProvider[] sources, WaveFormat format)
        {
            _sources = sources;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(format.SampleRate, format.Channels);
            _targetGain = Enumerable.Repeat(1f, sources.Length).ToArray();
            _currentGain = Enumerable.Repeat(1f, sources.Length).ToArray();
            _peak = new float[sources.Length];
        }

        public WaveFormat WaveFormat { get; }
        public bool Ended => _ended;

        public void SetGain(int track, float gain)
        {
            if ((uint)track < (uint)_targetGain.Length) Volatile.Write(ref _targetGain[track], gain);
        }

        public float TakePeak(int track)
        {
            if ((uint)track >= (uint)_peak.Length) return 0;
            lock (_sync)
            {
                var p = _peak[track];
                _peak[track] = 0;
                return p;
            }
        }

        public void SeekAll(WaveFileReader[] readers, TimeSpan position)
        {
            lock (_sync)
            {
                foreach (var r in readers)
                {
                    var bytes = (long)(position.TotalSeconds * r.WaveFormat.AverageBytesPerSecond);
                    bytes -= bytes % r.WaveFormat.BlockAlign;
                    r.Position = Math.Min(bytes, r.Length);
                }
                Array.Clear(_peak);
                _ended = false;
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            lock (_sync)
            {
                Array.Clear(buffer, offset, count);
                if (_scratch.Length < count) _scratch = new float[count];
                var channels = WaveFormat.Channels;
                var frames = count / channels;
                var anyData = false;

                for (var t = 0; t < _sources.Length; t++)
                {
                    var read = 0;
                    while (read < count)
                    {
                        var n = _sources[t].Read(_scratch, read, count - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read > 0) anyData = true;

                    var from = _currentGain[t];
                    var to = Volatile.Read(ref _targetGain[t]);
                    var peak = _peak[t];
                    var step = frames > 0 ? (to - from) / frames : 0;
                    var g = from;
                    for (var i = 0; i < read; i++)
                    {
                        if (i % channels == 0) g += step;
                        var s = _scratch[i];
                        var a = s < 0 ? -s : s;
                        if (a > peak) peak = a;
                        buffer[offset + i] += s * g;
                    }
                    _peak[t] = peak;
                    _currentGain[t] = to;
                }

                // Hard safety clip; gains above 100 % can push the sum past full scale.
                for (var i = 0; i < count; i++)
                {
                    var v = buffer[offset + i];
                    if (v > 1f) buffer[offset + i] = 1f;
                    else if (v < -1f) buffer[offset + i] = -1f;
                }

                if (!anyData) _ended = true;
                return count;
            }
        }
    }
}
