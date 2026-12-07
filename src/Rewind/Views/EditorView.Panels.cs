using System.Globalization;
using System.IO;
using System.Text;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Rewind.Editing;
using Rewind.Services;
using Rewind.Utilities;

namespace Rewind.Views;

/// <summary>The asset panel on the left: media, text, stickers, effects, transitions, subtitles, filters, correction.</summary>
public partial class EditorView
{
    private static readonly (string Id, string Name, string Glyph)[] LeftTabsDef =
    {
        ("media", "Медиа", ""),
        ("sound", "Звук", ""),
        ("text", "Текст", ""),
        ("stickers", "Стикеры", ""),
        ("effects", "Эффекты", ""),
        ("transitions", "Переходы", ""),
        ("subtitles", "Субтитры", ""),
        ("filters", "Фильтры", ""),
        ("tools", "Приёмы", "\uE90F"),
        ("adjust", "Коррекция", ""),
    };

    private string _leftTab = "media";
    private readonly Dictionary<string, RadioButton> _leftButtons = new();

    private void BuildLeftTabs()
    {
        foreach (var (id, name, glyph) in LeftTabsDef)
        {
            var tabId = id;
            var rb = new RadioButton
            {
                Style = (Style)FindResource("PanelTab"), Content = name, Tag = glyph, GroupName = "left",
                IsChecked = id == _leftTab, ToolTip = name,
            };
            rb.Checked += (_, _) => ShowLeftTab(tabId);
            _leftButtons[id] = rb;
            LeftTabs.Children.Add(rb);
        }
    }

    /// <summary>Switches the asset panel (also "--tab id" on the standalone editor, for checks).</summary>
    public void OpenLeftTab(string id)
    {
        if (_leftButtons.TryGetValue(id, out var rb)) rb.IsChecked = true;
    }

    private void ShowLeftTab(string id)
    {
        _leftTab = id;
        if (_leftButtons.TryGetValue(id, out var rb) && rb.IsChecked != true) rb.IsChecked = true;
        MediaPanel.Visibility = id == "media" ? Visibility.Visible : Visibility.Collapsed;
        LeftScroll.Visibility = id == "media" ? Visibility.Collapsed : Visibility.Visible;
        RefreshLeft(rebuild: true);
        if (id != "media") LeftScroll.ScrollToTop();
    }

    /// <summary>Rebuilds the open asset panel when it shows state of the edit (transitions, subtitles, colour).</summary>
    private void RefreshLeft(bool rebuild = false)
    {
        if (_leftTab == "media") return;
        if (!rebuild && _leftTab is "text" or "stickers" or "effects") return;
        var offset = LeftScroll.VerticalOffset;
        LeftBody.Children.Clear();
        switch (_leftTab)
        {
            case "sound": BuildSoundPanel(); break;
            case "text": BuildTextPanel(); break;
            case "stickers": BuildStickerPanel(); break;
            case "effects": BuildEffectPanel(); break;
            case "transitions": BuildTransitionPanel(); break;
            case "subtitles": BuildSubtitlePanel(); break;
            case "filters": BuildFilterPanel(); break;
            case "adjust": BuildAdjustPanel(); break;
            case "tools": BuildToolsPanel(); break;
        }
        if (!rebuild) LeftScroll.ScrollToVerticalOffset(offset);
    }

    private WrapPanel TileGrid()
    {
        var wrap = new WrapPanel();
        LeftBody.Children.Add(wrap);
        return wrap;
    }

