using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Rewind.Editing;
using Rewind.Services;

namespace Rewind.Views;

/// <summary>
/// "--editor &lt;clips&gt; --demo": builds a small edit with every kind of feature, saves pictures of the editor to
/// selftest\editor-*.png, renders selftest\editor-export.mp4 and writes what happened to selftest\editor.txt.
/// The user's saved edit is neither loaded nor overwritten.
/// </summary>
public partial class EditorView
{
    /// <summary>Set before the editor is shown: start with an empty edit and never save it.</summary>
    public bool DemoMode { get; set; }

    public async Task RunDemoAsync()
    {
        var dir = Path.Combine(AppSettings.LocalDir, "selftest");
        Directory.CreateDirectory(dir);
        var log = new List<string>();
        var sw = Stopwatch.StartNew();
        try
        {
            while (!IsLoaded || _loading || _pending.Count > 0 || _project.Segments.Count == 0)
            {
                if (sw.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException("clips did not load");
                await Task.Delay(200);
            }
            log.Add($"render tier {System.Windows.Media.RenderCapability.Tier >> 16}, ps3 {System.Windows.Media.RenderCapability.IsPixelShaderVersionSupported(3, 0)}, ps2 {System.Windows.Media.RenderCapability.IsPixelShaderVersionSupported(2, 0)}");
            foreach (var f in new[] { "", "mono", "cool", "warm" }) log.Add($"grade check '{f}': {await GradeCheck(f)}");
            log.Add($"loaded {_project.Segments.Count} segments, {_project.Duration}, engine {(_engine is null ? "none" : "ok")}");

            // Two pieces with a transition, colour, speed and an entrance.
            var len = _project.Segments[0].Length;
            SeekTo(TimeSpan.FromTicks(len.Ticks / 2));
            Split();
            var a = _project.Segments[0];
            var b = _project.Segments[1];
            _project.Replace(a with { Look = a.Look with { AnimIn = "zoomin", Color = new ColorSettings { Filter = "warm" } } });
            _project.Replace(b with { Speed = 1.5, Look = b.Look with { Transition = "slideleft", TransitionSec = 1, Rotation = 4, Scale = 0.9 } });
            log.Add($"after edits: {_project.Segments.Count} segments, duration {_project.Duration}");

            // Text, sticker, effect and a subtitle line.
            SeekTo(TimeSpan.FromSeconds(0.5));
            AddText(Catalog.TextStyles[1]);
            EditOverlay(o => o with { Text = "Проверка монтажа", Y = 0.2, AnimIn = "pop" });
            AddOverlayItem(new Overlay(Guid.NewGuid(), OverlayKind.Sticker, 0, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3))
            {
                Sticker = "arrow", X = 0.75, Y = 0.6, Rotation = -20, AnimIn = "slideleft",
            }, "Стикер добавлен");
            AddOverlayItem(new Overlay(Guid.NewGuid(), OverlayKind.Effect, 0, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1.5))
            {
                Effect = "shake", Intensity = 0.6,
            }, "Эффект добавлен");
            AddOverlayItem(NewSubtitle(TimeSpan.FromSeconds(0.2), TimeSpan.FromSeconds(2.5), "Строка субтитров"), "Строка добавлена");
            // Features modelled on CapCut: keyframes, mask, crop, combo motion, still frame, adjustment layer, sound.
            var first = _project.Segments[0];
            _project.Replace(first with
            {
                Look = first.Look with
                {
                    Mask = "circle", MaskSize = 0.9, MaskFeather = 0.3, CropL = 0.05,
                    Keys = new[] { new Keyframe(0, 1, 0, 0, 0, 1), new Keyframe(3, 0.8, 0.1, 0, 0, 1) },
                },
            });
            var second = _project.Segments[1];
            _project.Replace(second with { Look = second.Look with { Combo = "swing", Transition = "coverleft" } });
            _project.InsertFreeze(_project.StartOf(1) + TimeSpan.FromSeconds(1.5), 1.5);
            AddOverlayItem(new Overlay(Guid.NewGuid(), OverlayKind.Effect, 0, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(2))
            {
                Effect = "grade", Color = new ColorSettings { Filter = "noir" },
            }, "Слой добавлен");
            AddOverlayItem(new Overlay(Guid.NewGuid(), OverlayKind.Effect, 0, TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(1.5))
            {
                Effect = "oldfilm", Intensity = 0.6,
            }, "Эффект добавлен");
            var ding = await AudioCache.EffectAsync("ding");
            if (ding is not null)
                await AddAudioFileAsync(ding, "Колокольчик", TimeSpan.FromSeconds(1));
            var sticker = _project.Overlays.First(o => o.Kind == OverlayKind.Sticker);
            _project.ReplaceOverlay(sticker with { Combo = "pulse", Keys = new[] { new Keyframe(0, 1, 0.75, 0.6, -20, 1), new Keyframe(2, 1.3, 0.6, 0.5, 0, 1) } });
            log.Add($"overlays {_project.Overlays.Count}: {string.Join(", ", _project.Overlays.Select(o => $"{o.Kind}@track{o.Track}"))}");
            log.Add($"segments {_project.Segments.Count}: {string.Join(", ", _project.Segments.Select(s => s.IsFreeze ? "freeze" : s.Look.Transition))}");

            _timeline.Select(null);
            _timeline.ZoomToFit();
            SeekTo(TimeSpan.FromSeconds(1.2));
            await Shot(dir, "editor-1.png", log);

            var cut = _project.StartOf(1);
            SeekTo(cut);
            await Shot(dir, "editor-transition.png", log);

            _timeline.Select(_project.Segments[0].Id);
            ShowLeftTab("filters");
            await Shot(dir, "editor-filters.png", log);

            _timeline.Select(_project.Overlays.First(o => o.Kind == OverlayKind.Text).Id);
            ShowLeftTab("text");
            await Shot(dir, "editor-text.png", log);

            _timeline.Select(_project.Segments[0].Id);
            ShowInspectorTab("clip", "Маска");
            ShowLeftTab("sound");
            await Shot(dir, "editor-mask.png", log);

            _timeline.Select(_project.Segments[0].Id);
            var ctx = OpenTimelineMenu(new Point(260, TimelineView.LaneTop(0) + 20));
            await Shot(dir, "editor-context.png", log);
            ctx.IsOpen = false;

            _timeline.Select(null);
            ShowLeftTab("transitions");
            SeekTo(TimeSpan.FromSeconds(0.3));
            SetPlaying(true);
            await Task.Delay(1500);
            log.Add($"playing: pos {Position.TotalSeconds:0.000}, picture {_stage.ActivePosition?.TotalSeconds:0.000}");
            SetPlaying(false);
            await Shot(dir, "editor-transitions.png", log);

            var output = Path.Combine(dir, "editor-export.mp4");
            if (File.Exists(output)) File.Delete(output);
            var ok = await ExportToAsync(output);
            log.Add($"export {(ok ? "ok" : "FAILED")}: {StatusText.Text}");
        }
        catch (Exception ex)
        {
            log.Add("ERROR " + ex);
        }
        await File.WriteAllLinesAsync(Path.Combine(dir, "editor.txt"), log);
        Window.GetWindow(this)?.Close();
    }

    /// <summary>Shows a colour bar with a filter on screen and reports the average colour (with the C# grade for comparison).</summary>
    private static async Task<string> GradeCheck(string filter)
    {
        var bar = new System.Windows.Shapes.Rectangle
        {
            Width = 200, Height = 60,
            Fill = new SolidColorBrush(Color.FromRgb(200, 120, 60)),
        };
        var fx = new GradeEffect(GradeEffect.Step.Filter);
        fx.Set(new ColorSettings { Filter = filter });
        bar.Effect = fx;
        var w = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true, ShowInTaskbar = false,
            Left = 20, Top = 20, Width = 200, Height = 60, Content = bar,
        };
        w.Show();
        await Task.Delay(600);
        using var bmp = new System.Drawing.Bitmap(1, 1);
        var tl = bar.PointToScreen(new Point(100, 30));
        using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen((int)tl.X, (int)tl.Y, 0, 0, new System.Drawing.Size(1, 1));
        var c = bmp.GetPixel(0, 0);
        w.Close();
        var (r, gg, b) = ColorGrade.Apply(200 / 255.0, 120 / 255.0, 60 / 255.0, new ColorSettings { Filter = filter });
        return $"screen {c.R},{c.G},{c.B} expected {r * 255:0},{gg * 255:0},{b * 255:0}";
    }

    private async Task Shot(string dir, string name, List<string> log)
    {
        await Task.Delay(1500);
        UpdateLayout();
        // Copy the screen rather than re-render: GPU shaders only show up in the real picture.
        var root = (FrameworkElement)Content;
        var tl = root.PointToScreen(new Point(0, 0));
        var br = root.PointToScreen(new Point(root.ActualWidth, root.ActualHeight));
        var w = (int)(br.X - tl.X);
        var h = (int)(br.Y - tl.Y);
        using (var bmp = new System.Drawing.Bitmap(w, h))
        {
            using (var g = System.Drawing.Graphics.FromImage(bmp))
                g.CopyFromScreen((int)tl.X, (int)tl.Y, 0, 0, new System.Drawing.Size(w, h));
            bmp.Save(Path.Combine(dir, name), System.Drawing.Imaging.ImageFormat.Png);
        }
        log.Add($"{name}: pos {Position.TotalSeconds:0.000}; {_stage.Diagnostics()}");
    }
}
