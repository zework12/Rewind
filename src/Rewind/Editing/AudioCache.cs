using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Rewind.Services;

namespace Rewind.Editing;

/// <summary>
/// Sound prepared ahead of playback with ffmpeg: decoded music and sound files, built-in sound effects, and pieces
/// with speed, voice pitch, noise reduction or loudness normalisation applied. The exporter applies the very same
/// filter chain (<see cref="Chain"/>), so the preview sounds like the saved video. Until a file is ready its piece
/// plays silent.
/// </summary>
public static class AudioCache
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly HashSet<string> Running = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Slots = new(2);

    public static readonly string Root = Path.Combine(AppSettings.LocalDir, "editor", "audio");

    private static string Hash(string s) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();

    private static string F(double v) => v.ToString("0.######", Inv);

    /// <summary>atempo accepts 0.5..2 per stage in older builds; chain stages for anything outside.</summary>
    public static string Atempo(double speed)
    {
        var parts = new List<string>();
        var s = speed;
        while (s > 2.0001) { parts.Add("atempo=2"); s /= 2; }
        while (s < 0.4999) { parts.Add("atempo=0.5"); s /= 0.5; }
        if (Math.Abs(s - 1) > 0.0001) parts.Add("atempo=" + F(s));
        return string.Join(",", parts);
    }

    /// <summary>Whether <see cref="Chain"/> changes anything.</summary>
    public static bool Needed(double speed, SoundFx fx) => Math.Abs(speed - 1) > 0.001 || !fx.IsNeutral;

    /// <summary>ffmpeg audio filters for a 48 kHz stream: noise reduction, pitch, speed, loudness. Empty when none.</summary>
    public static string Chain(double speed, SoundFx fx)
    {
        var parts = new List<string>();
        if (fx.Denoise) parts.Add("afftdn=nf=-25:tn=1");
        if (fx.Pitch != 0)
        {
            var k = Math.Pow(2, fx.Pitch / 12);
            parts.Add($"asetrate={F(48000 * k)},aresample=48000");
            var back = Atempo(1 / k);
            if (back.Length > 0) parts.Add(back);
        }
        if (Math.Abs(speed - 1) > 0.001)
        {
            if (fx.KeepPitch)
            {
                var t = Atempo(speed);
                if (t.Length > 0) parts.Add(t);
            }
            else parts.Add($"asetrate={F(48000 * speed)},aresample=48000");
        }
        if (fx.Normalize) parts.Add("loudnorm=I=-16:TP=-1.5:LRA=11,aresample=48000");
        return string.Join(",", parts);
    }

    /// <summary>
    /// Piece [<paramref name="start"/>, +<paramref name="duration"/>) of a 48 kHz WAV with the chain applied,
    /// or null while it is being made (<paramref name="ready"/> fires when it is).
    /// </summary>
    public static string? Processed(string wav, TimeSpan start, TimeSpan duration, double speed, SoundFx fx, Action? ready)
    {
        var key = Hash(FormattableString.Invariant($"{wav}|{start.Ticks}|{duration.Ticks}|{speed:0.####}|{fx.Pitch}|{fx.Denoise}|{fx.Normalize}|{fx.KeepPitch}"));
        var path = Path.Combine(Root, $"fx-{key}.wav");
        if (File.Exists(path)) return path;
        var args = $"-hide_banner -nostdin -y -loglevel error -ss {F(start.TotalSeconds)} -t {F(duration.TotalSeconds)} " +
                   $"-i {Ffmpeg.Q(wav)} -af {Chain(speed, fx)} -c:a pcm_s16le -ar 48000 -ac 2 -f wav";
        Start(path, args, ready);
        return null;
    }

    /// <summary>One audio stream of any media file decoded to a 48 kHz stereo WAV, or null while it is being made.</summary>
    public static string? Decoded(string file, int stream, Action? ready)
    {
        if (!File.Exists(file)) return null;
        var info = new FileInfo(file);
        var key = Hash($"{info.FullName.ToUpperInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{stream}");
        var path = Path.Combine(Root, $"src-{key}.wav");
        if (File.Exists(path)) return path;
        var args = $"-hide_banner -nostdin -y -loglevel error -i {Ffmpeg.Q(file)} -map 0:a:{stream} -vn " +
                   "-c:a pcm_s16le -ar 48000 -ac 2 -f wav";
        Start(path, args, ready);
        return null;
    }

    private static void Start(string path, string argsWithoutOutput, Action? ready)
    {
        lock (Running)
        {
            if (!Running.Add(path)) return;
        }
        _ = RenderAsync(path, argsWithoutOutput, ready);
    }

    private static async Task RenderAsync(string path, string args, Action? ready)
    {
        await Slots.WaitAsync().ConfigureAwait(false);
        var part = path + ".part.wav";
        try
        {
            Directory.CreateDirectory(Root);
            var (code, log) = await Ffmpeg.RunAsync($"{args} {Ffmpeg.Q(part)}", CancellationToken.None).ConfigureAwait(false);
            if (code == 0 && File.Exists(part))
            {
                File.Move(part, path, overwrite: true);
                ready?.Invoke();
            }
            else Logger.Warn($"Editor audio render failed ({code}): {log.Trim()}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            Logger.Warn($"Editor audio render failed: {ex.Message}");
        }
        finally
        {
            Slots.Release();
            lock (Running) Running.Remove(path);
        }
    }

    // ---------------------------------------------------------------- built-in sound effects

    /// <summary>Sound effects synthesised by ffmpeg on first use (no third-party recordings).</summary>
    public static readonly (string Id, string Name, double Seconds, string Source)[] Effects =
    {
        ("whoosh", "Взмах", 0.7, "anoisesrc=color=pink:amplitude=0.6:d=0.7,highpass=f=300,lowpass=f=3000,afade=t=in:d=0.3,afade=t=out:st=0.3:d=0.4"),
        ("pop", "Хлопок", 0.25, "aevalsrc='0.8*sin(2*PI*(400+1600*exp(-30*t))*t)*exp(-18*t)':d=0.25"),
        ("click", "Щелчок", 0.08, "aevalsrc='0.9*sin(2*PI*2200*t)*exp(-90*t)':d=0.08"),
        ("ding", "Колокольчик", 1.5, "aevalsrc='0.5*(sin(2*PI*1760*t)+0.4*sin(2*PI*3520*t))*exp(-3*t)':d=1.5"),
        ("beep", "Цензура", 0.6, "sine=f=1000:d=0.6,volume=0.5,afade=t=in:d=0.01,afade=t=out:st=0.58:d=0.02"),
        ("boom", "Удар", 1.0, "aevalsrc='0.9*sin(2*PI*(45+80*exp(-8*t))*t)*exp(-4*t)':d=1"),
        ("rise", "Нарастание", 2.0, "aevalsrc='0.35*sin(2*PI*(200*t+300*t*t))*min(1,t*2)':d=2,afade=t=out:st=1.9:d=0.1"),
        ("tick", "Тиканье", 2.0, "aevalsrc='0.8*sin(2*PI*3000*t)*exp(-120*mod(t,0.5))':d=2"),
        ("fail", "Провал", 1.6, "aevalsrc='0.4*sin(2*PI*(if(lt(t,0.4),392,if(lt(t,0.8),370,if(lt(t,1.2),349,330))))*t)*(1-0.6*mod(t,0.4)/0.4)':d=1.6"),
        ("win", "Успех", 1.0, "aevalsrc='0.35*sin(2*PI*(if(lt(t,0.15),523,if(lt(t,0.3),659,if(lt(t,0.45),784,1047))))*t)*exp(-1.2*max(0,t-0.45))':d=1"),
    };

    /// <summary>Path of a built-in sound effect, generating it once.</summary>
    public static async Task<string?> EffectAsync(string id)
    {
        var fx = Effects.FirstOrDefault(e => e.Id == id);
        if (fx.Id is null) return null;
        var path = Path.Combine(Root, $"sfx-{id}-v1.wav");
        if (File.Exists(path)) return path;
        Directory.CreateDirectory(Root);
        var (code, log) = await Ffmpeg.RunAsync(
            $"-hide_banner -nostdin -y -loglevel error -f lavfi -i \"{fx.Source}\" -ac 2 -ar 48000 -c:a pcm_s16le {Ffmpeg.Q(path)}",
            CancellationToken.None);
        if (code == 0 && File.Exists(path)) return path;
        Logger.Warn($"Sound effect '{id}' not generated ({code}): {log.Trim()}");
        return null;
    }
}
