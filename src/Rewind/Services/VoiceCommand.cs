using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Rewind.Audio;
using Rewind.Editing;

namespace Rewind.Services;

/// <summary>
/// Saves a replay when the player says the command phrase into the microphone. The microphone track is
/// recognised locally (whisper inside ffmpeg, the fast model) in three-second chunks; nothing leaves the computer.
/// </summary>
public sealed class VoiceCommand : IDisposable
{
    private readonly AudioTrack _mic;
    private readonly Action _onCommand;
    private Channel<float[]>? _audio;
    private Process? _ffmpeg;
    private CancellationTokenSource? _cts;
    private string _phrase = "сохрани";
    private long _lastFire;
    private bool _triedCpu;

    public VoiceCommand(AudioTrack mic, Action onCommand)
    {
        _mic = mic;
        _onCommand = onCommand;
    }

    /// <summary>Null while listening; otherwise why it does not.</summary>
    public string? Problem { get; private set; }

    public bool IsRunning => _ffmpeg is { HasExited: false };

    public void Apply(AppSettings s)
    {
        _phrase = s.VoiceCommandPhrase;
        if (s.VoiceCommandEnabled && !IsRunning) Start(gpu: true);
        else if (!s.VoiceCommandEnabled) Stop();
    }

    private void Start(bool gpu)
    {
        Stop();
        var model = Speech.Models.FirstOrDefault(m => m.Installed);
        if (model is null)
        {
            Problem = "Нужна модель распознавания речи: скачайте её в редакторе, вкладка «Субтитры»";
            return;
        }
        var log = Path.Combine(AppSettings.LocalDir, "voice-command.txt");
        try { File.WriteAllText(log, ""); } catch (IOException) { }

        var args = $"-hide_banner -nostdin -loglevel error -f f32le -ar {AudioTrack.SampleRate} -ac {AudioTrack.Channels} -i pipe:0 " +
                   $"-af \"aresample=16000,aformat=channel_layouts=mono,whisper=model={ClipTools.FilterPath(model.Path)}:language=auto:queue=3:format=text:use_gpu={(gpu ? 1 : 0)}:destination={ClipTools.FilterPath(log)}\" -f null -";
        var psi = Ffmpeg.CreateStartInfo(args);
        psi.RedirectStandardInput = true;
        try
        {
            var p = Process.Start(psi) ?? throw new IOException("ffmpeg не запустился");
            ChildProcessGuard.Attach(p);
            p.BeginErrorReadLine();
            if (psi.RedirectStandardOutput) p.BeginOutputReadLine();
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { }
            _ffmpeg = p;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            Problem = "Не удалось запустить распознавание";
            Logger.Warn($"Voice command: {ex.Message}");
            return;
        }

        _cts = new CancellationTokenSource();
        _audio = Channel.CreateBounded<float[]>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
        _mic.Tap += OnSamples;
        var ct = _cts.Token;
        var p2 = _ffmpeg;
        _ = Task.Run(() => FeedAsync(p2, ct));
        _ = Task.Run(() => WatchAsync(p2, log, gpu, ct));
        Problem = null;
        Logger.Info($"Voice command listening (gpu {gpu})");
    }

    private void OnSamples(ReadOnlySpan<float> samples) => _audio?.Writer.TryWrite(samples.ToArray());

    private async Task FeedAsync(Process p, CancellationToken ct)
    {
        try
        {
            var stdin = p.StandardInput.BaseStream;
            await foreach (var chunk in _audio!.Reader.ReadAllAsync(ct))
            {
                await stdin.WriteAsync(MemoryMarshal.AsBytes(chunk.AsSpan()).ToArray(), ct);
                await stdin.FlushAsync(ct);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException) { }
    }

    private async Task WatchAsync(Process p, string log, bool gpu, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        long read = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(400, ct);
                if (p.HasExited)
                {
                    // A GPU the whisper build cannot use fails at once: fall back to the processor once.
                    if (gpu && !_triedCpu && Environment.TickCount64 - started < 15000)
                    {
                        _triedCpu = true;
                        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() => Start(gpu: false));
                    }
                    else Problem = "Распознавание остановилось";
                    return;
                }
                string text;
                try
                {
                    using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (fs.Length <= read) continue;
                    fs.Seek(read, SeekOrigin.Begin);
                    using var reader = new StreamReader(fs);
                    text = await reader.ReadToEndAsync(ct);
                    read = fs.Length;
                }
                catch (IOException) { continue; }
                if (Matches(text, _phrase) && Environment.TickCount64 - _lastFire > 6000)
                {
                    _lastFire = Environment.TickCount64;
                    Logger.Info($"Voice command heard: {text.Trim()}");
                    System.Windows.Application.Current?.Dispatcher.InvokeAsync(_onCommand);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Whole-word match ignoring case, punctuation and "ё".</summary>
    public static bool Matches(string heard, string phrase)
    {
        static string Norm(string x) => new string(x.ToLowerInvariant().Replace('ё', 'е')
            .Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray());
        var h = " " + string.Join(' ', Norm(heard).Split(' ', StringSplitOptions.RemoveEmptyEntries)) + " ";
        var p = " " + string.Join(' ', Norm(phrase).Split(' ', StringSplitOptions.RemoveEmptyEntries)) + " ";
        return p.Trim().Length > 0 && h.Contains(p, StringComparison.Ordinal);
    }

    public void Stop()
    {
        _mic.Tap -= OnSamples;
        _cts?.Cancel();
        _cts = null;
        _audio?.Writer.TryComplete();
        _audio = null;
        try
        {
            if (_ffmpeg is { HasExited: false } p) p.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _ffmpeg?.Dispose();
        _ffmpeg = null;
    }

    public void Dispose() => Stop();
}
