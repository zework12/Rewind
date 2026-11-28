using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Rewind.Audio;
using Rewind.Services;

namespace Rewind.Recording;

public enum RecorderState { Stopped, Starting, Recording, Paused, Error }

/// <summary>
/// Continuous recording into a rolling on-disk buffer of 1-second MPEG-TS segments.
/// One ffmpeg process captures the screen (Desktop Duplication) and encodes it on the GPU; our three audio
/// tracks are fed to it through named pipes. Video frames are stamped with the wall clock relative to the same
/// instant T0 at which the audio pacer emits sample 0, so all tracks stay aligned.
/// </summary>
public sealed class ReplayRecorder : IDisposable
{
    private const int SegmentSeconds = 1;

    /// <summary>
    /// Frames reach setpts a little after they were on screen (Desktop Duplication + filter queue).
    /// Measured with a flash-and-beep test: ~40-90 ms; we back-date frames by the conservative end.
    /// </summary>
    private const long CaptureLatencyMicros = 40_000;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly AudioCaptureManager _audio;
    private readonly object _sync = new();
    private readonly string _bufferRoot = Path.Combine(AppSettings.LocalDir, BufferFolderName);
    private AppSettings _settings;

    private Session? _session;
    /// <summary>The session that ran before an unexpected restart; its segments still count towards a replay.</summary>
    private Session? _previous;
    private bool _wantRunning;
    private bool _disposed;
    private int _sessionCounter;
    private int _quickFailures;
    private int _encoderFallback;

    public ReplayRecorder(AppSettings settings, AudioCaptureManager audio)
    {
        _settings = settings;
        _audio = audio;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    /// <summary>Folder under LocalDir for the rolling buffer (the self-test uses its own).</summary>
    public static string BufferFolderName { get; set; } = "buffer";

    public event Action? StateChanged;

    public RecorderState State { get; private set; } = RecorderState.Stopped;
    public string StatusText { get; private set; } = "";
    public VideoEncoder? ActiveEncoder => _session?.Encoder;

    /// <summary>Seconds of footage currently available in the buffer (current session plus a kept previous one).</summary>
    public double BufferedSeconds
    {
        get
        {
            var s = _session;
            if (s is null || !s.IsRunning) return 0;
            var pos = Math.Max(0, (UnixMicros() - s.T0Micros) / 1e6);
            pos += _previous?.RecordedSeconds ?? 0;
            return Math.Min(pos, _settings.BufferSeconds);
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            _wantRunning = true;
            _quickFailures = 0;
            _encoderFallback = 0;
            DropPrevious();
            CleanBuffer(keep: null);
            StartSessionLocked();
        }
    }

    public void Stop(RecorderState finalState = RecorderState.Stopped)
    {
        lock (_sync)
        {
            _wantRunning = false;
            StopSessionLocked();
            DropPrevious();
            SetState(finalState, finalState == RecorderState.Paused ? "Запись на паузе" : "Запись остановлена");
        }
    }

    public void ApplySettings(AppSettings settings)
    {
        lock (_sync)
        {
            var restart = settings.Fps != _settings.Fps || settings.MonitorIndex != _settings.MonitorIndex ||
                          settings.OutputHeight != _settings.OutputHeight || settings.Quality != _settings.Quality ||
                          settings.Encoder != _settings.Encoder || settings.DrawCursor != _settings.DrawCursor ||
                          settings.BufferSeconds > _settings.BufferSeconds;
            _settings = settings;
            if (restart && _wantRunning)
            {
                _quickFailures = 0;
                _encoderFallback = 0;
                StopSessionLocked();
                DropPrevious();
                CleanBuffer(keep: null);
                StartSessionLocked();
            }
        }
    }

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
        lock (_sync)
        {
            // Capture devices and the clock are not trustworthy across sleep: start a fresh session.
            if (!_wantRunning || _disposed) return;
            Logger.Info("Resume from sleep: restarting recording session");
            RestartAfterInterruptionLocked(_session);
            ScheduleRestart(quickFailure: false);
        }
    }

