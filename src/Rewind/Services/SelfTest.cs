using System.IO;
using System.Windows;
using System.Windows.Media;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Rewind.Recording;

namespace Rewind.Services;

/// <summary>
/// Headless check: "Rewind.exe --selftest N" records for N+4 seconds, saves the last N seconds into
/// %LOCALAPPDATA%\Rewind\selftest and writes a report to selftest.txt there. Exit code 0 = clip saved.
/// </summary>
public static class SelfTest
{
    /// <param name="sync">Flash a white square in the top-left corner together with a 1 kHz beep (A/V sync check).</param>
    public static async Task<int> RunAsync(int seconds, bool sync = false, bool twice = false)
    {
        var dir = Path.Combine(AppSettings.LocalDir, "selftest");
        Directory.CreateDirectory(dir);
        var report = Path.Combine(dir, "selftest.txt");
        var lines = new List<string> { $"selftest {DateTime.Now:O}, {seconds}s" };
        var settings = AppSettings.Load();
        settings.IsTransient = true;
        settings.ClipsFolder = dir;
        settings.BufferSeconds = Math.Max(15, seconds);
        if (sync)
        {
            // Our own beep is excluded from the desktop track, so capture it as the voice chat app instead (track a:2).
            settings.VoiceEnabled = true;
            settings.VoiceApp = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
        }

        ReplayRecorder.BufferFolderName = "buffer-selftest";
        using var controller = new ReplayController(settings);
        controller.Audio.Start();
        controller.Recorder.StateChanged += () => lines.Add($"{DateTime.Now:HH:mm:ss.fff} state {controller.Recorder.State}: {controller.Recorder.StatusText}");
        controller.Recorder.Start();
        var code = 1;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds + 4);
            var flashed = false;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(1000);
                if (sync && !flashed && controller.Recorder.State == RecorderState.Recording)
                {
                    flashed = true;
                    await Task.Delay(1500);
                    lines.Add($"flash at {DateTime.Now:HH:mm:ss.fff}");
                    await FlashAndBeepAsync();
                }
                lines.Add($"{DateTime.Now:HH:mm:ss} " + string.Join("  ", controller.Audio.Tracks.Select(t =>
                    $"{t.Kind}={t.TakePeak():0.000}/{t.SamplesWritten / 2} [{t.Status}]")));
            }
            lines.Add($"encoder {controller.Recorder.ActiveEncoder}, state {controller.Recorder.State}");
            var path = await controller.Recorder.SaveReplayAsync(TimeSpan.FromSeconds(seconds));
            lines.Add($"saved {path} ({new FileInfo(path).Length} bytes)");
            if (twice)
            {
                // A second replay must hold only what was recorded after the first one.
                lines.Add($"buffered right after save: {controller.Recorder.BufferedSeconds:0.0}s");
                await Task.Delay(6000);
                lines.Add($"buffered before second save: {controller.Recorder.BufferedSeconds:0.0}s");
                var second = await controller.Recorder.SaveReplayAsync(TimeSpan.FromSeconds(seconds));
                lines.Add($"saved {second} ({new FileInfo(second).Length} bytes)");
            }
            code = 0;
        }
        catch (Exception ex)
        {
            lines.Add("FAILED: " + ex);
        }
        controller.Recorder.Stop();
        File.WriteAllLines(report, lines);
        return code;
    }

    /// <summary>
    /// "--featuretest": screenshot, markers, a recording without limit, a replay, compression for messengers,
    /// a vertical video and the voice phrase matcher. Report in selftest\features.txt.
    /// </summary>
    public static async Task<int> FeaturesAsync()
    {
        var dir = Path.Combine(AppSettings.LocalDir, "selftest", "features");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var lines = new List<string> { $"featuretest {DateTime.Now:O}" };
        var settings = AppSettings.Load();
        settings.IsTransient = true;
        settings.ClipsFolder = dir;
        settings.BufferSeconds = 30;
        ReplayRecorder.BufferFolderName = "buffer-selftest";
        using var controller = new ReplayController(settings);
        controller.Audio.Start();
        controller.Recorder.Start();
        var code = 0;
        async Task Step(string name, Func<Task<string>> run)
        {
            try { lines.Add($"{name}: {await run()}"); }
            catch (Exception ex) { lines.Add($"{name}: FAILED {ex.Message}"); code = 1; }
        }
        try
        {
            for (var i = 0; i < 20 && controller.Recorder.State != RecorderState.Recording; i++) await Task.Delay(500);
            await Task.Delay(3000);
            await Step("screenshot", async () =>
            {
                var p = await ClipTools.ScreenshotAsync(settings);
                return $"{Path.GetFileName(p)} {new FileInfo(p).Length} bytes";
            });
            string? recording = null;
            await Step("recording", async () =>
            {
                controller.Recorder.StartFullRecording();
                await Task.Delay(2000);
                controller.Recorder.AddMarker();
                await Task.Delay(6000);
                recording = await controller.Recorder.StopFullRecordingAsync();
                var d = await ClipTools.DurationAsync(recording);
                return $"{Path.GetFileName(recording)} {d:0.0}s, markers {string.Join(",", ClipMarkers.Read(recording).Select(m => m.TotalSeconds.ToString("0.0")))}";
            });
            string? replay = null;
            await Step("replay", async () =>
            {
                replay = await controller.Recorder.SaveReplayAsync(TimeSpan.FromSeconds(30));
                var d = await ClipTools.DurationAsync(replay);
                return $"{Path.GetFileName(replay)} {d:0.0}s, markers {ClipMarkers.Read(replay).Count}";
            });
            controller.Recorder.Stop();
            if (replay is not null)
            {
                await Step("compress 10", async () =>
                {
                    var p = await ClipTools.CompressAsync(settings, replay, 10);
                    return $"{new FileInfo(p).Length / 1048576.0:0.00} MB";
                });
                await Step("vertical", async () =>
                {
                    var p = await ClipTools.VerticalAsync(settings, replay);
                    var (_, log) = await Ffmpeg.RunAsync($"-hide_banner -i {Ffmpeg.Q(p)}");
                    var m = System.Text.RegularExpressions.Regex.Match(log, @"(\d{3,4})x(\d{3,4})");
                    return $"{Path.GetFileName(p)} {m.Value}, subtitles model {(Rewind.Editing.Speech.Models.Any(x => x.Installed) ? "yes" : "no")}";
                });
            }
            lines.Add($"voice match: {VoiceCommand.Matches("Окей, сохрани!", "сохрани")} / {VoiceCommand.Matches("сохранение файлов", "сохрани")}");
        }
        catch (Exception ex)
        {
            lines.Add("FAILED: " + ex);
            code = 1;
        }
        controller.Recorder.Stop();
        File.WriteAllLines(Path.Combine(AppSettings.LocalDir, "selftest", "features.txt"), lines);
        return code;
    }

    private static async Task FlashAndBeepAsync()
    {
        var w = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true, ShowInTaskbar = false,
            ShowActivated = false, Left = 0, Top = 0, Width = 160, Height = 160, Background = Brushes.Black,
        };
        w.Show();
        await Task.Delay(500); // window fully composed before the measured switch
        var beep = new SignalGenerator(48000, 1) { Frequency = 1000, Gain = 0.4, Type = SignalGeneratorType.Sin }
            .Take(TimeSpan.FromMilliseconds(400));
        using var output = new WasapiOut(AudioClientShareMode.Shared, 20);
        output.Init(beep.ToWaveProvider());
        w.Background = Brushes.White;
        output.Play();
        await Task.Delay(400);
        w.Close();
        await Task.Delay(200);
    }

    /// <summary>
    /// "Rewind.exe --edittest clip.mp4 out.mp4": builds a three-fragment edit from one clip (split, reorder,
    /// muted system sound in one fragment), renders it and writes the probe of the result to edittest.txt.
    /// </summary>
    /// <summary>"--speechtest clip [fast|accurate]": recognises a clip cut in two, the second half at 1.5x; writes selftest\speech.txt.</summary>
    public static async Task<int> SpeechAsync(string clip, string modelId)
    {
        var dir = Path.Combine(AppSettings.LocalDir, "selftest");
        Directory.CreateDirectory(dir);
        var report = new List<string> { $"speechtest {DateTime.Now:O} {clip} {modelId}" };
        var code = 1;
        try
        {
            var src = await Rewind.Editing.MediaSource.PrepareAsync(clip, null, CancellationToken.None);
            var project = new Rewind.Editing.EditProject();
            var half = TimeSpan.FromSeconds(src.Duration.TotalSeconds / 2);
            project.Append(new[] { Rewind.Editing.Segment.Create(src.Path, TimeSpan.Zero, half) });
            project.Append(new[] { Rewind.Editing.Segment.Create(src.Path, half, src.Duration) with { Speed = 1.5 } });
            var sources = new Dictionary<string, Rewind.Editing.MediaSource>(StringComparer.OrdinalIgnoreCase) { [src.Path] = src };
            var model = Rewind.Editing.Speech.Models.First(m => m.Id == modelId);
            report.Add($"model installed {model.Installed}, timeline {project.Duration}");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var lines = await Rewind.Editing.Speech.TranscribeAsync(project, sources, model, "auto", null, null, CancellationToken.None);
            report.Add($"recognised in {sw.ElapsedMilliseconds} ms, {lines.Count} lines");
            report.AddRange(lines.Select(l => $"{l.Start.TotalSeconds,7:0.00} - {l.End.TotalSeconds,7:0.00}  {l.Text}"));
            code = lines.Count > 0 ? 0 : 2;
        }
        catch (Exception ex)
        {
            report.Add("FAILED: " + ex);
        }
        await File.WriteAllLinesAsync(Path.Combine(dir, "speech.txt"), report);
        return code;
    }

    /// <summary>"--edittools clip": pauses, highlights, beats, text to speech, ducked vertical export, 10 MB export.</summary>
    public static async Task<int> EditorToolsAsync(string clip)
    {
        var dir = Path.Combine(AppSettings.LocalDir, "selftest");
        Directory.CreateDirectory(dir);
        var report = new List<string> { $"edittools {DateTime.Now:O} {clip}" };
        var code = 0;
        try
        {
            var settings = AppSettings.Load();
            settings.IsTransient = true;
            var src = await Rewind.Editing.MediaSource.PrepareAsync(clip, null, CancellationToken.None);
            var sources = new Dictionary<string, Rewind.Editing.MediaSource>(StringComparer.OrdinalIgnoreCase) { [src.Path] = src };
            var whole = Rewind.Editing.Segment.Create(src.Path, TimeSpan.Zero, src.Duration);
            var parts = Rewind.Editing.AutoEdit.WithoutPauses(whole, src, Math.Pow(10, -42 / 20.0), 0.8);
            report.Add($"pauses: {(parts is null ? "none" : $"{parts.Count} parts, {parts.Sum(p => p.Length.TotalSeconds):0.0}s of {src.Duration.TotalSeconds:0.0}s")}");
            var reel = Rewind.Editing.AutoEdit.Highlights(new[] { src }, 3, 4);
            report.Add($"highlights: {string.Join(", ", reel.Select(s => $"{s.In.TotalSeconds:0.0}-{s.Out.TotalSeconds:0.0}"))}");
            var beats = await Rewind.Editing.AutoEdit.BeatsAsync(src.Path, 0, 0, Math.Min(30, src.Duration.TotalSeconds));
            report.Add($"beats: {beats.Count} {(beats.Count > 1 ? $"{60 / ((beats[^1] - beats[0]) / (beats.Count - 1)):0} bpm" : "")}");
            string? voice = null;
            try
            {
                voice = await Rewind.Editing.Tts.SpeakAsync("Проверка озвучки текста", null);
                report.Add($"tts: {Path.GetFileName(voice)} {new FileInfo(voice).Length} bytes, voices {Rewind.Editing.Tts.Voices().Count}");
            }
            catch (Exception ex) { report.Add("tts: FAILED " + ex.Message); code = 1; }

            var project = new Rewind.Editing.EditProject();
            project.Append(reel.Count > 0 ? reel : new[] { whole });
            if (voice is not null)
                project.AddOverlay(new Rewind.Editing.Overlay(Guid.NewGuid(), Rewind.Editing.OverlayKind.Audio, 0, TimeSpan.Zero, TimeSpan.FromSeconds(2))
                { AudioPath = voice, Duck = true, Title = "voice" });
            var vertical = Path.Combine(dir, "tools-vertical.mp4");
            await Rewind.Editing.TimelineExporter.ExportAsync(project, sources, vertical, false, settings, null, CancellationToken.None,
                new Rewind.Editing.ExportOptions(30, 0, Vertical: true));
            var vi = await Rewind.Utilities.ClipProbe.ProbeAsync(vertical);
            report.Add($"vertical+duck: {vi.VideoWidth}x{vi.VideoHeight}, {vi.Duration}");
            var small = Path.Combine(dir, "tools-10mb.mp4");
            await Rewind.Editing.TimelineExporter.ExportAsync(project, sources, small, false, settings, null, CancellationToken.None,
                new Rewind.Editing.ExportOptions(30, 0, MaxMb: 10));
            report.Add($"10 MB: {new FileInfo(small).Length / 1048576.0:0.00} MB");
            if (vi.VideoWidth != 1080 || vi.VideoHeight != 1920 || new FileInfo(small).Length > 10 * 1048576) code = 2;
        }
        catch (Exception ex)
        {
            report.Add("ERROR " + ex);
            code = 1;
        }
        File.WriteAllLines(Path.Combine(dir, "edittools.txt"), report);
        return code;
    }

    /// <summary>"--mixdump clip out.wav": the editor's playback sound for 70..80 s written to a file.</summary>
    public static async Task<int> MixDumpAsync(string clip, string output)
    {
        var src = await Rewind.Editing.MediaSource.PrepareAsync(clip, null, CancellationToken.None);
        var sources = new Dictionary<string, Rewind.Editing.MediaSource>(StringComparer.OrdinalIgnoreCase) { [src.Path] = src };
        var project = new Rewind.Editing.EditProject();
        project.Append(new[] { Rewind.Editing.Segment.Create(src.Path, TimeSpan.Zero, src.Duration) });
        using var engine = new Rewind.Editing.TimelineAudioEngine();
        engine.SetTimeline(project, sources);
        engine.DumpTo(output, TimeSpan.FromSeconds(70), TimeSpan.FromSeconds(10));
        return 0;
    }

    /// <summary>"--playtest clip out.wav": plays 70..76 s through the editor engine and records the speakers.</summary>
    public static async Task<int> PlayTestAsync(string clip, string output)
    {
        var src = await Rewind.Editing.MediaSource.PrepareAsync(clip, null, CancellationToken.None);
        var sources = new Dictionary<string, Rewind.Editing.MediaSource>(StringComparer.OrdinalIgnoreCase) { [src.Path] = src };
        var project = new Rewind.Editing.EditProject();
        project.Append(new[] { Rewind.Editing.Segment.Create(src.Path, TimeSpan.Zero, src.Duration) });
        using var w = new NAudio.Wave.WaveFileWriter(output, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));
        var track = new Rewind.Audio.AudioTrack(Rewind.Audio.TrackKind.Desktop);
        var gate = new object();
        track.Tap += s => { var a = s.ToArray(); lock (gate) w.WriteSamples(a, 0, a.Length); };
        using var cap = Rewind.Audio.WasapiSource.StartProcess(Environment.ProcessId, true, track);
        using var engine = new Rewind.Editing.TimelineAudioEngine();
        engine.SetTimeline(project, sources);
        engine.Seek(TimeSpan.FromSeconds(70));
        engine.Play();
        await Task.Delay(4000);
        engine.Pause();
        cap.Dispose();
        lock (gate) w.Flush();
        await Task.Delay(300);
        return 0;
    }

    public static async Task<int> EditorExportAsync(string clip, string output)
    {
        var dir = Path.Combine(AppSettings.LocalDir, "selftest");
        Directory.CreateDirectory(dir);
        var report = new List<string> { $"edittest {DateTime.Now:O} {clip}" };
        var code = 1;
        try
        {
            var settings = AppSettings.Load();
            settings.IsTransient = true;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var src = await Rewind.Editing.MediaSource.PrepareAsync(clip, null, CancellationToken.None);
            report.Add($"prepared in {sw.ElapsedMilliseconds} ms: {src.Duration}, {src.Info.VideoWidth}x{src.Info.VideoHeight}@{src.Info.FrameRate}, " +
                       $"lanes {string.Join(",", src.LaneWavs.Select(w => w is null ? "-" : "+"))}, thumbs {src.Thumbs.Count}, " +
                       $"peaks {string.Join(",", src.LanePeaks.Select(p => p?.Length ?? 0))}");
            var project = new Rewind.Editing.EditProject();
            var d = src.Duration;
            project.Append(new[] { Rewind.Editing.Segment.Create(src.Path, TimeSpan.FromSeconds(d.TotalSeconds * 0.1), TimeSpan.FromSeconds(d.TotalSeconds * 0.4)) });
            project.SplitAt(TimeSpan.FromSeconds(d.TotalSeconds * 0.1));
            project.Append(new[] { Rewind.Editing.Segment.Create(src.Path, TimeSpan.FromSeconds(d.TotalSeconds * 0.7), TimeSpan.FromSeconds(d.TotalSeconds * 0.8)) });
            project.Move(project.Segments[2].Id, 0);
            project.Replace(project.Segments[1].WithGain(Rewind.Editing.Lanes.System, 0));
            report.Add($"edit: {string.Join(" | ", project.Segments.Select(s => $"{s.In.TotalSeconds:0.000}-{s.Out.TotalSeconds:0.000}"))}, total {project.Duration}");
            sw.Restart();
            var sources = new Dictionary<string, Rewind.Editing.MediaSource>(StringComparer.OrdinalIgnoreCase) { [src.Path] = src };
            await Rewind.Editing.TimelineExporter.ExportAsync(project, sources, output, true, settings, null, CancellationToken.None);
            var info = await Rewind.Utilities.ClipProbe.ProbeAsync(output);
            report.Add($"exported in {sw.ElapsedMilliseconds} ms: {info.Duration}, {info.VideoWidth}x{info.VideoHeight}@{info.FrameRate}, " +
                       $"audio {string.Join(", ", info.AudioStreams.Select(a => a.Title))}");
            var diff = Math.Abs(((info.Duration ?? TimeSpan.Zero) - project.Duration).TotalMilliseconds);
            report.Add($"duration diff {diff:0} ms");
            code = diff < 150 && info.HasVideo && info.AudioStreams.Count >= 2 ? 0 : 2;
        }
        catch (Exception ex)
        {
            report.Add("ERROR " + ex);
        }
        File.WriteAllLines(Path.Combine(dir, "edittest.txt"), report);
        return code;
    }
}
