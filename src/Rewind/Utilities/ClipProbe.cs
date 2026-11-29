using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Rewind.Services;

namespace Rewind.Utilities;

/// <summary>One audio stream of a clip, numbered among audio streams only (ffmpeg's 0:a:N).</summary>
public sealed record ClipAudioStream(int Index, string? Title, int Channels, int SampleRate);

/// <summary>What ffmpeg reports about a clip: duration, video size and the audio streams.</summary>
public sealed record ClipInfo(TimeSpan? Duration, int VideoWidth, int VideoHeight, IReadOnlyList<ClipAudioStream> AudioStreams,
    double FrameRate = 0)
{
    public bool HasVideo => VideoWidth > 0;
}

/// <summary>
/// Reads clip metadata by parsing <c>ffmpeg -i</c> output (ffprobe is not shipped).
/// Also holds the track naming contract of Rewind clips.
/// </summary>
public static partial class ClipProbe
{
    [GeneratedRegex(@"Duration:\s*(\d+):(\d{2}):(\d{2}(?:\.\d+)?)")]
    private static partial Regex DurationRx();

    [GeneratedRegex(@"^\s*Stream #\d+:\d+(?:\[[^\]]*\])?(?:\([^)]*\))?:\s*(Video|Audio|Subtitle|Data|Attachment):\s*(.*)$")]
    private static partial Regex StreamRx();

    [GeneratedRegex(@",\s*(\d{2,5})x(\d{2,5})")]
    private static partial Regex SizeRx();

    [GeneratedRegex(@"([\d.]+)\s*fps")]
    private static partial Regex FpsRx();

    [GeneratedRegex(@"(\d+)\s*Hz")]
    private static partial Regex RateRx();

    [GeneratedRegex(@"^\s*(\w+)\s*:\s?(.*)$")]
    private static partial Regex MetaRx();

    /// <summary>Generic handler names that muxers write; they are not real track titles.</summary>
    private static readonly HashSet<string> GenericHandlers = new(StringComparer.OrdinalIgnoreCase)
    {
        "SoundHandler", "VideoHandler", "ISO Media file produced by Google Inc.", "Core Media Audio", "",
    };

    public static async Task<ClipInfo> ProbeAsync(string path, CancellationToken ct = default)
    {
        var (_, log) = await Ffmpeg.RunAsync($"-hide_banner -nostdin -i {Ffmpeg.Q(path)}", ct).ConfigureAwait(false);
        var info = Parse(log);
        if (info.Duration is null && info.AudioStreams.Count == 0 && !info.HasVideo)
            throw new InvalidDataException($"ffmpeg не распознал файл: {Path.GetFileName(path)}");
        return info;
    }