    private VideoEncoder PickEncoder()
    {
        if (_settings.Encoder != VideoEncoder.Auto) return _settings.Encoder;
        var order = new[] { VideoEncoder.IntelQsv, VideoEncoder.Nvidia, VideoEncoder.Cpu };
        var start = _settings.ProbedEncoder is { } p ? Array.IndexOf(order, p) : 0;
        if (start < 0) start = 0;
        return order[Math.Min(start + _encoderFallback, order.Length - 1)];
    }

    private void StartSessionLocked()
    {
        if (_disposed) return;
        if (!Ffmpeg.IsAvailable)
        {
            SetState(RecorderState.Error, "Не найден ffmpeg — переустановите программу");
            return;
        }

        var encoder = PickEncoder();
        var id = Interlocked.Increment(ref _sessionCounter);
        Session? session = null;
        try
        {
            var dir = Path.Combine(_bufferRoot, $"s{Environment.ProcessId}_{id}");
            Directory.CreateDirectory(dir);
            session = new Session(this, dir, $"rewind_{Environment.ProcessId}_{id}", encoder, _settings.Clone());
            _session = session;
            SetState(RecorderState.Starting, "Запуск записи…");
            session.Start();
        }
        catch (Exception ex)
        {
            Logger.Error("Recorder start failed", ex);
            if (_session == session) _session = null;
            session?.Dispose();
            SetState(RecorderState.Error, "Не удалось начать запись");
            ScheduleRestart(quickFailure: true);
        }
    }

    private void StopSessionLocked()
    {
        var s = _session;
        _session = null;
        s?.Dispose();
    }

    private void DropPrevious()
    {
        _previous = null;
    }

    /// <summary>Stops <paramref name="ended"/> but keeps its footage as the previous session for replays.</summary>
    private void RestartAfterInterruptionLocked(Session? ended)
    {
        if (ended is null) return;
        if (_session == ended) _session = null;
        ended.Dispose();
        // Keep the interrupted session only if it actually recorded something worth saving.
        if (ended.RecordedSeconds >= 2) _previous = ended;
        CleanBuffer(keep: _previous?.Directory);
    }

    private void CleanBuffer(string? keep)
    {
        if (!Directory.Exists(_bufferRoot)) return;
        foreach (var d in Directory.EnumerateDirectories(_bufferRoot))
        {
            if (keep is not null && string.Equals(Path.GetFullPath(d), Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase))
                continue;
            try { Directory.Delete(d, recursive: true); }
            catch (IOException ex) { Logger.Warn($"Buffer cleanup: {ex.Message}"); }
            catch (UnauthorizedAccessException ex) { Logger.Warn($"Buffer cleanup: {ex.Message}"); }
        }
    }

    private void OnSessionHealthy(Session s)
    {
        lock (_sync)
        {
            if (s != _session) return;
            _quickFailures = 0;
            if (_settings.Encoder == VideoEncoder.Auto && _settings.ProbedEncoder != s.Encoder)
            {
                _settings.ProbedEncoder = s.Encoder;
                _settings.Save();
            }
            SetState(RecorderState.Recording, "Идёт запись");
        }
    }

    private void OnSessionEnded(Session s, bool quickFailure, bool encoderError, string reason)
    {
        lock (_sync)
        {
            if (s != _session) return;
            Logger.Warn($"Recording session ended ({s.Encoder}, encoder error: {encoderError}): {reason}");
            RestartAfterInterruptionLocked(s);
            if (!_wantRunning) return;
            if (encoderError && _settings.Encoder == VideoEncoder.Auto)
            {
                // Only a failure to open the encoder moves us down the list (QSV → NVENC → CPU).
                // Display changes, locked screen or a full disk retry the same encoder.
                if (_settings.ProbedEncoder is not null)
                {
                    _settings.ProbedEncoder = null;
                    _settings.Save();
                }
                else
                {
                    _encoderFallback++;
                }
            }
            SetState(RecorderState.Error, "Запись прервалась, перезапускаю…");
            ScheduleRestart(quickFailure);
        }
    }

    private void ScheduleRestart(bool quickFailure)
    {
        if (quickFailure) _quickFailures++;
        var delay = quickFailure ? Math.Min(30_000, 1500 * _quickFailures) : 1500;
        _ = Task.Delay(delay).ContinueWith(_ =>
        {
            lock (_sync)
            {
                if (_wantRunning && _session is null && !_disposed) StartSessionLocked();
            }
        }, TaskScheduler.Default);
    }