    private Button Tile(Panel host, UIElement picture, string label, Action click, bool selected = false, double width = 120)
    {
        var content = new StackPanel { Width = width - 12 };
        content.Children.Add(new Border
        {
            Height = (width - 12) * 9 / 16, CornerRadius = new CornerRadius(6), Background = Res("DeepBrush"),
            ClipToBounds = true, Child = picture,
        });
        content.Children.Add(new TextBlock
        {
            Text = label, FontSize = 12, Margin = new Thickness(2, 6, 2, 2), TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var b = new Button { Style = (Style)FindResource("Tile"), Content = content, ToolTip = label };
        if (selected) b.BorderBrush = Res("AccentBrush");
        b.Click += (_, _) => click();
        host.Children.Add(b);
        return b;
    }

    private UIElement Glyph(string glyph, double size = 24, Brush? brush = null) => new TextBlock
    {
        Text = glyph, FontFamily = IconFont, FontSize = size, Foreground = brush ?? Res("MutedBrush"),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    private TimeSpan PlacementStart()
    {
        var t = Position;
        var d = _project.Duration;
        return d > TimeSpan.Zero && t >= d - TimeSpan.FromSeconds(0.5) ? TimeSpan.Zero : t;
    }

    private void AddOverlayItem(Overlay item, string status)
    {
        item = item with { Track = _project.FreeTrack(item.Start, item.Length) };
        _project.AddOverlay(item);
        _timeline.Select(item.Id);
        if (Position < item.Start || Position >= item.End) SeekTo(item.Start);
        SetStatus(status);
    }

    // ================================================================ sound

    private static readonly string[] AudioExtensions = { ".mp3", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".flac", ".wma", ".mp4", ".mkv", ".webm", ".mov" };
    private NAudio.CoreAudioApi.WasapiCapture? _voice;
    private NAudio.Wave.WaveFileWriter? _voiceWriter;
    private string? _voicePath;
    private TimeSpan _voiceStart;
    private System.Diagnostics.Stopwatch? _voiceClock;

    private async Task AddAudioFileAsync(string path, string title, TimeSpan? at = null)
    {
        Utilities.ClipInfo info;
        try
        {
            info = await Utilities.ClipProbe.ProbeAsync(path, _lifetime.Token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            SetStatus($"Не удалось открыть «{System.IO.Path.GetFileName(path)}»: {ex.Message}", error: true);
            return;
        }
        if (info.AudioStreams.Count == 0 || info.Duration is not { } d || d < Overlay.MinLength)
        {
            SetStatus($"В «{System.IO.Path.GetFileName(path)}» нет звука", error: true);
            return;
        }
        var start = at ?? PlacementStart();
        var item = new Overlay(Guid.NewGuid(), OverlayKind.Audio, 0, start, d)
        {
            AudioPath = path, Title = title, AudioStream = 0,
        };
        item = item with { Track = _project.FreeTrack(item.Start, item.Length, audio: true) };
        _project.AddOverlay(item);
        _timeline.Select(item.Id);
        SetStatus($"Звук «{title}» добавлен");
    }

    private void BuildSoundPanel()
    {
        Section(LeftBody, "Музыка и звуки");
        Hint(LeftBody, "Звук ложится на дорожку музыки под клипами в позиции курсора. Громкость, плавность и обработку настраивайте справа.");
        ActionButton(LeftBody, "Импорт музыки…", async () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Музыка или звук",
                Filter = "Звук (*.mp3;*.wav;*.m4a;*.ogg;*.flac)|*.mp3;*.wav;*.m4a;*.aac;*.ogg;*.opus;*.flac;*.wma|Видео со звуком|*.mp4;*.mkv;*.webm;*.mov|Все файлы|*.*",
                Multiselect = true,
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            foreach (var f in dialog.FileNames) await AddAudioFileAsync(f, System.IO.Path.GetFileNameWithoutExtension(f));
        });

        Section(LeftBody, "Звуковые эффекты", 12);
        var grid = TileGrid();
        foreach (var fx in AudioCache.Effects)
        {
            var id = fx.Id;
            var name = fx.Name;
            var tile = Tile(grid, Glyph("\uE8D6", 22, Res("TextBrush")), fx.Name, async () =>
            {
                var path = await AudioCache.EffectAsync(id);
                if (path is null)
                {
                    SetStatus("Не удалось подготовить звук", error: true);
                    return;
                }
                await AddAudioFileAsync(path, name);
            }, width: 90);
            tile.ToolTip = $"{fx.Name}, {fx.Seconds.ToString("0.#", Ru)} с";
        }

        Section(LeftBody, "Закадровый голос", 12);
        Hint(LeftBody, "Запись с микрофона по умолчанию идёт под воспроизведение монтажа с позиции курсора.");
        if (_voice is null) ActionButton(LeftBody, "Записать голос", StartVoice);
        else ActionButton(LeftBody, "Остановить запись", StopVoice);

        if (SelectedSegment is not null)
        {
            Section(LeftBody, "Звук выбранного фрагмента", 12);
            ActionButton(LeftBody, "Перенести на отдельную дорожку", ExtractAudio, ghost: true);
        }
    }

    private void StartVoice()
    {
        try
        {
            var dir = System.IO.Path.Combine(AppSettings.LocalDir, "editor", "voice");
            Directory.CreateDirectory(dir);
            _voicePath = System.IO.Path.Combine(dir, $"Голос {DateTime.Now:yyyy-MM-dd HH-mm-ss}.wav");
            _voice = new NAudio.CoreAudioApi.WasapiCapture();
            _voiceWriter = new NAudio.Wave.WaveFileWriter(_voicePath, _voice.WaveFormat);
            _voice.DataAvailable += (_, e) => _voiceWriter?.Write(e.Buffer, 0, e.BytesRecorded);
            _voiceStart = Position;
            _voice.StartRecording();
            _voiceClock = System.Diagnostics.Stopwatch.StartNew();
            if (!_playing) SetPlaying(true);
            SetStatus("Идёт запись голоса… Остановите её в панели «Звук»");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException
                                       or IOException or UnauthorizedAccessException)
        {
            Logger.Error("Voice-over: cannot record", ex);
            SetStatus("Микрофон недоступен: " + ex.Message, error: true);
            DisposeVoice();
        }
        RefreshLeft(rebuild: true);
    }

    private async void StopVoice()
    {
        if (_voice is null) return;
        var path = _voicePath;
        var start = _voiceStart;
        var seconds = _voiceClock?.Elapsed.TotalSeconds ?? 0;
        _voice.StopRecording();
        await Task.Delay(200);
        DisposeVoice();
        if (_playing) SetPlaying(false);
        RefreshLeft(rebuild: true);
        if (path is not null && seconds > 0.3) await AddAudioFileAsync(path, "Закадровый голос", start);
    }

    private void DisposeVoice()
    {
        try { _voiceWriter?.Dispose(); } catch (IOException) { }
        _voice?.Dispose();
        _voice = null;
        _voiceWriter = null;
        _voiceClock = null;
    }

    /// <summary>Moves the clip's sound (its mixed track) to a music track and mutes the clip's own lanes.</summary>
    private void ExtractAudio()
    {
        if (SelectedSegment is not { } s || !_sources.TryGetValue(s.Source, out var src)) return;
        if (s.IsFreeze || src.Info.AudioStreams.Count == 0)
        {
            SetStatus("У фрагмента нет звука", error: true);
            return;
        }
        if (Math.Abs(s.Speed - 1) > 0.001)
        {
            SetStatus("Сначала верните фрагменту обычную скорость", error: true);
            return;
        }
        var start = _project.StartOf(_project.IndexOf(s.Id));
        var item = new Overlay(Guid.NewGuid(), OverlayKind.Audio, 0, start, s.Length)
        {
            AudioPath = s.Source, AudioStream = 0, AudioOffset = s.In.TotalSeconds, Title = $"Звук «{src.Title}»",
            FadeIn = s.FadeIn, FadeOut = s.FadeOut, Sound = s.Sound,
        };
        item = item with { Track = _project.FreeTrack(item.Start, item.Length, audio: true) };
        _project.BeginGesture();
        _project.Replace(s with { Gains = new double[Lanes.Count] }, mergeUndo: true);
        _project.AddOverlays(new[] { item });
        _timeline.Select(item.Id);
        SetStatus("Звук перенесён на дорожку музыки, у клипа он выключен");
    }

    // ================================================================ text

    private void AddText(TextStyle style)
    {
        var o = new Overlay(Guid.NewGuid(), OverlayKind.Text, 0, PlacementStart(), TimeSpan.FromSeconds(3))
        {
            Text = "Текст", AnimIn = "fade", AnimOut = "fade",
        };
        AddOverlayItem(style.Apply(o), "Текст добавлен. Напишите свой в панели справа.");
        ShowInspectorTab("text", "Текст");
    }

    private void ShowInspectorTab(string kind, string tab)
    {
        _inspectorTab[kind] = tab;
        UpdateInspector();
    }

    private void BuildTextPanel()
    {
        Section(LeftBody, "Добавить текст");
        Hint(LeftBody, "Текст появится на свободном слое в позиции курсора. Его можно двигать в кадре и растягивать на ленте.");
        var grid = TileGrid();
        foreach (var style in Catalog.TextStyles)
        {
            var sample = new Overlay(Guid.Empty, OverlayKind.Text, 0, TimeSpan.Zero, TimeSpan.FromSeconds(1)) { Text = "Аа Текст", Size = 64 };
            sample = style.Apply(sample);
            var pic = new Viewbox { Stretch = Stretch.Uniform, Margin = new Thickness(10), Child = OverlayVisual.Build(sample, 1080) };
            var st = style;
            Tile(grid, pic, style.Name, () => AddText(st));
        }
    }

    // ================================================================ stickers

    private void BuildStickerPanel()
    {
        Section(LeftBody, "Стикеры");
        var grid = TileGrid();
        foreach (var def in Catalog.Stickers)
        {
            var d = def.Draw();
            d.Freeze();
            var pic = new Image { Source = new DrawingImage(d), Margin = new Thickness(10), Stretch = Stretch.Uniform };
            var id = def.Id;
            var name = def.Name;
            Tile(grid, pic, def.Name, () => AddOverlayItem(
                new Overlay(Guid.NewGuid(), OverlayKind.Sticker, 0, PlacementStart(), TimeSpan.FromSeconds(3))
                {
                    Sticker = id, AnimIn = "pop", AnimOut = "fade", AnimOutSec = 0.3, X = 0.7, Y = 0.35,
                }, $"Стикер «{name}» добавлен"), width: 90);
        }
        Section(LeftBody, "Своё изображение", 12);
        Hint(LeftBody, "PNG с прозрачным фоном, JPG или BMP: логотип, подпись, мем.");
        ActionButton(LeftBody, "Выбрать файл…", () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Изображение для стикера",
                Filter = "Изображения (*.png;*.jpg;*.jpeg;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.bmp;*.gif",
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            AddOverlayItem(new Overlay(Guid.NewGuid(), OverlayKind.Sticker, 0, PlacementStart(), TimeSpan.FromSeconds(4))
            {
                ImagePath = dialog.FileName, AnimIn = "fade", AnimOut = "fade",
            }, "Изображение добавлено");
        });
    }

    // ================================================================ effects

    private static readonly Dictionary<string, string> EffectGlyphs = new()
    {
        ["blur"] = "", ["shake"] = "", ["pulse"] = "", ["flash"] = "",
        ["rgb"] = "", ["grain"] = "", ["vignette"] = "", ["mirror"] = "",
        ["mono"] = "", ["oldfilm"] = "", ["dim"] = "", ["negative"] = "", ["zoom"] = "",
    };

    private void BuildEffectPanel()
    {
        Section(LeftBody, "Эффекты");
        Hint(LeftBody, "Эффект ложится на слой над видео и действует, пока идёт его отрезок.");
        var grid = TileGrid();
        foreach (var fx in Catalog.Effects)
        {
            var id = fx.Id;
            var name = fx.Name;
            var tile = Tile(grid, Glyph(EffectGlyphs.GetValueOrDefault(id, ""), 26, Res("TextBrush")), fx.Name, () => AddOverlayItem(
                new Overlay(Guid.NewGuid(), OverlayKind.Effect, 0, PlacementStart(), TimeSpan.FromSeconds(3))
                {
                    Effect = id, Intensity = 0.5,
                }, $"Эффект «{name}» добавлен"), width: 120);
            tile.ToolTip = fx.Hint;
        }
    }

    // ================================================================ transitions

    /// <summary>Cut a transition goes to: before the selected clip, or the cut nearest to the playhead.</summary>
    private int TransitionTarget()
    {
        if (SelectedSegment is { } s && _project.IndexOf(s.Id) is var i and > 0) return i;
        if (_project.Segments.Count < 2) return -1;
        var pos = Position;
        var best = -1;
        var bestD = double.MaxValue;
        for (var k = 1; k < _project.Segments.Count; k++)
        {
            var d = Math.Abs((_project.StartOf(k) - pos).TotalSeconds);
            if (d < bestD)
            {
                bestD = d;
                best = k;
            }
        }
        return best;
    }

    private void BuildTransitionPanel()
    {
        var target = TransitionTarget();
        Section(LeftBody, "Переходы");
        if (target < 0)
        {
            Hint(LeftBody, "Переход ставится на стык двух фрагментов. Разрежьте клип (S) или добавьте ещё один.");
            return;
        }
        var seg = _project.Segments[target];
        Hint(LeftBody, $"Стык между фрагментами {target} и {target + 1} ({TimeFormat.ClockPrecise(_project.StartOf(target))}). " +
                       "Щёлкните значок на стыке ленты, чтобы выбрать другой.");
        var grid = TileGrid();
        void Set(string id)
        {
            _inspectorEditing = true;
            try { _project.Replace(seg with { Look = seg.Look with { Transition = id } }); }
            finally { _inspectorEditing = false; }
            _timeline.Select(seg.Id);
            RefreshLeft();
            if (id != "") SeekTo(_project.StartOf(target) - TimeSpan.FromSeconds(Math.Min(1.2, _project.StartOf(target).TotalSeconds)));
        }
        Tile(grid, Glyph(""), "Без перехода", () => Set(""), seg.Look.Transition == "", 120);
        foreach (var t in Catalog.Transitions)
        {
            var id = t.Id;
            var tile = Tile(grid, TransitionPicture(id), t.Name, () => Set(id), seg.Look.Transition == id, 120);
            tile.ToolTip = t.Hint;
        }
        if (!string.IsNullOrEmpty(seg.Look.Transition))
        {
            Section(LeftBody, "Длительность", 8);
            SliderRow(LeftBody, "Секунды", 0.2, 3, seg.Look.TransitionSec, Sec, v => Tweak(() =>
            {
                var cur = _project.Segments.FirstOrDefault(x => x.Id == seg.Id);
                if (cur is not null) _project.Replace(cur with { Look = cur.Look with { TransitionSec = v } }, mergeUndo: true);
            }), 0.8);
            ActionButton(LeftBody, "Применить ко всем стыкам", () =>
            {
                var look = seg.Look;
                var first = _project.Segments[0].Id;
                _project.ReplaceAll(x => x.Id == first ? x : x with { Look = x.Look with { Transition = look.Transition, TransitionSec = look.TransitionSec } });
                SetStatus("Переход поставлен на все стыки");
            }, ghost: true);
        }
    }

    /// <summary>Tiny two-colour diagram of a transition.</summary>
    private UIElement TransitionPicture(string id)
    {
        var a = new SolidColorBrush(Color.FromRgb(0x4D, 0xAB, 0xF7));
        var b = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x3D));
        var c = new Canvas { Width = 96, Height = 54 };
        void Rect(double x, double w, Brush fill, double opacity = 1)
        {
            var r = new System.Windows.Shapes.Rectangle { Width = w, Height = 54, Fill = fill, Opacity = opacity };
            Canvas.SetLeft(r, x);
            c.Children.Add(r);
        }
        switch (id)
        {
            case "fade":
                Rect(0, 96, a);
                c.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Width = 96, Height = 54,
                    Fill = new LinearGradientBrush(Color.FromArgb(0, 0xFF, 0x6B, 0x3D), Color.FromRgb(0xFF, 0x6B, 0x3D), 0),
                });
                break;
            case "fadeblack":
                c.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Width = 96, Height = 54,
                    Fill = new LinearGradientBrush(new GradientStopCollection
                    {
                        new(Color.FromRgb(0x4D, 0xAB, 0xF7), 0), new(Colors.Black, 0.5), new(Color.FromRgb(0xFF, 0x6B, 0x3D), 1),
                    }, 0),
                });
                break;
            case "fadewhite":
                c.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Width = 96, Height = 54,
                    Fill = new LinearGradientBrush(new GradientStopCollection
                    {
                        new(Color.FromRgb(0x4D, 0xAB, 0xF7), 0), new(Colors.White, 0.5), new(Color.FromRgb(0xFF, 0x6B, 0x3D), 1),
                    }, 0),
                });
                break;
            case "circleopen":
                Rect(0, 96, a);
                var e = new System.Windows.Shapes.Ellipse { Width = 40, Height = 40, Fill = b };
                Canvas.SetLeft(e, 28);
                Canvas.SetTop(e, 7);
                c.Children.Add(e);
                break;
            case "slideup":
                c.Children.Add(new System.Windows.Shapes.Rectangle { Width = 96, Height = 30, Fill = a });
                var bottom = new System.Windows.Shapes.Rectangle { Width = 96, Height = 24, Fill = b };
                Canvas.SetTop(bottom, 30);
                c.Children.Add(bottom);
                break;
            case "zoomin":
                Rect(0, 96, b);
                var z = new System.Windows.Shapes.Rectangle { Width = 60, Height = 34, Fill = a, Opacity = 0.7 };
                Canvas.SetLeft(z, 18);
                Canvas.SetTop(z, 10);
                c.Children.Add(z);
                break;
            case "slideright":
                Rect(0, 40, b);
                Rect(40, 56, a);
                break;
            default: // slideleft, wipeleft
                Rect(0, 56, a);
                Rect(56, 40, b);
                break;
        }
        return new Viewbox { Stretch = Stretch.UniformToFill, Child = c };
    }

    // ================================================================ subtitles

    private static readonly Regex SrtTime = new(@"(\d+):(\d+):(\d+)[,.](\d+)\s*-->\s*(\d+):(\d+):(\d+)[,.](\d+)", RegexOptions.Compiled);

    private Overlay NewSubtitle(TimeSpan start, TimeSpan length, string text)
    {
        var style = _project.Overlays.FirstOrDefault(o => o.Kind == OverlayKind.Subtitle);
        var o = new Overlay(Guid.NewGuid(), OverlayKind.Subtitle, 0, start, length)
        {
            Text = text, Size = 46, Y = 0.88, Fill = "#FFFFFF", Plate = "#B3000000", Shadow = false, Bold = false,
        };
        if (style is not null)
            o = o with
            {
                Font = style.Font, Size = style.Size, Fill = style.Fill, Plate = style.Plate, Stroke = style.Stroke,
                StrokeWidth = style.StrokeWidth, Shadow = style.Shadow, Bold = style.Bold, Y = style.Y,
            };
        return o;
    }

    private void BuildSubtitlePanel()
    {
        var subs = _project.Overlays.Where(o => o.Kind == OverlayKind.Subtitle).OrderBy(o => o.Start).ToList();
        Section(LeftBody, "Субтитры");
        Hint(LeftBody, "Строки появляются внизу кадра и встраиваются в видео при сохранении. " +
                       "Добавьте строку в позиции курсора или загрузите готовый файл .srt.");
        var buttons = new WrapPanel();
        LeftBody.Children.Add(buttons);
        ActionButton(buttons, "Добавить строку", () =>
        {
            var start = PlacementStart();
            var item = NewSubtitle(start, TimeSpan.FromSeconds(2.5), "Новая строка");
            AddOverlayItem(item, "Строка добавлена");
            RefreshLeft();
        });
        ActionButton(buttons, "Загрузить .srt…", ImportSrt, ghost: true);
        var export = ActionButton(buttons, "Сохранить .srt…", ExportSrt, ghost: true);
        export.IsEnabled = subs.Count > 0;
        BuildSpeechSection(subs.Count);

        if (subs.Count == 0) return;
        Section(LeftBody, "Оформление всех строк", 12);
        Chips(LeftBody, new[] { ("plate", "Плашка"), ("outline", "Обводка"), ("light", "Светлая"), ("yellow", "Жёлтые") }, "", id =>
        {
            var style = Catalog.TextStyles.First(s => s.Id == id);
            var updated = _project.Overlays.Select(o => o.Kind == OverlayKind.Subtitle ? style.Apply(o) with { Size = o.Size } : o).ToList();
            ReplaceSubtitles(updated);
        });
        SliderRow(LeftBody, "Размер", 24, 96, subs[0].Size, v => $"{Math.Round(v):0}", v => Tweak(() =>
        {
            foreach (var o in _project.Overlays.Where(o => o.Kind == OverlayKind.Subtitle).ToList())
                _project.ReplaceOverlay(o with { Size = Math.Round(v) }, mergeUndo: true);
        }), 46);

        Section(LeftBody, $"Строки ({subs.Count})", 12);
        foreach (var o in subs)
        {
            var id = o.Id;
            var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var time = new Button
            {
                Content = TimeFormat.ClockPrecise(o.Start), Style = (Style)FindResource("GhostButton"), FontFamily = MonoFont,
                FontSize = 12, Focusable = false, VerticalAlignment = VerticalAlignment.Top, ToolTip = "Перейти к строке",
            };
            time.Click += (_, _) =>
            {
                SeekTo(o.Start);
                _timeline.Select(id);
            };
            var box = new TextBox { Text = o.Text, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Margin = new Thickness(4, 0, 4, 0) };
            box.TextChanged += (_, _) => Tweak(() =>
            {
                if (_project.OverlayById(id) is { } cur) _project.ReplaceOverlay(cur with { Text = box.Text }, mergeUndo: true);
            });
            var del = new Button
            {
                Content = "", FontFamily = IconFont, Style = (Style)FindResource("GhostButton"), Focusable = false,
                VerticalAlignment = VerticalAlignment.Top, ToolTip = "Удалить строку",
            };
            del.Click += (_, _) =>
            {
                _project.Remove(id);
                RefreshLeft();
            };
            Grid.SetColumn(box, 1);
            Grid.SetColumn(del, 2);
            row.Children.Add(time);
            row.Children.Add(box);
            row.Children.Add(del);
            LeftBody.Children.Add(row);
        }
    }

    // ---------------------------------------------------------------- speech recognition

    private static string _speechModel = "fast";
    private static string _speechLanguage = "auto";
    private static string _speechLanes = "all";
    private CancellationTokenSource? _speechCts;
    private string _speechState = "";
    private double _speechProgress;

    private void BuildSpeechSection(int existing)
    {
        Section(LeftBody, "Распознать речь", 16);
        Hint(LeftBody, "Строки создаются из речи на ленте. Распознавание идёт на этом компьютере, без интернета; " +
                       "модель скачивается один раз.");
        if (_speechCts is not null)
        {
            LeftBody.Children.Add(new TextBlock { Text = _speechState, FontSize = 13, Margin = new Thickness(0, 4, 0, 6), TextWrapping = TextWrapping.Wrap });
            LeftBody.Children.Add(new ProgressBar { Height = 4, Maximum = 1, Value = _speechProgress, Margin = new Thickness(0, 0, 0, 8) });
            var stopRow = new WrapPanel();
            LeftBody.Children.Add(stopRow);
            ActionButton(stopRow, "Остановить", () => _speechCts?.Cancel(), ghost: true);
            return;
        }

        Label(LeftBody, "Модель");
        Chips(LeftBody, Speech.Models.Select(m => (m.Id, m.Installed ? m.Name : $"{m.Name} · {m.SizeText}")), _speechModel, id =>
        {
            _speechModel = id;
            RefreshLeft();
        });
        var model = Speech.Models.First(m => m.Id == _speechModel);
        Hint(LeftBody, model.Description + (model.Installed ? "" : $". Скачается при первом запуске ({model.SizeText})."));

        Label(LeftBody, "Язык");
        Chips(LeftBody, Speech.Languages, _speechLanguage, id => _speechLanguage = id);

        Label(LeftBody, "Чей голос");
        Chips(LeftBody, new[] { ("all", "Все дорожки"), ("0", Lanes.Names[0]), ("1", Lanes.Names[1]), ("2", Lanes.Names[2]) },
            _speechLanes, id => _speechLanes = id);

        var run = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        LeftBody.Children.Add(run);
        var go = ActionButton(run, existing > 0 ? "Распознать заново" : "Распознать речь", () => _ = RecognizeSpeechAsync());
        go.IsEnabled = _project.Segments.Count > 0;
    }

    private void Label(Panel host, string text) => host.Children.Add(new TextBlock
    {
        Text = text, FontSize = 12, Foreground = Res("MutedBrush"), Margin = new Thickness(0, 10, 0, 4),
    });

    private async Task RecognizeSpeechAsync()
    {
        if (_speechCts is not null) return;
        var model = Speech.Models.First(m => m.Id == _speechModel);
        _speechCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _speechCts.Token;
        ProgressBar? Bar() => LeftBody.Children.OfType<ProgressBar>().FirstOrDefault();
        void Show(string state, double p)
        {
            var refresh = state != _speechState;
            _speechState = state;
            _speechProgress = p;
            SetStatus($"{state} {p * 100:0} %");
            if (refresh && _leftTab == "subtitles") RefreshLeft();
            else if (Bar() is { } bar) bar.Value = p;
        }
        try
        {
            if (!model.Installed)
            {
                Show($"Скачивание модели «{model.Name}» ({model.SizeText})…", 0);
                await Speech.DownloadAsync(model, new Progress<double>(p => Show(_speechState, p)), ct);
            }
            Show("Распознавание речи…", 0);
            int[]? lanes = _speechLanes == "all" ? null : new[] { int.Parse(_speechLanes, CultureInfo.InvariantCulture) };
            var lines = await Speech.TranscribeAsync(_project, _sources, model, _speechLanguage, lanes,
                new Progress<double>(p => Show(_speechState, p)), ct);
            if (lines.Count == 0)
            {
                SetStatus("Речь не найдена. Попробуйте другую дорожку или точную модель.", error: true);
                return;
            }
            var old = _project.Overlays.Where(o => o.Kind == OverlayKind.Subtitle).ToList();
            var items = lines.Select(l => NewSubtitle(l.Start, l.End - l.Start, l.Text) with { Track = 0 }).ToList();
            _project.SetOverlays(_project.Overlays.Where(o => o.Kind != OverlayKind.Subtitle).Concat(items));
            SetStatus(old.Count > 0 ? $"Субтитры заменены: {items.Count} строк" : $"Распознано строк: {items.Count}");
        }
        catch (OperationCanceledException)
        {
            if (!_lifetime.IsCancellationRequested) SetStatus("Распознавание остановлено");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException
                                       or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Logger.Error("Editor: speech recognition failed", ex);
            SetStatus("Не удалось распознать речь: " + ex.Message, error: true);
        }
        finally
        {
            _speechCts.Dispose();
            _speechCts = null;
            if (!_lifetime.IsCancellationRequested && _leftTab == "subtitles") RefreshLeft();
        }
    }

    private void ReplaceSubtitles(List<Overlay> all)
    {
        _project.BeginGesture();
        foreach (var o in all.Where(o => o.Kind == OverlayKind.Subtitle)) _project.ReplaceOverlay(o, mergeUndo: true);
        RefreshLeft();
    }

    private void ImportSrt()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Субтитры", Filter = "Субтитры SubRip (*.srt)|*.srt" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            var text = File.ReadAllText(dialog.FileName);
            var items = new List<Overlay>();
            foreach (var block in Regex.Split(text.Replace("\r", ""), @"\n\s*\n"))
            {
                var lines = block.Split('\n').Where(l => l.Length > 0).ToList();
                var ti = lines.FindIndex(l => SrtTime.IsMatch(l));
                if (ti < 0) continue;
                var m = SrtTime.Match(lines[ti]);
                TimeSpan T(int k) => new TimeSpan(0, int.Parse(m.Groups[k].Value), int.Parse(m.Groups[k + 1].Value),
                    int.Parse(m.Groups[k + 2].Value), int.Parse(m.Groups[k + 3].Value.PadRight(3, '0')[..3]));
                var start = T(1);
                var end = T(5);
                var body = string.Join("\n", lines.Skip(ti + 1)).Trim();
                body = Regex.Replace(body, "<[^>]+>", "");
                if (end - start < Overlay.MinLength || body.Length == 0) continue;
                items.Add(NewSubtitle(start, end - start, body));
            }
            if (items.Count == 0)
            {
                SetStatus("В файле не нашлось строк субтитров", error: true);
                return;
            }
            _project.AddOverlays(items.Select(o => o with { Track = 0 }));
            SetStatus($"Загружено строк: {items.Count}");
            RefreshLeft();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException)
        {
            Logger.Warn($"SRT import failed: {ex.Message}");
            SetStatus("Не удалось прочитать файл субтитров: " + ex.Message, error: true);
        }
    }

    private void ExportSrt()
    {
        var subs = _project.Overlays.Where(o => o.Kind == OverlayKind.Subtitle).OrderBy(o => o.Start).ToList();
        if (subs.Count == 0) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить субтитры", Filter = "Субтитры SubRip (*.srt)|*.srt", DefaultExt = ".srt",
            FileName = $"Монтаж {DateTime.Now:yyyy-MM-dd HH-mm}.srt",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        static string F(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
        var sb = new StringBuilder();
        for (var i = 0; i < subs.Count; i++)
            sb.Append(i + 1).Append('\n').Append(F(subs[i].Start)).Append(" --> ").Append(F(subs[i].End)).Append('\n')
              .Append(subs[i].Text.Trim()).Append("\n\n");
        try
        {
            File.WriteAllText(dialog.FileName, sb.ToString(), new UTF8Encoding(false));
            SetStatus($"Субтитры сохранены: {dialog.FileName}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("Не удалось сохранить субтитры: " + ex.Message, error: true);
        }
    }

    // ================================================================ colour

    /// <summary>Clip the colour panels work on: the selected one, otherwise the one under the playhead.</summary>
    private Segment? ColorTarget()
    {
        if (SelectedSegment is { } s) return s;
        if (_project.Segments.Count == 0) return null;
        var i = _project.IndexAt(Position);
        return i >= 0 ? _project.Segments[i] : null;
    }

    private void EditColor(Func<ColorSettings, ColorSettings> change, bool tweak)
    {
        if (ColorTarget() is not { } s) return;
        var updated = s with { Look = s.Look with { Color = change(s.Look.Color) } };
        if (tweak) Tweak(() => _project.Replace(updated, mergeUndo: true));
        else
        {
            _inspectorEditing = true;
            try { _project.Replace(updated); }
            finally { _inspectorEditing = false; }
            RefreshLeft();
        }
    }

    private void ColorTargetHint(Segment s)
    {
        var i = _project.IndexOf(s.Id);
        Hint(LeftBody, SelectedSegment is null
            ? $"Фрагмент {i + 1} под курсором. Выберите другой на ленте, чтобы изменить его."
            : $"Фрагмент {i + 1} из {_project.Segments.Count}.");
    }

    private void BuildFilterPanel()
    {
        Section(LeftBody, "Фильтры");
        if (ColorTarget() is not { } s)
        {
            Hint(LeftBody, "Добавьте клип на ленту, чтобы подобрать ему фильтр.");
            return;
        }
        ColorTargetHint(s);
        _sources.TryGetValue(s.Source, out var src);
        var thumb = src is { Thumbs.Count: > 0 }
            ? src.Thumbs[(int)Math.Clamp(Math.Round((s.In.TotalSeconds + s.SourceLength.TotalSeconds / 2) / MediaSource.ThumbInterval), 0, src.Thumbs.Count - 1)]
            : null;
        UIElement Picture(string filter)
        {
            if (thumb is null) return Glyph("");
            var img = new Image { Source = thumb, Stretch = Stretch.UniformToFill };
            if (filter != "")
            {
                var fx = new GradeEffect(GradeEffect.Step.Filter) { Aspect = 16.0 / 9 };
                fx.Set(new ColorSettings { Filter = filter });
                img.Effect = fx;
            }
            return img;
        }
        var grid = TileGrid();
        Tile(grid, Picture(""), "Без фильтра", () => EditColor(c => c with { Filter = "", FilterAmount = 1 }, false), s.Look.Color.Filter == "", 120);
        foreach (var f in Catalog.Filters)
        {
            var id = f.Id;
            Tile(grid, Picture(id), f.Name, () => EditColor(c => c with { Filter = id, FilterAmount = c.Filter == id ? c.FilterAmount : 1 }, false),
                s.Look.Color.Filter == id, 120);
        }
        if (!string.IsNullOrEmpty(s.Look.Color.Filter))
        {
            SliderRow(LeftBody, "Сила фильтра", 0, 1, s.Look.Color.FilterAmount, Pct, v => EditColor(c => c with { FilterAmount = v }, true), 1);
            ActionButton(LeftBody, "Применить ко всем фрагментам", () =>
            {
                var c = s.Look.Color;
                _project.ReplaceAll(x => x with { Look = x.Look with { Color = x.Look.Color with { Filter = c.Filter, FilterAmount = c.FilterAmount } } });
                SetStatus("Фильтр применён ко всем фрагментам");
            }, ghost: true);
        }
    }

    private void BuildAdjustPanel()
    {
        Section(LeftBody, "Корректирующий слой");
        Hint(LeftBody, "Слой на дорожке наложений меняет цвет всего, что под ним, на своём отрезке времени.");
        ActionButton(LeftBody, "Добавить корректирующий слой", () => AddOverlayItem(
            new Overlay(Guid.NewGuid(), OverlayKind.Effect, 0, PlacementStart(), TimeSpan.FromSeconds(5)) { Effect = "grade" },
            "Корректирующий слой добавлен. Настройте цвет справа"));
        Section(LeftBody, "Коррекция цвета фрагмента", 16);
        if (ColorTarget() is not { } s)
        {
            Hint(LeftBody, "Добавьте клип на ленту, чтобы настроить его цвет.");
            return;
        }
        ColorTargetHint(s);
        BuildColorControls(LeftBody, s.Look.Color, c => EditColor(_ => c, true), c => EditColor(_ => c, false));
        ActionButton(LeftBody, "Применить ко всем фрагментам", () =>
        {
            var c = (ColorTarget() ?? s).Look.Color;
            _project.ReplaceAll(x => x with { Look = x.Look with { Color = c } });
            SetStatus("Цвет применён ко всем фрагментам");
        }, ghost: true);
    }
}
