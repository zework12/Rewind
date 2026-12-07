using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Rewind.Services;

namespace Rewind.Audio;

/// <summary>
/// Shared-mode WASAPI capture (microphone or process loopback) converted by Windows to 48 kHz stereo float
/// and pushed into an <see cref="AudioTrack"/>. Runs on its own MTA thread.
/// </summary>
public sealed class WasapiSource : IDisposable
{
    private readonly Func<AudioClient> _clientFactory;
    private readonly bool _loopback;
    private readonly AudioTrack _track;
    private readonly string _name;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();
    private volatile bool _stop;
    private Exception? _startError;

    private WasapiSource(string name, Func<AudioClient> clientFactory, bool loopback, AudioTrack track)
    {
        _name = name;
        _clientFactory = clientFactory;
        _loopback = loopback;
        _track = track;
        _thread = new Thread(Run) { IsBackground = true, Name = "Rewind capture: " + name, Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>True once the capture thread ended (device lost, process gone, error).</summary>
    public bool HasFaulted { get; private set; }

    /// <summary>Captures a microphone; <paramref name="deviceId"/> null means the default capture device.</summary>
    public static WasapiSource StartMicrophone(string? deviceId, AudioTrack track) =>
        Start(new WasapiSource("mic " + (deviceId ?? "default"), () =>
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = deviceId is null
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)
                : enumerator.GetDevice(deviceId);
            return device.AudioClient;
        }, loopback: false, track));

    public static WasapiSource StartProcess(int processId, bool includeTree, AudioTrack track) =>
        Start(new WasapiSource($"process {(includeTree ? "include" : "exclude")} {processId}",
            () => ProcessLoopback.Activate(processId, includeTree, TimeSpan.FromSeconds(5)), loopback: true, track));

    private static WasapiSource Start(WasapiSource source)
    {
        source._thread.Start();
        if (!source._started.Wait(TimeSpan.FromSeconds(8)))
        {
            source.Dispose();
            throw new TimeoutException($"Capture '{source._name}' did not start");
        }
        if (source._startError is not null)
        {
            source.Dispose();
            throw new InvalidOperationException($"Capture '{source._name}' failed: {source._startError.Message}", source._startError);
        }
        return source;
    }

    private bool _loggedTiming;

    private void Run()
    {
        AudioClient? client = null;
        var evt = new AutoResetEvent(false);
        try
        {
            var format = WaveFormat.CreateIeeeFloatWaveFormat(AudioTrack.SampleRate, AudioTrack.Channels);
            var flags = AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm |
                        AudioClientStreamFlags.SrcDefaultQuality;
            if (_loopback) flags |= AudioClientStreamFlags.Loopback;

            client = _clientFactory();
            client.Initialize(AudioClientShareMode.Shared, flags, 200 * 10_000, 0, format, Guid.Empty);
            client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle());
            var capture = client.AudioCaptureClient;
            client.Start();
            _started.Set();
            Logger.Info($"Capture started: {_name}");

            var scratch = new float[AudioTrack.SampleRate * AudioTrack.Channels / 2];
            while (!_stop)
            {
                evt.WaitOne(100);
                int packet;
                while (!_stop && (packet = capture.GetNextPacketSize()) > 0)
                {
                    var data = capture.GetBuffer(out var frames, out var bufferFlags, out _, out var qpc);
                    var samples = frames * AudioTrack.Channels;
                    if (samples > scratch.Length) scratch = new float[samples];
                    var span = scratch.AsSpan(0, samples);
                    if ((bufferFlags & AudioClientBufferFlags.Silent) != 0)
                        span.Clear();
                    else
                        Marshal.Copy(data, scratch, 0, samples);
                    capture.ReleaseBuffer(frames);
                    // The timestamp is of the first frame; a glitch-flagged packet's time is not trustworthy.
                    var timed = qpc > 0 && (bufferFlags & AudioClientBufferFlags.TimestampError) == 0;
                    if (!_loggedTiming)
                    {
                        _loggedTiming = true;
                        Logger.Info($"Capture '{_name}': {(qpc > 0 ? $"timed, {(AudioTrack.Now100ns() - qpc) / 10_000.0:0.0} ms old" : "no timestamps")}");
                    }
                    _track.Write(span, timed ? qpc : 0);
                }
            }
            client.Stop();
        }
        catch (Exception ex)
        {
            if (!_started.IsSet) _startError = ex;
            else Logger.Warn($"Capture '{_name}' stopped: {ex.Message}");
            HasFaulted = true;
        }
        finally
        {
            _started.Set();
            client?.Dispose();
            evt.Dispose();
        }
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(1500);
    }
}
