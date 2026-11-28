using Microsoft.Win32;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Rewind.Services;

/// <summary>HKCU Run entry for starting with Windows.</summary>
public static class Autostart
{
    private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "Rewind";

    public static void Set(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null) return;
            if (enable && Environment.ProcessPath is { } exe)
                key.SetValue(Name, $"\"{exe}\" --minimized");
            else
                key.DeleteValue(Name, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Autostart: {ex.Message}");
        }
    }
}

/// <summary>Short two-tone confirmation sound, synthesised so no audio files ship with the app.</summary>
public static class Chime
{
    public static void Play()
    {
        try
        {
            var a = new SignalGenerator(48000, 1) { Frequency = 880, Gain = 0.12, Type = SignalGeneratorType.Sin }
                .Take(TimeSpan.FromMilliseconds(70));
            var b = new SignalGenerator(48000, 1) { Frequency = 1320, Gain = 0.12, Type = SignalGeneratorType.Sin }
                .Take(TimeSpan.FromMilliseconds(110));
            var seq = new ConcatenatingSampleProvider([a, b]);
            var output = new NAudio.Wave.WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, 80);
            output.PlaybackStopped += (_, _) => output.Dispose();
            output.Init(seq.ToWaveProvider());
            output.Play();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Chime: {ex.Message}");
        }
    }
}
