using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media.SpeechSynthesis;

namespace Rewind.Editing;

/// <summary>Text to speech with the voices built into Windows: works offline, the result is a WAV file.</summary>
public static class Tts
{
    public static IReadOnlyList<(string Id, string Name)> Voices()
    {
        try
        {
            return SpeechSynthesizer.AllVoices
                .OrderByDescending(v => v.Language.StartsWith("ru", StringComparison.OrdinalIgnoreCase))
                .Select(v => (v.Id, $"{v.DisplayName} ({v.Language})"))
                .ToList();
        }
        catch (Exception ex)
        {
            Services.Logger.Warn($"TTS voices: {ex.Message}");
            return [];
        }
    }

    /// <summary>Speaks <paramref name="text"/> into a new WAV file in the editor's audio folder and returns its path.</summary>
    public static async Task<string> SpeakAsync(string text, string? voiceId, double rate = 1)
    {
        using var synth = new SpeechSynthesizer();
        var voice = SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Id == voiceId)
                    ?? SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.StartsWith("ru", StringComparison.OrdinalIgnoreCase))
                    ?? SpeechSynthesizer.DefaultVoice;
        synth.Voice = voice;
        synth.Options.SpeakingRate = Math.Clamp(rate, 0.5, 2);
        using var stream = await synth.SynthesizeTextToStreamAsync(text);
        var dir = Path.Combine(Services.AppSettings.LocalDir, "editor", "audio");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"voice-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.wav");
        await using (var file = File.Create(path))
        await using (var input = stream.AsStreamForRead())
            await input.CopyToAsync(file);
        return path;
    }
}
