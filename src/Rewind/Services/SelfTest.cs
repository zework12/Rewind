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
            // Our own beep is excluded from the desktop track, so capture it as the "friend" app instead (track a:2).
            settings.FriendEnabled = true;
            settings.FriendApp = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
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
}