    private void SetState(RecorderState state, string text)
    {
        State = state;
        StatusText = text;
        try { StateChanged?.Invoke(); }
        catch (Exception ex) { Logger.Warn($"StateChanged handler: {ex.Message}"); }
    }

    /// <summary>
    /// Writes the last <paramref name="duration"/> of the buffer to an .mp4 with four audio tracks
    /// (mix, microphone, friend, desktop). Returns the created file path.
    /// </summary>
    public async Task<string> SaveReplayAsync(TimeSpan duration, CancellationToken ct = default)
    {
        Session s;
        Session? previous;
        lock (_sync)
        {
            s = _session ?? throw new InvalidOperationException("Запись сейчас не идёт");
            previous = _previous;
        }
        var clipsDir = _settings.ClipsFolder;
        Directory.CreateDirectory(clipsDir);
        var name = $"Повтор {DateTime.Now:yyyy-MM-dd HH-mm-ss}";
        var output = Path.Combine(clipsDir, name + ".mp4");
        for (var i = 2; File.Exists(output); i++) output = Path.Combine(clipsDir, $"{name} ({i}).mp4");

        var tmp = Path.Combine(AppSettings.LocalDir, $"save_{Guid.NewGuid():N}.ts");
        var tmpPrev = Path.Combine(AppSettings.LocalDir, $"save_{Guid.NewGuid():N}_prev.ts");
        var concatList = Path.Combine(AppSettings.LocalDir, $"save_{Guid.NewGuid():N}.txt");
        try
        {
            var want = Math.Min(duration.TotalSeconds, _settings.BufferSeconds);
            var currentSeconds = Math.Max(0, (UnixMicros() - s.T0Micros) / 1e6);
            EnsureFreeSpace(s.TailBytes(want), clipsDir);

            var offset = await Task.Run(() => s.CollectTail(TimeSpan.FromSeconds(want), tmp, live: true), ct).ConfigureAwait(false);

            // A restart (display change, sleep) split the buffer: take the rest from the previous session.
            double prevOffset = -1;
            var missing = want - currentSeconds;
            if (previous is not null && missing > 1)
                prevOffset = await Task.Run(() => previous.CollectTail(TimeSpan.FromSeconds(missing), tmpPrev, live: false), ct)
                    .ConfigureAwait(false);

            var friendTitle = string.IsNullOrWhiteSpace(_audio.FriendAppName) ? "Друг" : $"Друг ({_audio.FriendAppName})";
            string[] titles = ["Всё вместе", "Мой микрофон", friendTitle, "Звук компьютера"];
            string Args(string input)
            {
                var sb = new StringBuilder();
                sb.Append("-hide_banner -loglevel error -y ").Append(input).Append(" -map 0:v:0 -map 0:a -c copy ");
                for (var i = 0; i < titles.Length; i++)
                {
                    sb.Append($"-metadata:s:a:{i} title={Ffmpeg.Q(titles[i])} ");
                    sb.Append($"-metadata:s:a:{i} handler_name={Ffmpeg.Q(titles[i])} ");
                    sb.Append($"-disposition:a:{i} {(i == 0 ? "default" : "0")} ");
                }
                sb.Append("-metadata:s:v:0 handler_name=Rewind ");
                sb.Append("-metadata comment=").Append(Ffmpeg.Q("Rewind: дорожки " + string.Join(" / ", titles))).Append(' ');
                sb.Append("-movflags +faststart ").Append(Ffmpeg.Q(output));
                return sb.ToString();
            }
            string Single(double skip) =>
                (skip > 0.05 ? string.Create(Inv, $"-ss {skip:0.###} ") : "") + "-i " + Ffmpeg.Q(tmp);

            int code;
            string log;
            if (prevOffset >= 0)
            {
                static string Entry(string file, double inpoint) =>
                    $"file '{file.Replace("\\", "/").Replace("'", "'\\''")}'\n" +
                    (inpoint > 0.05 ? string.Create(Inv, $"inpoint {inpoint:0.###}\n") : "");
                await File.WriteAllTextAsync(concatList, Entry(tmpPrev, prevOffset) + Entry(tmp, offset), ct).ConfigureAwait(false);
                (code, log) = await Ffmpeg.RunAsync(Args($"-f concat -safe 0 -i {Ffmpeg.Q(concatList)}"), ct).ConfigureAwait(false);
            }
            else
            {
                (code, log) = await Ffmpeg.RunAsync(Args(Single(offset)), ct).ConfigureAwait(false);
            }
            if (code == 0 && !await HasVideoAsync(output, ct).ConfigureAwait(false))
            {
                // Seeking past the last keyframe drops the video stream; keep the whole tail instead.
                Logger.Warn("Clip had no video; saving the current session without trim");
                (code, log) = await Ffmpeg.RunAsync(Args(Single(0)), ct).ConfigureAwait(false);
            }
            if (code != 0 || !File.Exists(output))
            {
                Logger.Error($"Save remux failed ({code}): {log}");
                TryDelete(output);
                throw new IOException("Не удалось собрать файл повтора");
            }
            Logger.Info($"Replay saved: {output}");
            return output;
        }
        finally
        {
            TryDelete(tmp);
            TryDelete(tmpPrev);
            TryDelete(concatList);
        }
    }