    public static ClipInfo Parse(string ffmpegLog)
    {
        TimeSpan? duration = null;
        int width = 0, height = 0;
        double fps = 0;
        var audio = new List<ClipAudioStream>();

        // Pending audio stream whose metadata block is being read.
        int curChannels = 0, curRate = 0;
        string? curTitle = null, curName = null, curHandler = null;
        var inAudio = false;

        void FlushAudio()
        {
            if (!inAudio) return;
            var title = !string.IsNullOrWhiteSpace(curTitle) ? curTitle
                : !string.IsNullOrWhiteSpace(curName) ? curName
                : curHandler is not null && !GenericHandlers.Contains(curHandler.Trim()) ? curHandler
                : null;
            audio.Add(new ClipAudioStream(audio.Count, title?.Trim(), curChannels, curRate));
            inAudio = false;
            curTitle = curName = curHandler = null;
        }

        foreach (var raw in ffmpegLog.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("Output #", StringComparison.Ordinal)) break;

            var d = DurationRx().Match(line);
            if (d.Success && duration is null)
            {
                duration = new TimeSpan(0, int.Parse(d.Groups[1].Value, CultureInfo.InvariantCulture),
                                           int.Parse(d.Groups[2].Value, CultureInfo.InvariantCulture), 0)
                           + TimeSpan.FromSeconds(double.Parse(d.Groups[3].Value, CultureInfo.InvariantCulture));
                continue;
            }

            var s = StreamRx().Match(line);
            if (s.Success)
            {
                FlushAudio();
                var kind = s.Groups[1].Value;
                var rest = s.Groups[2].Value;
                if (kind == "Video" && width == 0 && !rest.Contains("attached pic", StringComparison.Ordinal))
                {
                    var sz = SizeRx().Match(rest);
                    if (sz.Success)
                    {
                        width = int.Parse(sz.Groups[1].Value, CultureInfo.InvariantCulture);
                        height = int.Parse(sz.Groups[2].Value, CultureInfo.InvariantCulture);
                    }
                    var f = FpsRx().Match(rest);
                    if (f.Success) double.TryParse(f.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out fps);
                }
                else if (kind == "Audio")
                {
                    inAudio = true;
                    var rate = RateRx().Match(rest);
                    curRate = rate.Success ? int.Parse(rate.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                    curChannels = rest.Contains("mono", StringComparison.Ordinal) ? 1
                        : rest.Contains("stereo", StringComparison.Ordinal) ? 2
                        : rest.Contains("5.1", StringComparison.Ordinal) ? 6 : 0;
                }
                continue;
            }

            if (!inAudio) continue;
            // Metadata lines of the current stream are indented deeper than the "Stream" line.
            if (!line.StartsWith("      ", StringComparison.Ordinal)) continue;
            var m = MetaRx().Match(line);
            if (!m.Success) continue;
            var key = m.Groups[1].Value;
            var value = m.Groups[2].Value;
            if (key.Equals("title", StringComparison.OrdinalIgnoreCase)) curTitle = value;
            else if (key.Equals("name", StringComparison.OrdinalIgnoreCase)) curName = value;
            else if (key.Equals("handler_name", StringComparison.OrdinalIgnoreCase)) curHandler = value;
        }
        FlushAudio();
        return new ClipInfo(duration, width, height, audio, fps);
    }

    /// <summary>Contract names by audio index: a:0 mix, a:1 mic, a:2 voice, a:3 desktop.</summary>
    public static string DefaultTrackName(int audioIndex, int audioCount, string? voiceApp = null)
    {
        if (audioCount <= 1) return "Звук";
        return audioIndex switch
        {
            0 => Rewind.Audio.TrackNames.Mix,
            1 => Rewind.Audio.TrackNames.Microphone,
            2 => Rewind.Audio.TrackNames.VoiceChatOf(voiceApp),
            3 => Rewind.Audio.TrackNames.System,
            _ => $"Дорожка {audioIndex + 1}",
        };
    }

    public static string TrackName(ClipAudioStream s, int audioCount, string? voiceApp = null) =>
        !string.IsNullOrWhiteSpace(s.Title) ? ModernizeTitle(s.Title!) : DefaultTrackName(s.Index, audioCount, voiceApp);

    /// <summary>Clips saved by the first build carry older track titles; show them with the current wording.</summary>
    private static string ModernizeTitle(string title) => title switch
    {
        "Всё вместе" => Rewind.Audio.TrackNames.Mix,
        "Мой микрофон" => Rewind.Audio.TrackNames.Microphone,
        "Звук компьютера" => Rewind.Audio.TrackNames.System,
        "Друг" => Rewind.Audio.TrackNames.VoiceChat,
        _ when title.StartsWith("Друг (", StringComparison.Ordinal) && title.EndsWith(')') =>
            Rewind.Audio.TrackNames.VoiceChatOf(title[6..^1]),
        _ => title,
    };

    /// <summary>
    /// Audio indices the player and exporter treat as separate, individually adjustable tracks:
    /// a:1..a:N when the clip has the mix plus separate tracks, otherwise just a:0.
    /// </summary>
    public static IReadOnlyList<int> SeparateTrackIndices(int audioCount) =>
        audioCount switch
        {
            <= 0 => Array.Empty<int>(),
            1 => new[] { 0 },
            _ => Enumerable.Range(1, audioCount - 1).ToArray(),
        };
}
