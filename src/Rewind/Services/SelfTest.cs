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
    public static async Task<int> RunAsync(int seconds, bool sync = false)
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