    /// <summary>
    /// Saving needs room for a temporary copy plus the clip. Refusing early keeps a full disk from also
    /// breaking the running recording.
    /// </summary>
    private static void EnsureFreeSpace(long tailBytes, string clipsDir)
    {
        const long reserve = 300L * 1024 * 1024;
        foreach (var dir in new[] { AppSettings.LocalDir, clipsDir })
        {
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(dir));
                if (root is null) continue;
                var free = new DriveInfo(root).AvailableFreeSpace;
                if (free < tailBytes + reserve)
                    throw new IOException($"На диске {root.TrimEnd('\\')} не хватает места для повтора");
            }
            catch (ArgumentException ex)
            {
                Logger.Warn($"Free space check for {dir}: {ex.Message}");
            }
        }
    }

    private static async Task<bool> HasVideoAsync(string file, CancellationToken ct)
    {
        var (_, log) = await Ffmpeg.RunAsync($"-hide_banner -i {Ffmpeg.Q(file)}", ct).ConfigureAwait(false);
        return log.Contains("Video:", StringComparison.Ordinal);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException ex) { Logger.Warn($"Delete {path}: {ex.Message}"); }
        catch (UnauthorizedAccessException ex) { Logger.Warn($"Delete {path}: {ex.Message}"); }
    }

    internal static long UnixMicros() => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10;

    public void Dispose()
    {
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        lock (_sync)
        {
            _disposed = true;
            _wantRunning = false;
            StopSessionLocked();
        }
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);

    /// <summary>One ffmpeg process + audio pacer + segment directory.</summary>
    private sealed class Session : IDisposable
    {
        private readonly ReplayRecorder _owner;
        private readonly string _dir;
        private readonly AppSettings _cfg;
        private readonly PipeOut[] _pipes;
        private readonly AudioTrack[] _tracks;
        private readonly Queue<string> _stderrTail = new();
        private readonly int _wrap;
        private Process? _ffmpeg;
        private Thread? _pacer;
        private volatile bool _stopping;
        private bool _healthy;
        private DateTime _startedAt;

        public Session(ReplayRecorder owner, string dir, string pipePrefix, VideoEncoder encoder, AppSettings cfg)
        {
            _owner = owner;
            _dir = dir;
            _cfg = cfg;
            Encoder = encoder;
            _tracks = [owner._audio.Mic, owner._audio.Friend, owner._audio.Desktop];
            _pipes = [new PipeOut(pipePrefix + "_mic"), new PipeOut(pipePrefix + "_friend"), new PipeOut(pipePrefix + "_desk")];
            _wrap = cfg.BufferSeconds / SegmentSeconds + 40;
            // Start far enough in the future that ffmpeg is up and the pacer can begin exactly on time.
            T0Micros = UnixMicros() + 1_500_000;
        }

        public VideoEncoder Encoder { get; }
        public long T0Micros { get; }
        public string Directory => _dir;

        public bool IsRunning
        {
            get
            {
                if (_stopping || _ffmpeg is not { } p) return false;
                try { return !p.HasExited; }
                catch (InvalidOperationException) { return false; } // disposed by a concurrent restart
            }
        }

        private double _recordedAtStop = -1;

        /// <summary>Seconds of footage in this session (frozen once it stops).</summary>
        public double RecordedSeconds
        {
            get
            {
                if (_recordedAtStop >= 0) return _recordedAtStop;
                var list = ReadList();
                return list.Count == 0 ? 0 : list.Max(x => x.End);
            }
        }

        private string ListFile => Path.Combine(_dir, "list.csv");

        public void Start()
        {
            var args = BuildArgs();
            Logger.Info($"ffmpeg start ({Encoder}): {args}");
            var p = new Process { StartInfo = Ffmpeg.CreateStartInfo(args), EnableRaisingEvents = true };
            p.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (_stderrTail)
                {
                    _stderrTail.Enqueue(e.Data);
                    while (_stderrTail.Count > 40) _stderrTail.Dequeue();
                }
            };
            p.Exited += (_, _) => OnExited();
            _startedAt = DateTime.UtcNow;
            p.Start();
            ChildProcessGuard.Attach(p);
            try { p.PriorityClass = ProcessPriorityClass.AboveNormal; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Logger.Warn($"ffmpeg priority: {ex.Message}");
            }
            p.BeginErrorReadLine();
            p.BeginOutputReadLine();
            _ffmpeg = p;

            _pacer = new Thread(PaceAudio) { IsBackground = true, Name = "Rewind audio pacer", Priority = ThreadPriority.Highest };
            _pacer.Start();
        }

        private string BuildArgs()
        {
            var fps = _cfg.Fps;
            var h = _cfg.OutputHeight;
            var q = _cfg.Quality;
            var grab = string.Create(Inv,
                $"ddagrab=output_idx={_cfg.MonitorIndex}:framerate={fps}:draw_mouse={(_cfg.DrawCursor ? 1 : 0)}," +
                $"setpts=(RTCTIME-{T0Micros + CaptureLatencyMicros})/(TB*1000000),trim=start=0");

            string chain, codec;
            switch (Encoder)
            {
                case VideoEncoder.IntelQsv:
                    chain = grab + ",hwmap=derive_device=qsv,format=qsv" + (h > 0 ? $",scale_qsv=w=-1:h={h}" : "");
                    codec = $"-c:v h264_qsv -preset veryfast -global_quality {q switch { VideoQuality.High => 20, VideoQuality.Compact => 29, _ => 24 }} " +
                            $"-look_ahead 0 -g {fps} -bf 0 -async_depth 4 -forced_idr 1";
                    break;
                case VideoEncoder.Nvidia:
                    chain = grab + ",hwdownload,format=bgra" + (h > 0 ? $",scale=-2:{h}:flags=bicubic" : "");
                    codec = $"-c:v h264_nvenc -preset p4 -tune hq -rc vbr -cq {q switch { VideoQuality.High => 19, VideoQuality.Compact => 28, _ => 23 }} " +
                            $"-b:v 0 -maxrate 40M -bufsize 40M -g {fps} -bf 0 -forced-idr 1";
                    break;
                default:
                    chain = grab + ",hwdownload,format=bgra" + (h > 0 ? $",scale=-2:{h}:flags=bicubic" : "") + ",format=yuv420p";
                    codec = $"-c:v libx264 -preset veryfast -tune zerolatency -crf {q switch { VideoQuality.High => 20, VideoQuality.Compact => 28, _ => 23 }} " +
                            $"-g {fps} -bf 0 -threads 4";
                    break;
            }

            var sb = new StringBuilder();
            sb.Append("-hide_banner -loglevel warning ");
            foreach (var pipe in _pipes)
                sb.Append($"-thread_queue_size 4096 -f f32le -ar {AudioTrack.SampleRate} -ac {AudioTrack.Channels} -i {pipe.Path} ");
            sb.Append("-filter_complex \"").Append(chain).Append("[v];")
              .Append("[0:a][1:a][2:a]amix=inputs=3:normalize=0:duration=longest,alimiter=limit=0.97:level=false[mix]\" ");
            sb.Append("-map [v] -map [mix] -map 0:a -map 1:a -map 2:a ");
            // Time-based keyframes: a static screen produces few frames, so a frame-count GOP is not enough.
            sb.Append("-fps_mode passthrough ").Append(codec).Append(" -force_key_frames \"expr:gte(t,n_forced*")
              .Append(SegmentSeconds).Append(")\" ");
            sb.Append("-c:a aac -b:a 160k -ar 48000 ");
            sb.Append("-copyts -muxdelay 0 -muxpreload 0 ");
            sb.Append($"-f segment -segment_time {SegmentSeconds} -segment_format mpegts -segment_wrap {_wrap} ");
            sb.Append($"-segment_list {Ffmpeg.Q(ListFile)} -segment_list_type csv -segment_list_size {_wrap - 10} ");
            sb.Append("-reset_timestamps 0 ").Append(Ffmpeg.Q(Path.Combine(_dir, "seg%05d.ts")));
            return sb.ToString();
        }

        private void PaceAudio()
        {
            const int frames = 480; // 10 ms
            var floats = new float[frames * AudioTrack.Channels];
            var bytes = new byte[floats.Length * sizeof(float)];
            timeBeginPeriod(1);
            try
            {
                while (!_stopping && UnixMicros() < T0Micros - 2000) Thread.Sleep(1);
                while (!_stopping && UnixMicros() < T0Micros) Thread.SpinWait(50);
                foreach (var t in _tracks) t.Clear();

                var sw = Stopwatch.StartNew();
                long written = 0;
                while (!_stopping)
                {
                    // Same clock as the video timestamps (RTCTIME), so audio can never drift from the picture.
                    var due = (UnixMicros() - T0Micros) * AudioTrack.SampleRate / 1_000_000;
                    if (Math.Abs(due - written) > AudioTrack.SampleRate)
                    {
                        // The wall clock jumped (time sync, manual change, sleep): this timeline is no longer valid.
                        Logger.Warn($"Clock jump of {(due - written) / (double)AudioTrack.SampleRate:0.0} s; restarting session");
                        break;
                    }
                    if (written > (long)AudioTrack.SampleRate * 3600 * 23)
                    {
                        // MPEG-TS timestamps wrap after 26.5 h with -copyts; start a fresh timeline well before that.
                        Logger.Info("Session is 23 h old; rotating");
                        break;
                    }
                    while (!_stopping && written + frames <= due)
                    {
                        for (var i = 0; i < _tracks.Length; i++)
                        {
                            _tracks[i].Read(floats);
                            Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
                            _pipes[i].Write(bytes);
                        }
                        written += frames;
                    }
                    if (!_healthy && sw.Elapsed > TimeSpan.FromSeconds(4)) CheckHealthy();
                    if (_pipes.Any(p => p.IsBroken) && !_stopping) break;
                    Thread.Sleep(4);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Audio pacer crashed", ex);
            }
            finally
            {
                timeEndPeriod(1);
                if (!_stopping)
                {
                    // Without the pacer ffmpeg would keep writing silent clips; end the session so it restarts.
                    try { _ffmpeg?.Kill(entireProcessTree: true); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        Logger.Warn($"ffmpeg kill after pacer exit: {ex.Message}");
                    }
                }
            }
        }

        private void CheckHealthy()
        {
            try
            {
                if (File.Exists(ListFile) && new FileInfo(ListFile).Length > 0)
                {
                    _healthy = true;
                    _owner.OnSessionHealthy(this);
                }
            }
            catch (IOException) { /* being rewritten; next tick */ }
        }

        private void OnExited()
        {
            if (_stopping) return;
            string tail;
            lock (_stderrTail) tail = string.Join(" | ", _stderrTail);
            var quick = !_healthy || DateTime.UtcNow - _startedAt < TimeSpan.FromSeconds(10);
            // Only these mean "this encoder cannot work here"; anything else is retried with the same encoder.
            var encoderError = !_healthy && System.Text.RegularExpressions.Regex.IsMatch(tail,
                "Error while opening encoder|Could not open encoder|No NVENC capable|nvenc|qsv|MFX|libvpl|hwmap|derive",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            int? exitCode = null;
            try { exitCode = _ffmpeg?.ExitCode; }
            catch (InvalidOperationException) { /* already disposed */ }
            _owner.OnSessionEnded(this, quick, encoderError, $"exit {exitCode}: {tail}");
        }

        private readonly record struct Segment(string File, double Start, double End);

        private List<Segment> ReadList()
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    using var fs = new FileStream(ListFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(fs);
                    var list = new List<Segment>();
                    while (reader.ReadLine() is { } line)
                    {
                        var parts = line.Split(',');
                        if (parts.Length < 3) continue;
                        if (double.TryParse(parts[1], NumberStyles.Float, Inv, out var a) &&
                            double.TryParse(parts[2], NumberStyles.Float, Inv, out var b))
                            list.Add(new Segment(parts[0].Trim('"'), a, b));
                    }
                    return list;
                }
                catch (IOException)
                {
                    Thread.Sleep(30);
                }
            }
            return [];
        }

        /// <summary>
        /// Concatenates the segments covering the last <paramref name="duration"/> (plus the segment still being
        /// written) into <paramref name="target"/>. Returns how many seconds to skip at its start.
        /// </summary>
        /// <param name="live">False for a stopped session: its "now" is the end of its last segment.</param>
        public double CollectTail(TimeSpan duration, string target, bool live)
        {
            var list = ReadList();
            if (list.Count == 0) throw new InvalidOperationException("Буфер ещё пуст — подождите пару секунд");

            var now = live ? (UnixMicros() - T0Micros) / 1e6 : list.Max(x => x.End);
            var from = now - Math.Min(duration.TotalSeconds, _cfg.BufferSeconds);
            var picked = list.Where(x => x.End > from).OrderBy(x => x.Start).ToList();
            if (picked.Count == 0) picked = [list[^1]];

            var files = picked.Select(x => Path.Combine(_dir, x.File)).ToList();
            var last = list.MaxBy(x => x.Start);
            var partial = NextSegmentPath(last.File);
            if (partial is not null && File.Exists(partial) &&
                File.GetLastWriteTimeUtc(partial) >= File.GetLastWriteTimeUtc(Path.Combine(_dir, last.File)))
                files.Add(partial);

            using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                foreach (var f in files)
                {
                    try
                    {
                        using var input = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20);
                        var length = input.Length - input.Length % 188; // whole TS packets only
                        CopyBytes(input, output, length);
                    }
                    catch (FileNotFoundException)
                    {
                        Logger.Warn($"Segment vanished during save: {f}");
                    }
                }
            }
            return Math.Max(0, from - picked[0].Start);
        }

        /// <summary>Approximate size on disk of the last <paramref name="seconds"/> of footage.</summary>
        public long TailBytes(double seconds)
        {
            try
            {
                var files = new DirectoryInfo(_dir).GetFiles("seg*.ts").OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take((int)Math.Ceiling(seconds / SegmentSeconds) + 2);
                return files.Sum(f => f.Length);
            }
            catch (IOException) { return 0; }
        }

        private static void CopyBytes(Stream input, Stream output, long length)
        {
            var buffer = new byte[1 << 20];
            while (length > 0)
            {
                var n = input.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
                if (n <= 0) break;
                output.Write(buffer, 0, n);
                length -= n;
            }
        }

        private string? NextSegmentPath(string lastFile)
        {
            var digits = new string(Path.GetFileNameWithoutExtension(lastFile).Where(char.IsDigit).ToArray());
            if (!int.TryParse(digits, NumberStyles.None, Inv, out var idx)) return null;
            return Path.Combine(_dir, $"seg{(idx + 1) % _wrap:00000}.ts");
        }

        public void Dispose()
        {
            if (_stopping) return;
            _stopping = true;
            var p = _ffmpeg;
            try
            {
                if (p is { HasExited: false })
                {
                    // 'q' lets ffmpeg finish the current segment cleanly; then make sure it is gone.
                    try { p.StandardInput.Write('q'); p.StandardInput.Flush(); }
                    catch (IOException) { /* stdin already closed */ }
                    foreach (var pipe in _pipes) pipe.Dispose();
                    if (!p.WaitForExit(3000)) p.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException ex)
            {
                Logger.Warn($"ffmpeg stop: {ex.Message}");
            }
            foreach (var pipe in _pipes) pipe.Dispose();
            _pacer?.Join(1000);
            p?.Dispose();
            var list = ReadList();
            _recordedAtStop = list.Count == 0 ? 0 : list.Max(x => x.End);
        }
    }
}
