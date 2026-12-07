using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rewind.Services;

namespace Rewind.Editing;

/// <summary>
/// Renders the edit to one MP4 with ffmpeg. Every clip is cut frame-accurately, graded with the same lookup table as
/// the preview, placed and animated on a black frame, then the clips are joined with xfade transitions or plain cuts.
/// Effects follow on the joined picture, text and stickers (rendered by WPF to PNG, exactly as previewed) on top.
/// The three sound lanes are mixed into the main track and optionally written as separate tracks.
/// </summary>
/// <summary>Output frame rate (0 = the recording rate) and height (0 = the first clip's own).</summary>
/// <param name="Vertical">9:16 frame (1080×1920) with the picture over a blurred copy of itself.</param>
/// <param name="MaxMb">File size limit in megabytes (messengers); 0 = quality-based.</param>
public sealed record ExportOptions(int Fps = 0, int Height = 0, bool Vertical = false, int MaxMb = 0);

public static class TimelineExporter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static async Task ExportAsync(EditProject project, IReadOnlyDictionary<string, MediaSource> sources,
        string output, bool keepSeparate, AppSettings settings, IProgress<double>? progress, CancellationToken ct,
        ExportOptions? options = null)
    {
        options ??= new ExportOptions();
        var segs = project.Segments.Where(s => sources.ContainsKey(s.Source)).ToList();
        if (segs.Count == 0) throw new InvalidOperationException("На ленте нет фрагментов.");
        if (segs.Count != project.Segments.Count) throw new InvalidOperationException("Не все клипы монтажа подготовлены.");
        if (sources.Values.Any(s => string.Equals(s.Path, Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Нельзя сохранить поверх клипа, который используется в монтаже.");

        var first = segs.Select(s => sources[s.Source]).FirstOrDefault(s => s.Info.HasVideo)?.Info;
        var w = Even(first?.VideoWidth ?? 1920);
        var h = Even(first?.VideoHeight ?? 1080);
        // A size limit leaves fewer bits per frame: a smaller frame keeps the picture clean.
        var limitKbps = options.MaxMb > 0
            ? (int)(options.MaxMb * 8192.0 * 0.9 / Math.Max(1, project.Duration.TotalSeconds)) - 192
            : 0;
        if (options.MaxMb > 0 && limitKbps < 150) throw new InvalidOperationException($"Видео слишком длинное для {options.MaxMb} МБ: сократите его.");
        if (limitKbps > 0 && options.Height == 0)
            options = options with { Height = limitKbps switch { < 700 => 480, < 1800 => 720, _ => 1080 } };
        if (options.Height > 0 && options.Height < h)
        {
            w = Even((int)Math.Round(w * (double)options.Height / h));
            h = Even(options.Height);
        }
        // Rewind clips have a variable frame rate (a still screen averages a few fps), so use the recording rate.
        var fps = Math.Clamp(options.Fps > 0 ? options.Fps : settings.Fps, 24, 120);

        var encoder = settings.Encoder != VideoEncoder.Auto ? settings.Encoder : settings.ProbedEncoder ?? VideoEncoder.Cpu;
        var work = Path.Combine(AppSettings.LocalDir, "editor", $"export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);

        try
        {
            // Pictures and lookup tables are made here, on the UI thread, before any await.
            var (inputs, graph, maps) = new Builder(project, sources, w, h, fps, keepSeparate, work).Build();
            var outW = w;
            var outH = h;
            if (options.Vertical)
            {
                graph = graph.Replace("format=yuv420p[vout];", "format=yuv420p[vflat];");
                graph += ";\n[vflat]split[vva][vvb];" +
                         "[vva]scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920,boxblur=24:2,eq=brightness=-0.08[vvbg];" +
                         "[vvb]scale=1080:-2:flags=lanczos[vvfg];" +
                         "[vvbg][vvfg]overlay=(W-w)/2:(H-h)/2,format=yuv420p[vout]";
                outW = 1080;
                outH = 1920;
            }
            var script = Path.Combine(work, "graph.filter");
            await File.WriteAllTextAsync(script, graph, new UTF8Encoding(false), ct).ConfigureAwait(false);
            var total = project.Duration;

            while (true)
            {
                var args = $"-hide_banner -nostdin -y -nostats -loglevel error -progress pipe:2 {inputs}" +
                           $"-/filter_complex {Ffmpeg.Q(script)} {maps}{(limitKbps > 0 ? SizedCodec(limitKbps, fps) : VideoCodec(encoder, fps, outW, outH))} " +
                           $"-c:a aac -b:a 192k -ar 48000 -movflags +faststart {Ffmpeg.Q(output)}";
                Logger.Info($"Editor export ({encoder}, {segs.Count} segments, {project.Overlays.Count} overlays, {w}x{h}@{fps}): ffmpeg {args}");
                var (code, log) = await Run(args, total, progress, ct).ConfigureAwait(false);
                if (code == 0 && File.Exists(output) && new FileInfo(output).Length > 0) break;

                TryDelete(output);
                if (encoder != VideoEncoder.Cpu)
                {
                    Logger.Warn($"Editor export with {encoder} failed ({code}), retrying on the processor: {Tail(log)}");
                    encoder = VideoEncoder.Cpu;
                    progress?.Report(0);
                    continue;
                }
                Logger.Error($"Editor export failed ({code}): {Tail(log)}\n--- graph ---\n{graph}");
                throw new IOException($"ffmpeg завершился с ошибкой ({code}). {Tail(log)}".Trim());
            }
            progress?.Report(1);
            Logger.Info($"Editor export done: {output}");
        }
        catch (OperationCanceledException)
        {
            TryDelete(output);
            throw;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Warn($"Export work folder left: {ex.Message}"); }
        }
    }

    private static int Even(int v) => Math.Max(2, v - v % 2);

    private static string S(TimeSpan t) => S(t.TotalSeconds);
    private static string S(double t) => Math.Max(0, t).ToString("0.000###", Inv);
    private static string F(double v) => v.ToString("0.######", Inv);

    /// <summary>Path for a filter option, quoted so drive colons and spaces survive.</summary>
    private static string P(string path) => "'" + path.Replace('\\', '/').Replace("'", "").Replace(":", "\\:") + "'";

    private sealed class Builder
    {
        private readonly EditProject _project;
        private readonly IReadOnlyDictionary<string, MediaSource> _sources;
        private readonly int _w;
        private readonly int _h;
        private readonly double _fps;
        private readonly bool _keepSeparate;
        private readonly string _work;
        private readonly StringBuilder _inputs = new();
        private readonly StringBuilder _g = new();
        private int _inputCount;
        private int _label;

        public Builder(EditProject project, IReadOnlyDictionary<string, MediaSource> sources, int w, int h, double fps,
            bool keepSeparate, string work)
        {
            _project = project;
            _sources = sources;
            _w = w;
            _h = h;
            _fps = fps;
            _keepSeparate = keepSeparate;
            _work = work;
        }

        private string Fps => _fps.ToString("0.###", Inv);
        private string Next(string prefix) => $"{prefix}{_label++}";

        private int Input(string args)
        {
            _inputs.Append(args).Append(' ');
            return _inputCount++;
        }

        public (string Inputs, string Graph, string Maps) Build()
        {
            var segs = _project.Segments;
            var lanePresent = new bool[Lanes.Count];
            var laneParts = Enumerable.Range(0, Lanes.Count).Select(_ => new List<string>()).ToArray();

            // ---- clips
            string? video = null;
            double videoLen = 0;
            for (var k = 0; k < segs.Count; k++)
            {
                var s = segs[k];
                var src = _sources[s.Source];
                var len = s.Length.TotalSeconds;
                var dIn = _project.TransitionAt(k).TotalSeconds;
                var dOut = k + 1 < segs.Count ? _project.TransitionAt(k + 1).TotalSeconds : 0;
                var hb = dIn / 2;
                var ha = dOut / 2;
                var srcStart = s.In.TotalSeconds - hb * s.Speed;
                var padStart = 0.0;
                if (srcStart < 0)
                {
                    padStart = -srcStart / s.Speed;
                    srcStart = 0;
                }
                var srcDur = s.IsFreeze ? 0.5 : (len + hb + ha) * s.Speed + 0.05;
                if (s.IsFreeze)
                {
                    srcStart = s.In.TotalSeconds;
                    padStart = 0;
                }
                var input = Input($"-ss {S(srcStart)} -t {S(srcDur)} -i {Ffmpeg.Q(src.Path)}");
                var clip = ClipVideo(k, s, src, input, hb, padStart, len + hb + ha);

                if (video is null)
                {
                    video = clip;
                    videoLen = len + ha;
                }
                else if (dIn > 0)
                {
                    var outLabel = Next("j");
                    _g.Append($"[{video}][{clip}]xfade={XfadeKind(s.Look.Transition)}:duration={S(dIn)}:offset={S(videoLen - dIn)}[{outLabel}];\n");
                    video = outLabel;
                    videoLen = videoLen - dIn + (hb + len + ha);
                }
                else
                {
                    var outLabel = Next("j");
                    _g.Append($"[{video}][{clip}]concat=n=2:v=1:a=0[{outLabel}];\n");
                    video = outLabel;
                    videoLen += len + ha;
                }

                // sound of this clip (no transition handles: cuts stay where they are)
                var offset = s.In.TotalSeconds - srcStart;
                for (var lane = 0; lane < Lanes.Count; lane++)
                {
                    var stream = Lanes.StreamFor(lane, src.Info.AudioStreams.Count);
                    var label = Next("a");
                    if (stream >= 0 && !s.IsFreeze && !s.Disabled)
                    {
                        lanePresent[lane] = true;
                        var gain = _project.EffectiveGain(s, lane).ToString("0.###", Inv);
                        var fadeIn = Math.Max(0.004, Math.Min(s.FadeIn, len / 2));
                        var fadeOut = Math.Max(0.004, Math.Min(s.FadeOut, len / 2));
                        var chainFx = AudioCache.Chain(s.Speed, s.Sound);
                        var tempo = chainFx.Length > 0 ? chainFx + "," : "";
                        _g.Append($"[{input}:a:{stream}]aresample=48000,aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo," +
                                  $"atrim=start={S(offset)}:duration={S(s.SourceLength)},asetpts=PTS-STARTPTS,{tempo}" +
                                  $"apad,atrim=duration={S(len)},volume={gain}," +
                                  $"afade=t=in:d={S(fadeIn)},afade=t=out:st={S(len - fadeOut)}:d={S(fadeOut)}[{label}];\n");
                    }
                    else
                    {
                        _g.Append($"anullsrc=r=48000:cl=stereo,atrim=duration={S(len)},aformat=sample_fmts=fltp[{label}];\n");
                    }
                    laneParts[lane].Add(label);
                }
            }

            // Overlays may run past the last clip: extend with black and silence.
            var total = _project.Duration.TotalSeconds;
            var tail = Math.Max(0, total - videoLen);
            var v = video!;
            if (tail > 0.001)
            {
                var label = Next("v");
                _g.Append($"[{v}]tpad=stop_mode=add:stop_duration={S(tail)}:color=black[{label}];\n");
                v = label;
            }

            v = Effects(v, total);
            v = Overlays(v);
            // Standard TV range, like the recordings themselves (colour lookups may switch the stream to full range).
            _g.Append($"[{v}]scale=out_range=tv,format=yuv420p[vout];\n");

            // ---- sound lanes
            for (var lane = 0; lane < Lanes.Count; lane++)
            {
                var parts = laneParts[lane];
                foreach (var p in parts) _g.Append($"[{p}]");
                _g.Append($"concat=n={parts.Count}:v=0:a=1,apad=whole_dur={S(total)}[l{lane}];\n");
            }
            var separate = _keepSeparate ? Enumerable.Range(0, Lanes.Count).Where(l => lanePresent[l]).ToList() : new List<int>();
            for (var lane = 0; lane < Lanes.Count; lane++)
                _g.Append(separate.Contains(lane) ? $"[l{lane}]asplit=2[m{lane}][o{lane}];\n" : $"[l{lane}]anull[m{lane}];\n");
            var music = Music(total);
            var laneOut = Enumerable.Range(0, Lanes.Count).Select(l => $"m{l}").ToList();
            var ducked = music.Where(m => m.Duck).ToList();
            if (ducked.Count > 0)
            {
                // Speech (microphone + voice chat) drives a compressor on the music: it dips while someone talks.
                _g.Append($"[m{Lanes.Microphone}]asplit=2[dk{Lanes.Microphone}][sc{Lanes.Microphone}];\n");
                _g.Append($"[m{Lanes.VoiceChat}]asplit=2[dk{Lanes.VoiceChat}][sc{Lanes.VoiceChat}];\n");
                laneOut[Lanes.Microphone] = $"dk{Lanes.Microphone}";
                laneOut[Lanes.VoiceChat] = $"dk{Lanes.VoiceChat}";
                _g.Append($"[sc{Lanes.Microphone}][sc{Lanes.VoiceChat}]amix=inputs=2:normalize=0");
                _g.Append(ducked.Count > 1 ? $",asplit={ducked.Count}" : "");
                for (var i = 0; i < ducked.Count; i++) _g.Append($"[side{i}]");
                _g.Append(";\n");
                for (var i = 0; i < ducked.Count; i++)
                    _g.Append($"[{ducked[i].Label}][side{i}]sidechaincompress=threshold=0.02:ratio=8:attack=30:release=450:makeup=1[{ducked[i].Label}d];\n");
            }
            foreach (var l in laneOut) _g.Append($"[{l}]");
            foreach (var m in music) _g.Append(m.Duck ? $"[{m.Label}d]" : $"[{m.Label}]");
            _g.Append($"amix=inputs={Lanes.Count + music.Count}:normalize=0:dropout_transition=0,alimiter=limit=0.97:attack=5:release=50:level=0[mix]");

            var maps = new StringBuilder("-map [vout] -map [mix] ");
            maps.Append($"-metadata:s:a:0 title={Ffmpeg.Q(Rewind.Audio.TrackNames.Mix)} -disposition:a:0 default ");
            var outIndex = 1;
            foreach (var lane in separate)
            {
                maps.Append($"-map [o{lane}] -metadata:s:a:{outIndex} title={Ffmpeg.Q(Lanes.Names[lane])} -disposition:a:{outIndex} 0 ");
                outIndex++;
            }
            maps.Append($"-t {S(total)} -map_metadata -1 -map_chapters -1 ");
            return (_inputs.ToString(), _g.ToString(), maps.ToString());
        }

        /// <summary>One clip as a frame-sized stream: graded, placed, animated, with transition handles.</summary>
        private string ClipVideo(int k, Segment s, MediaSource src, int input, double hb, double padStart, double total)
        {
            var bg = Next("bg");
            var outLabel = Next("c");
            _g.Append($"color=c=black:s={_w}x{_h}:r={Fps}:d={S(total)},format=yuv420p[{bg}];\n");
            if (!src.Info.HasVideo || s.Disabled)
            {
                _g.Append($"[{bg}]setsar=1,settb=AVTB[{outLabel}];\n");
                return outLabel;
            }

            var look = s.Look;
            var len = s.Length.TotalSeconds;
            var chain = new StringBuilder(s.IsFreeze
                ? $"[{input}:v:0]trim=end_frame=1,setpts=PTS-STARTPTS,fps={Fps},tpad=stop_mode=clone:stop_duration={S(total + 1)},"
                : $"[{input}:v:0]setpts=(PTS-STARTPTS)/{F(s.Speed)},fps={Fps},");
            if (padStart > 0.0005) chain.Append($"tpad=start_mode=clone:start_duration={S(padStart)},");
            // Fit into the frame like the preview's Stretch=Uniform.
            var k1 = Math.Min((double)_w / src.Info.VideoWidth, (double)_h / src.Info.VideoHeight);
            var fw = Even((int)Math.Round(src.Info.VideoWidth * k1));
            var fh = Even((int)Math.Round(src.Info.VideoHeight * k1));
            chain.Append($"scale={fw}:{fh}:flags=bicubic,setsar=1,");

            var color = look.Color;
            if (!color.IsNeutral)
            {
                var cube = Path.Combine(_work, $"grade{k}.cube");
                ColorGrade.WriteCube(color, cube);
                chain.Append($"format=rgb24,lut3d=file={P(cube)}:interp=trilinear,");
            }
            chain.Append("format=yuva420p,");
            var vignette = ColorGrade.Vignette(color);
            string? mask = null;
            if (vignette > 0.001)
            {
                mask = Path.Combine(_work, $"vignette{k}.png");
                WriteVignette(mask, fw, fh, vignette);
            }
            var cl = Next("cl");
            _g.Append(chain.ToString().TrimEnd(',')).Append($"[{cl}];\n");
            if (mask is not null)
            {
                var mi = Input($"-loop 1 -framerate {Fps} -i {Ffmpeg.Q(mask)}");
                var vl = Next("cl");
                _g.Append($"[{cl}][{mi}:v]overlay=format=auto:shortest=1,format=yuva420p[{vl}];\n");
                cl = vl;
            }
            if (look.HasShape)
            {
                // Crop and mask: the same picture as the preview's opacity mask becomes the clip's alpha.
                var shape = Path.Combine(_work, $"mask{k}.png");
                MaskImage.WriteGray(look, fw, fh, shape);
                var si = Input($"-loop 1 -framerate {Fps} -t {S(total + 1)} -i {Ffmpeg.Q(shape)}");
                var mk = Next("mk");
                var ml = Next("cl");
                _g.Append($"[{si}:v]format=gray[{mk}];\n[{cl}][{mk}]alphamerge,format=yuva420p[{ml}];\n");
                cl = ml;
            }

            var t = $"(t-{S(hb)})";
            var (ai, ao) = Motion.Fit(look.AnimIn, look.AnimInSec, look.AnimOut, look.AnimOutSec, len);
            var (scale, dx, dy, rot) = Motion.InOutExpr(t, look.AnimIn, ai, look.AnimOut, ao, len, 1.0);
            var combo = Motion.ComboExpr(look.Combo, $"clip({t},0,{S(len)})");
            scale = Motion.Join(scale, combo.Scale, "*", "1");
            dx = Motion.Join(dx, combo.Dx, "+", "0");
            dy = Motion.Join(dy, combo.Dy, "+", "0");
            rot = Motion.Join(rot, combo.Rot, "+", "0");
            var keys = look.Keys;
            // Keyframed properties become expressions of the clip's local time; fixed ones stay numbers.
            string Base(Func<Keyframe, double> pick, double fixedValue, string time) => keys.Count == 0
                ? F(fixedValue)
                : Keys.Varies(keys, pick) ? Keys.Expr(keys, pick, time) : F(pick(keys[0]));
            var baseScale = Base(k => k.Scale, look.Scale, t);
            var baseRot = Base(k => k.Rotation, look.Rotation, t);
            var baseX = Base(k => k.X, look.X, t);
            var baseY = Base(k => k.Y, look.Y, t);
            var post = new StringBuilder();
            if (look.FlipH) post.Append("hflip,");
            if (baseRot != "0" || rot != "0")
                post.Append($"rotate=a='(({baseRot})+({rot}))*PI/180':ow='hypot(iw,ih)':oh=ow:c=black@0,");
            if (baseScale != "1" || scale != "1")
            {
                post.Append(scale == "1" && !baseScale.Contains('t')
                    ? $"scale=w='trunc(iw*{baseScale}/2)*2':h=-2,"
                    : $"scale=w='max(2,trunc(iw*({baseScale})*{scale}/2)*2)':h=-2:eval=frame,");
            }
            var (rin, rout) = Motion.FadeRamps(look.AnimIn, ai, look.AnimOut, ao);
            if (rin > 0) post.Append($"fade=t=in:st={S(hb)}:d={S(rin)}:alpha=1,");
            if (rout > 0) post.Append($"fade=t=out:st={S(hb + len - rout)}:d={S(rout)}:alpha=1,");
            if (keys.Count > 0 && Keys.Varies(keys, k => k.Opacity))
                post.Append($"geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)':a='alpha(X,Y)*clip({Keys.Expr(keys, k => k.Opacity, $"(T-{S(hb)})")},0,1)',");
            else
            {
                var op = keys.Count > 0 ? keys[0].Opacity : look.Opacity;
                if (op < 0.999) post.Append($"colorchannelmixer=aa={F(Math.Clamp(op, 0, 1))},");
            }
            post.Append($"tpad=stop_mode=clone:stop_duration=3,trim=duration={S(total)},setpts=PTS-STARTPTS");
            var placed = Next("cl");
            _g.Append($"[{cl}]{post}[{placed}];\n");

            var x = $"(W-w)/2+(({baseX})+{dx})*W";
            var y = $"(H-h)/2+(({baseY})+{dy})*H";
            _g.Append($"[{bg}][{placed}]overlay=x='{x}':y='{y}':eval=frame:format=auto,format=yuv420p,setsar=1,settb=AVTB,fps={Fps}[{outLabel}];\n");
            return outLabel;
        }

        /// <summary>Music, sound effects and voice-overs: each delayed to its place on the timeline.</summary>
        private List<(string Label, bool Duck)> Music(double total)
        {
            var labels = new List<(string Label, bool Duck)>();
            foreach (var o in _project.Overlays.Where(o => o.IsAudio && !o.Disabled && File.Exists(o.AudioPath)))
            {
                var len = o.Length.TotalSeconds;
                var input = Input($"-ss {S(o.AudioOffset)} -t {S(len + 0.05)} -i {Ffmpeg.Q(o.AudioPath)}");
                var fx = AudioCache.Chain(1, o.Sound);
                var fadeIn = Math.Max(0.004, Math.Min(o.FadeIn, len / 2));
                var fadeOut = Math.Max(0.004, Math.Min(o.FadeOut, len / 2));
                var delay = (long)Math.Round(o.Start.TotalMilliseconds);
                var label = Next("mu");
                _g.Append($"[{input}:a:{o.AudioStream}]aresample=48000,aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo," +
                          (fx.Length > 0 ? fx + "," : "") +
                          $"apad,atrim=duration={S(len)},volume={F(Math.Clamp(o.Volume, 0, 2))}," +
                          $"afade=t=in:d={S(fadeIn)},afade=t=out:st={S(len - fadeOut)}:d={S(fadeOut)}," +
                          $"adelay={delay}:all=1,apad=whole_dur={S(total)},atrim=duration={S(total)}[{label}];\n");
                labels.Add((label, o.Duck));
            }
            return labels;
        }

        /// <summary>Darkened-corners mask matching the preview shader: black with alpha 1 − v.</summary>
        private static void WriteVignette(string path, int w, int h, double strength)
        {
            var px = new byte[w * h * 4];
            var aspect = (double)w / h;
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var dx = ((x + 0.5) / w - 0.5) * aspect;
                var dy = (y + 0.5) / h - 0.5;
                var v = Math.Clamp(1 - strength * 1.6 * (dx * dx + dy * dy), 0, 1);
                px[(y * w + x) * 4 + 3] = (byte)Math.Round((1 - v) * 255);
            }
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(path);
            enc.Save(fs);
        }

        private string Effects(string v, double total)
        {
            foreach (var o in _project.Overlays.Where(o => o.Kind == OverlayKind.Effect && !o.Disabled).OrderBy(o => o.Start))
            {
                var a = o.Start.TotalSeconds;
                var b = Math.Min(total, o.End.TotalSeconds);
                if (b - a < 0.01) continue;
                var en = $"enable='between(t,{S(a)},{S(b)})'";
                var k = Math.Clamp(o.Intensity, 0, 1);
                var lt = $"(t-{S(a)})";
                var outLabel = Next("e");
                switch (o.Effect)
                {
                    case "blur":
                        _g.Append($"[{v}]gblur=sigma={F(Math.Max(0.5, k * 40 * _h / 1080.0 / 2.2))}:{en}[{outLabel}];\n");
                        break;
                    case "rgb":
                        var px = (int)Math.Round(k * 0.012 * _w);
                        _g.Append($"[{v}]rgbashift=rh={-px}:bh={px}:edge=smear:{en}[{outLabel}];\n");
                        break;
                    case "grain":
                        _g.Append($"[{v}]noise=alls={(int)Math.Round(k * 45)}:allf=t:{en}[{outLabel}];\n");
                        break;
                    case "mirror":
                        _g.Append($"[{v}]hflip={en}[{outLabel}];\n");
                        break;
                    case "grade":
                        var gl = Next("e");
                        var cube = Path.Combine(_work, $"layer{_label}.cube");
                        ColorGrade.WriteCube(o.Color, cube);
                        _g.Append($"[{v}]format=rgb24,lut3d=file={P(cube)}:interp=trilinear:{en},format=yuv420p[{gl}];\n");
                        var gv = ColorGrade.Vignette(o.Color);
                        if (gv > 0.001)
                        {
                            var gm = Path.Combine(_work, $"layervig{_label}.png");
                            WriteVignette(gm, _w, _h, gv);
                            var gi = Input($"-loop 1 -framerate {Fps} -i {Ffmpeg.Q(gm)}");
                            _g.Append($"[{gl}][{gi}:v]overlay=format=auto:shortest=1:{en}[{outLabel}];\n");
                        }
                        else _g.Append($"[{gl}]null[{outLabel}];\n");
                        break;
                    case "mono":
                        _g.Append($"[{v}]hue=s={F(1 - k)}:{en}[{outLabel}];\n");
                        break;
                    case "dim":
                        var keep = F(1 - k * 0.85);
                        _g.Append($"[{v}]colorchannelmixer=rr={keep}:gg={keep}:bb={keep}:{en}[{outLabel}];\n");
                        break;
                    case "negative":
                        _g.Append($"[{v}]negate={en}[{outLabel}];\n");
                        break;
                    case "oldfilm":
                        var om = Path.Combine(_work, $"fxold{_label}.png");
                        WriteVignette(om, _w, _h, 0.3 + 0.4 * k);
                        var oi = Input($"-loop 1 -framerate {Fps} -i {Ffmpeg.Q(om)}");
                        var o1 = Next("e");
                        _g.Append($"[{v}]hue=s=0:{en},noise=alls={(int)Math.Round((0.3 + 0.5 * k) * 45)}:allf=t:{en}[{o1}];\n");
                        _g.Append($"[{o1}][{oi}:v]overlay=format=auto:shortest=1:{en}[{outLabel}];\n");
                        break;
                    case "zoom":
                        var zz1 = Next("s");
                        var zz2 = Next("s");
                        var zm = Next("s");
                        var dur = Math.Max(0.1, b - a);
                        _g.Append($"[{v}]split[{zz1}][{zz2}];\n");
                        _g.Append($"[{zz2}]zoompan=z='1+{F(0.3 * k)}*clip((it-{S(a)})/{S(dur)},0,1)':x='iw/2-iw/zoom/2':y='ih/2-ih/zoom/2'" +
                                  $":d=1:s={_w}x{_h}:fps={Fps},setsar=1[{zm}];\n");
                        _g.Append($"[{zz1}][{zm}]overlay=format=auto:{en}[{outLabel}];\n");
                        break;
                    case "vignette":
                        var mask = Path.Combine(_work, $"fxvignette{_label}.png");
                        WriteVignette(mask, _w, _h, k);
                        var mi = Input($"-loop 1 -framerate {Fps} -i {Ffmpeg.Q(mask)}");
                        _g.Append($"[{v}][{mi}:v]overlay=format=auto:shortest=1:{en}[{outLabel}];\n");
                        break;
                    case "flash":
                        var white = Next("w");
                        var f = Motion.FlashExpr(k, $"(T-{S(a)})");
                        _g.Append($"color=c=white:s={_w}x{_h}:r={Fps}:d={S(total)},format=yuv420p[{white}];\n");
                        _g.Append($"[{v}]format=yuv420p[{white}m];\n");
                        _g.Append($"[{white}m][{white}]blend=c0_expr='A*(1-({f}))+B*({f})':c1_expr='A':c2_expr='A':{en}[{outLabel}];\n");
                        break;
                    case "shake" or "pulse":
                        var parts = Motion.CameraExpr(o.Effect, k, $"(it-{S(a)})", out var zoom).Split('|');
                        var m1 = Next("s");
                        var m2 = Next("s");
                        var moved = Next("s");
                        _g.Append($"[{v}]split[{m1}][{m2}];\n");
                        _g.Append($"[{m2}]zoompan=z='{zoom}':x='iw/2-iw/zoom/2-({parts[0]})*iw':y='ih/2-ih/zoom/2-({parts[1]})*ih'" +
                                  $":d=1:s={_w}x{_h}:fps={Fps},setsar=1[{moved}];\n");
                        _g.Append($"[{m1}][{moved}]overlay=format=auto:{en}[{outLabel}];\n");
                        break;
                    default:
                        continue;
                }
                v = outLabel;
            }
            return v;
        }

        private string Overlays(string v)
        {
            var n = 0;
            foreach (var o in _project.Overlays.Where(o => o.IsVisual && !o.Disabled).OrderBy(o => o.Track).ThenBy(o => o.Start))
            {
                var png = Path.Combine(_work, $"item{n++}.png");
                var keys = o.Keys;
                // With keyframes the picture is drawn upright at its largest size and moved, turned and scaled by ffmpeg.
                var renderScale = keys.Count > 0 ? Math.Max(0.05, keys.Max(k => k.Scale)) : o.Scale;
                OverlayVisual.RenderPng(keys.Count > 0 ? o with { Scale = renderScale, Rotation = 0 } : o, _h, png);
                var len = o.Length.TotalSeconds;
                var start = o.Start.TotalSeconds;
                var input = Input($"-loop 1 -framerate {Fps} -t {S(len)} -i {Ffmpeg.Q(png)}");
                var (ai, ao) = Motion.Fit(o.AnimIn, o.AnimInSec, o.AnimOut, o.AnimOutSec, len);
                var (scale, dx, dy, rot) = Motion.InOutExpr("t", o.AnimIn, ai, o.AnimOut, ao, len, 0.25);
                var combo = Motion.ComboExpr(o.Combo, "t");
                scale = Motion.Join(scale, combo.Scale, "*", "1");
                rot = Motion.Join(rot, combo.Rot, "+", "0");
                var chain = new StringBuilder($"[{input}:v]format=yuva420p,");
                var keyRot = keys.Count > 0 ? Keys.Expr(keys, k => k.Rotation, "t") : "0";
                var keyScale = keys.Count > 0 ? $"({Keys.Expr(keys, k => k.Scale, "t")})/{F(renderScale)}" : "1";
                if (rot != "0" || keyRot != "0")
                    chain.Append($"rotate=a='(({keyRot})+({rot}))*PI/180':ow='hypot(iw,ih)':oh=ow:c=black@0,");
                if (scale != "1" || keys.Count > 0)
                    chain.Append($"scale=w='max(2,trunc(iw*({keyScale})*{scale}/2)*2)':h=-2:eval=frame,");
                var (rin, rout) = Motion.FadeRamps(o.AnimIn, ai, o.AnimOut, ao);
                if (rin > 0) chain.Append($"fade=t=in:st=0:d={S(rin)}:alpha=1,");
                if (rout > 0) chain.Append($"fade=t=out:st={S(len - rout)}:d={S(rout)}:alpha=1,");
                if (keys.Count > 0 && Keys.Varies(keys, k => k.Opacity))
                    chain.Append($"geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)':a='alpha(X,Y)*clip({Keys.Expr(keys, k => k.Opacity, "T")},0,1)',");
                else
                {
                    var op = keys.Count > 0 ? keys[0].Opacity : o.Opacity;
                    if (op < 0.999) chain.Append($"colorchannelmixer=aa={F(Math.Clamp(op, 0, 1))},");
                }
                chain.Append($"setpts=PTS-STARTPTS+{S(start)}/TB");
                var item = Next("o");
                _g.Append(chain).Append($"[{item}];\n");

                // The overlay runs on the edit's clock, so slides use time relative to the item's start.
                var (_, dxG, dyG, _) = Motion.InOutExpr($"(t-{S(start)})", o.AnimIn, ai, o.AnimOut, ao, len, 0.25);
                var comboG = Motion.ComboExpr(o.Combo, $"(t-{S(start)})");
                dxG = Motion.Join(dxG, comboG.Dx, "+", "0");
                dyG = Motion.Join(dyG, comboG.Dy, "+", "0");
                var lt = $"(t-{S(start)})";
                var cx = keys.Count > 0 ? Keys.Expr(keys, k => k.X, lt) : F(o.X);
                var cy = keys.Count > 0 ? Keys.Expr(keys, k => k.Y, lt) : F(o.Y);
                var x = $"({cx})*W-w/2+({dxG})*W";
                var y = $"({cy})*H-h/2+({dyG})*H";
                var outLabel = Next("v");
                _g.Append($"[{v}][{item}]overlay=x='{x}':y='{y}':eval=frame:format=auto:eof_action=pass:" +
                          $"enable='between(t,{S(start)},{S(start + len)})'[{outLabel}];\n");
                v = outLabel;
            }
            return v;
        }
    }

    /// <summary>
    /// xfade transition option. ffmpeg's own fadeblack/fadewhite reach the colour in the first fifth and spend the rest
    /// revealing the next clip; the preview splits them evenly, so those two use a symmetric custom curve.
    /// </summary>
    private static string XfadeKind(string id)
    {
        if (id is not ("fadeblack" or "fadewhite")) return $"transition={id}";
        var y = id == "fadeblack" ? 16 : 235;
        var c = $"if(PLANE,128,{y})";
        return $"transition=custom:expr='if(gt(P,0.5),{c}+(A-{c})*(2*P-1),{c}+(B-{c})*(1-2*P))'";
    }

    /// <summary>
    /// Quality-based encoding with a bitrate ceiling, so noisy effects such as film grain cannot blow the file up.
    /// The ceiling is about 0.15 bit per pixel per frame (1080p at 60 fps ≈ 19 Mbit/s).
    /// </summary>
    /// <summary>Average bitrate for a file size limit (processor encoder: the most accurate rate control).</summary>
    private static string SizedCodec(int kbps, double fps) =>
        $"-c:v libx264 -preset medium -b:v {kbps}k -maxrate {kbps * 3 / 2}k -bufsize {kbps * 2}k -pix_fmt yuv420p -g {Math.Max(1, (int)Math.Round(fps * 2))}";

    private static string VideoCodec(VideoEncoder encoder, double fps, int w, int h)
    {
        var gop = Math.Max(1, (int)Math.Round(fps * 2));
        var max = Math.Max(4000, (int)(w * (double)h * fps * 0.15 / 1000));
        var cap = $"-maxrate {max}k -bufsize {max * 2}k";
        return encoder switch
        {
            VideoEncoder.Nvidia => $"-c:v h264_nvenc -preset p5 -tune hq -rc vbr -cq 21 -b:v 0 {cap} -pix_fmt yuv420p -g {gop}",
            VideoEncoder.IntelQsv => $"-c:v h264_qsv -preset medium -global_quality 22 {cap} -pix_fmt nv12 -g {gop}",
            _ => $"-c:v libx264 -preset medium -crf 20 {cap} -pix_fmt yuv420p -g {gop}",
        };
    }

    private static Task<(int, string)> Run(string args, TimeSpan total, IProgress<double>? progress, CancellationToken ct)
    {
        var totalUs = Math.Max(1.0, total.TotalMilliseconds * 1000.0);
        return Ffmpeg.RunAsync(args, ct, line =>
        {
            if (progress is null) return;
            var eq = line.IndexOf('=');
            if (eq <= 0) return;
            var key = line.AsSpan(0, eq);
            if (key is "out_time_us" &&
                long.TryParse(line.AsSpan(eq + 1), NumberStyles.Integer, Inv, out var us) && us >= 0)
                progress.Report(Math.Clamp(us / totalUs, 0, 0.995));
        });
    }

    private static string Tail(string log) => string.Join(" ", log.Split('\n')
        .Select(l => l.Trim())
        .Where(l => l.Length > 0 && !l.Contains('=', StringComparison.Ordinal))
        .TakeLast(3));

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Could not remove '{path}': {ex.Message}");
        }
    }
}
