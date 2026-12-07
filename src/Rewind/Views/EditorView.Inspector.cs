using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Rewind.Editing;
using Rewind.Utilities;

namespace Rewind.Views;

/// <summary>The properties panel on the right: tabs and controls for whatever is selected on the timeline.</summary>
public partial class EditorView
{
    private bool _inspectorEditing;
    private string _inspectorKind = "";
    private Guid? _inspectorFor;
    private readonly Dictionary<string, string> _inspectorTab = new();

    private void OnSelectionChanged()
    {
        _stage.SelectOverlay(SelectedOverlay?.Id);
        _gesture = false;
        UpdateUi(Position);
        RefreshInspector(force: true);
        RefreshLeft();
    }

    /// <summary>Rebuilds the properties panel unless the change came from the panel itself.</summary>
    private void RefreshInspector(bool force = false)
    {
        if (_inspectorEditing && !force) return;
        UpdateInspector();
        if (!_inspectorEditing) RefreshLeft();
    }

    private void UpdateInspector()
    {
        var seg = SelectedSegment;
        var ov = SelectedOverlay;
        var kind = seg is not null ? "clip" : ov is null ? "none" : ov.Kind switch
        {
            OverlayKind.Text or OverlayKind.Subtitle => "text",
            OverlayKind.Sticker => "sticker",
            OverlayKind.Audio => "audio",
            _ => "effect",
        };
        string[] tabs = kind switch
        {
            "clip" => new[] { "Видео", "Маска", "Звук", "Скорость", "Анимация", "Коррекция" },
            "text" => new[] { "Текст", "Анимация" },
            "sticker" => new[] { "Стикер", "Анимация" },
            "effect" => new[] { "Эффект" },
            "audio" => new[] { "Звук", "Голос" },
            _ => Array.Empty<string>(),
        };
        if (!_inspectorTab.TryGetValue(kind, out var tab) || !tabs.Contains(tab)) tab = tabs.FirstOrDefault() ?? "";
        _inspectorTab[kind] = tab;

        var scroll = InspectorScroll.VerticalOffset;
        var same = _inspectorKind == kind && _inspectorFor == (seg?.Id ?? ov?.Id);
        _inspectorKind = kind;
        _inspectorFor = seg?.Id ?? ov?.Id;

        InspectorTabs.Children.Clear();
        foreach (var t in tabs)
        {
            var name = t;
            var rb = new RadioButton
            {
                Style = (Style)FindResource("InspectorTab"), Content = t, GroupName = "inspector", Height = 44,
                IsChecked = t == tab,
            };
            rb.Checked += (_, _) =>
            {
                _inspectorTab[kind] = name;
                UpdateInspector();
            };
            InspectorTabs.Children.Add(rb);
        }
        InspectorTitle.Visibility = tabs.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        InspectorBody.Children.Clear();
        switch (kind)
        {
            case "clip": BuildClipInspector(seg!, tab); break;
            case "text": BuildTextInspector(ov!, tab); break;
            case "sticker": BuildStickerInspector(ov!, tab); break;
            case "effect": BuildEffectInspector(ov!); break;
            case "audio": BuildAudioInspector(ov!, tab); break;
            default: BuildOverview(); break;
        }
        if (same) InspectorScroll.ScrollToVerticalOffset(scroll);
    }

    // ================================================================ building blocks

    private FontFamily IconFont => (FontFamily)FindResource("IconFont");
    private FontFamily MonoFont => (FontFamily)FindResource("MonoFont");

    private void Section(Panel host, string title, double top = 16)
    {
        host.Children.Add(new TextBlock
        {
            Text = title, FontSize = 13, FontWeight = FontWeights.Medium, Margin = new Thickness(0, host.Children.Count == 0 ? 0 : top, 0, 8),
        });
    }

    private void Hint(Panel host, string text) => host.Children.Add(new TextBlock
    {
        Text = text, Style = (Style)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 0, 0, 8),
        TextWrapping = TextWrapping.Wrap,
    });

    /// <summary>Label, value and slider; double-click on the slider resets it.</summary>
    private Slider SliderRow(Panel host, string label, double min, double max, double value, Func<double, string> format,
        Action<double> changed, double reset, Brush? color = null)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var name = new TextBlock { Text = label, FontSize = 13, Foreground = Res("MutedBrush") };
        var val = new TextBlock { Text = format(value), FontSize = 12, FontFamily = MonoFont };
        var slider = new Slider
        {
            Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Focusable = false,
            Margin = new Thickness(0, 4, 0, 0), ToolTip = "Двойной щелчок — сбросить",
        };
        if (color is not null) slider.Foreground = color;
        Grid.SetColumn(val, 1);
        Grid.SetRow(slider, 1);
        Grid.SetColumnSpan(slider, 2);
        row.Children.Add(name);
        row.Children.Add(val);
        row.Children.Add(slider);
        slider.ValueChanged += (_, e) =>
        {
            val.Text = format(e.NewValue);
            changed(e.NewValue);
        };
        slider.MouseDoubleClick += (_, _) => slider.Value = reset;
        host.Children.Add(row);
        return slider;
    }

    private static string Pct(double v) => $"{Math.Round(v * 100):0} %";
    private static string Signed(double v) => v == 0 ? "0" : $"{(v > 0 ? "+" : "−")}{Math.Abs(Math.Round(v * 100)):0}";
    private static string Sec(double v) => v.ToString("0.0", Ru) + " с";
    private static string Deg(double v) => $"{Math.Round(v):0}°";

    /// <summary>Row of small choice buttons; the selected one is highlighted.</summary>
    private void Chips(Panel host, IEnumerable<(string Id, string Name)> items, string selected, Action<string> pick)
    {
        var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var (id, name) in items)
        {
            var b = new Button
            {
                Content = name, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 6), Focusable = false,
                FontSize = 12,
            };
            if (id == selected)
            {
                b.Background = Res("AccentSoftBrush");
                b.BorderBrush = Res("AccentBrush");
            }
            var pickId = id;
            b.Click += (_, _) => pick(pickId);
            wrap.Children.Add(b);
        }
        host.Children.Add(wrap);
    }

    private void Swatches(Panel host, string selected, Action<string> pick, bool allowNone)
    {
        var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var items = (allowNone ? new[] { "" } : Array.Empty<string>()).Concat(Catalog.Palette);
        foreach (var hex in items)
        {
            var color = hex;
            var on = string.Equals(hex, selected, StringComparison.OrdinalIgnoreCase)
                     || (hex.Length == 7 && selected.Length == 9 && selected.EndsWith(hex[1..], StringComparison.OrdinalIgnoreCase));
            var swatch = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 6, 6),
                BorderThickness = new Thickness(on ? 2 : 1), Cursor = Cursors.Hand,
                BorderBrush = on ? Res("TextBrush") : Res("LineBrush"),
                Background = hex == "" ? Brushes.Transparent : (Brush)new BrushConverter().ConvertFromString(hex)!,
                ToolTip = hex == "" ? "Нет" : hex,
            };
            if (hex == "")
                swatch.Child = new Line { X1 = 5, Y1 = 19, X2 = 19, Y2 = 5, Stroke = Res("MutedBrush"), StrokeThickness = 1.5 };
            swatch.MouseLeftButtonUp += (_, _) => pick(color);
            wrap.Children.Add(swatch);
        }
        host.Children.Add(wrap);
    }

    private void ToggleRow(Panel host, string label, bool value, Action<bool> changed)
    {
        var cb = new CheckBox
        {
            Style = (Style)FindResource("Switch"), Content = label, IsChecked = value, Focusable = false,
            Margin = new Thickness(0, 0, 0, 10),
        };
        cb.Click += (_, _) => changed(cb.IsChecked == true);
        host.Children.Add(cb);
    }

    private Button ActionButton(Panel host, string text, Action click, bool ghost = false)
    {
        var b = new Button { Content = text, Focusable = false, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 8, 8) };
        if (ghost) b.Style = (Style)FindResource("GhostButton");
        b.Click += (_, _) => click();
        host.Children.Add(b);
        return b;
    }

    // ================================================================ nothing selected

    private void BuildOverview()
    {
        var p = InspectorBody;
        var n = _project.Segments.Count;
        var d = _project.Duration;
        Hint(p, n == 0
            ? "Лента пуста. Добавьте клипы из панели «Медиа» или перетащите файлы в окно."
            : $"{n} {TimeFormat.Plural(n, "фрагмент", "фрагмента", "фрагментов")}, {_project.Overlays.Count} " +
              $"{TimeFormat.Plural(_project.Overlays.Count, "элемент", "элемента", "элементов")} на слоях, " +
              $"длительность {TimeFormat.ClockPrecise(d)}, кадр {_stage.FrameWidth}×{_stage.FrameHeight}. " +
              "Выберите фрагмент или элемент на ленте, чтобы изменить его.");

        Section(p, "Управление", 20);
        (string Key, string What)[] keys =
        {
            ("Пробел", "Воспроизведение и пауза"),
            ("S", "Разрезать по курсору"),
            ("T", "Добавить текст"),
            ("Ctrl+D", "Дублировать выбранное"),
            ("Delete", "Удалить выбранное"),
            ("Ctrl+Z", "Отменить действие"),
            ("← →", "Шаг 1 с, с Shift — 5 с"),
            ("↑ ↓", "К соседнему стыку"),
            ("Ctrl+колесо", "Масштаб ленты"),
        };
        foreach (var (key, what) in keys)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            row.Children.Add(new Border
            {
                Style = (Style)FindResource("Keycap"),
                Child = new TextBlock { Text = key, Style = (Style)FindResource("KeyText") },
            });
            row.Children.Add(new TextBlock { Text = what, FontSize = 13, Foreground = Res("MutedBrush"),
                                             VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            p.Children.Add(row);
        }
        Hint(p, "Перетащите фрагмент, чтобы переставить его, или потяните за край, чтобы укоротить. " +
                "Текст и стикеры можно двигать прямо в кадре.");
    }

    // ================================================================ clip

    private void BuildClipInspector(Segment s, string tab)
    {
        var p = InspectorBody;
        var i = _project.IndexOf(s.Id);
        _sources.TryGetValue(s.Source, out var src);
        var header = new TextBlock
        {
            Text = $"Фрагмент {i + 1} из {_project.Segments.Count} · {src?.Title ?? System.IO.Path.GetFileNameWithoutExtension(s.Source)}",
            Style = (Style)FindResource("Muted"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 0, 0, 12), ToolTip = s.Source,
        };
        p.Children.Add(header);

        switch (tab)
        {
            case "Видео":
            {
                var local = ClipLocal(s);
                var now = s.Look.Keys.Count > 0 ? Keys.At(s.Look.Keys, local)
                    : new Keyframe(local, s.Look.Scale, s.Look.X, s.Look.Y, s.Look.Rotation, s.Look.Opacity);
                Section(p, "Положение в кадре");
                SliderRow(p, "Масштаб", 0.1, 4, now.Scale, Pct, v => EditSegment(x => PlaceClip(x, k => k with { Scale = v }), true), 1);
                SliderRow(p, "По горизонтали", -1, 1, now.X, Signed, v => EditSegment(x => PlaceClip(x, k => k with { X = v }), true), 0);
                SliderRow(p, "По вертикали", -1, 1, now.Y, Signed, v => EditSegment(x => PlaceClip(x, k => k with { Y = v }), true), 0);
                SliderRow(p, "Поворот", -180, 180, now.Rotation, Deg, v => EditSegment(x => PlaceClip(x, k => k with { Rotation = v }), true), 0);
                SliderRow(p, "Непрозрачность", 0, 1, now.Opacity, Pct, v => EditSegment(x => PlaceClip(x, k => k with { Opacity = v }), true), 1);
                ToggleRow(p, "Отразить по горизонтали", s.Look.FlipH, v => EditSegment(x => x with { Look = x.Look with { FlipH = v } }));
                ActionButton(p, "Сбросить положение", () => EditSegment(x => x with
                {
                    Look = x.Look with { Scale = 1, X = 0, Y = 0, Rotation = 0, Opacity = 1, FlipH = false, Keys = Array.Empty<Keyframe>() },
                }), ghost: true);
                BuildKeyControls(p, s.Look.Keys, local, now,
                    keys => EditSegment(x => x with { Look = x.Look with { Keys = keys } }));
                break;
            }

            case "Маска":
                Section(p, "Кадрирование");
                SliderRow(p, "Слева", 0, 0.45, s.Look.CropL, Pct, v => EditSegment(x => x with { Look = x.Look with { CropL = v } }, true), 0);
                SliderRow(p, "Сверху", 0, 0.45, s.Look.CropT, Pct, v => EditSegment(x => x with { Look = x.Look with { CropT = v } }, true), 0);
                SliderRow(p, "Справа", 0, 0.45, s.Look.CropR, Pct, v => EditSegment(x => x with { Look = x.Look with { CropR = v } }, true), 0);
                SliderRow(p, "Снизу", 0, 0.45, s.Look.CropB, Pct, v => EditSegment(x => x with { Look = x.Look with { CropB = v } }, true), 0);
                Section(p, "Маска", 12);
                Chips(p, new[] { ("", "Нет") }.Concat(Catalog.Masks.Select(m => (m.Id, m.Name))), s.Look.Mask,
                    id => EditSegment(x => x with { Look = x.Look with { Mask = id } }));
                if (!string.IsNullOrEmpty(s.Look.Mask))
                {
                    SliderRow(p, "Центр по горизонтали", 0, 1, s.Look.MaskX, v => Signed(v - 0.5), v => EditSegment(x => x with { Look = x.Look with { MaskX = v } }, true), 0.5);
                    SliderRow(p, "Центр по вертикали", 0, 1, s.Look.MaskY, v => Signed(v - 0.5), v => EditSegment(x => x with { Look = x.Look with { MaskY = v } }, true), 0.5);
                    SliderRow(p, "Размер", 0.05, 1.5, s.Look.MaskSize, Pct, v => EditSegment(x => x with { Look = x.Look with { MaskSize = v } }, true), 0.6);
                    SliderRow(p, "Поворот", -180, 180, s.Look.MaskRotation, Deg, v => EditSegment(x => x with { Look = x.Look with { MaskRotation = v } }, true), 0);
                    SliderRow(p, "Растушёвка", 0, 1, s.Look.MaskFeather, Pct, v => EditSegment(x => x with { Look = x.Look with { MaskFeather = v } }, true), 0);
                    ToggleRow(p, "Инвертировать", s.Look.MaskInvert, v => EditSegment(x => x with { Look = x.Look with { MaskInvert = v } }));
                    Hint(p, "Под маской видно то, что лежит ниже: чёрный фон или соседний клип во время перехода.");
                }
                break;

            case "Звук":
                Section(p, "Громкость во фрагменте");
                for (var lane = 0; lane < Lanes.Count; lane++)
                {
                    var l = lane;
                    var has = src is not null && Lanes.StreamFor(l, src.Info.AudioStreams.Count) >= 0;
                    var slider = SliderRow(p, Lanes.Names[l], 0, 2, s.Gain(l), Pct, v => EditSegment(x => x.WithGain(l, v), true), 1,
                        Res(Lanes.BrushKeys[l]));
                    ((FrameworkElement)slider.Parent).IsEnabled = has;
                    ((FrameworkElement)slider.Parent).Opacity = has ? 1 : 0.45;
                }
                Section(p, "Плавность", 12);
                var max = Math.Max(0.1, s.Length.TotalSeconds / 2);
                SliderRow(p, "Нарастание", 0, Math.Min(5, max), s.FadeIn, Sec, v => EditSegment(x => x with { FadeIn = v }, true), 0);
                SliderRow(p, "Затухание", 0, Math.Min(5, max), s.FadeOut, Sec, v => EditSegment(x => x with { FadeOut = v }, true), 0);
                BuildSoundFx(p, s.Sound, fx => EditSegment(x => x with { Sound = fx }), fx => EditSegment(x => x with { Sound = fx }, true));
                ActionButton(p, "Перенести звук на отдельную дорожку", ExtractAudio, ghost: true);
                break;

            case "Скорость":
                Section(p, "Скорость воспроизведения");
                Hint(p, $"Длительность на ленте: {TimeFormat.ClockPrecise(s.Length)} из {TimeFormat.ClockPrecise(s.SourceLength)} исходных. Голос сохраняет высоту тона.");
                Chips(p, new[] { 0.25, 0.5, 0.75, 1, 1.5, 2, 3, 4 }.Select(v => (v.ToString("0.##", Ru), v.ToString("0.##", Ru) + "×")),
                    s.Speed.ToString("0.##", Ru), id => EditSegment(x => x with { Speed = double.Parse(id, Ru) }));
                SliderRow(p, "Точно", 0.25, 4, s.Speed, v => v.ToString("0.00", Ru) + "×",
                    v => EditSegment(x => x with { Speed = Math.Round(v, 2) }, true), 1);
                ToggleRow(p, "Менять высоту голоса вместе со скоростью", !s.Sound.KeepPitch,
                    v => EditSegment(x => x with { Sound = x.Sound with { KeepPitch = !v } }));
                break;

            case "Анимация":
                BuildAnimationControls(p, s.Look.AnimIn, s.Look.AnimInSec, s.Look.AnimOut, s.Look.AnimOutSec, s.Length.TotalSeconds,
                    (id, sec) => EditSegment(x => x with { Look = x.Look with { AnimIn = id, AnimInSec = sec } }),
                    (id, sec) => EditSegment(x => x with { Look = x.Look with { AnimOut = id, AnimOutSec = sec } }),
                    (inSec, outSec) => EditSegment(x => x with { Look = x.Look with { AnimInSec = inSec, AnimOutSec = outSec } }, true),
                    s.Look.Combo, id => EditSegment(x => x with { Look = x.Look with { Combo = id } }));
                if (i > 0)
                {
                    Section(p, "Переход из предыдущего фрагмента", 20);
                    Chips(p, new[] { ("", "Нет") }.Concat(Catalog.Transitions.Select(t => (t.Id, t.Name))), s.Look.Transition,
                        id => EditSegment(x => x with { Look = x.Look with { Transition = id } }));
                    if (!string.IsNullOrEmpty(s.Look.Transition))
                        SliderRow(p, "Длительность перехода", 0.2, 3, s.Look.TransitionSec, Sec,
                            v => EditSegment(x => x with { Look = x.Look with { TransitionSec = v } }, true), 0.8);
                }
                break;

            case "Коррекция":
                BuildColorControls(p, s.Look.Color, c => EditSegment(x => x with { Look = x.Look with { Color = c } }, true),
                    c => EditSegment(x => x with { Look = x.Look with { Color = c } }));
                ActionButton(p, "Применить ко всем фрагментам", () =>
                {
                    var c = s.Look.Color;
                    _project.ReplaceAll(x => x with { Look = x.Look with { Color = c } });
                    SetStatus("Цвет применён ко всем фрагментам");
                }, ghost: true);
                break;
        }
    }

    private void BuildAnimationControls(Panel p, string animIn, double inSec, string animOut, double outSec, double len,
        Action<string, double> setIn, Action<string, double> setOut, Action<double, double> setDurations,
        string combo = "", Action<string>? setCombo = null)
    {
        if (setCombo is not null)
        {
            Section(p, "Комбо: движение всё время");
            Chips(p, new[] { ("", "Нет") }.Concat(Catalog.Combos.Select(c => (c.Id, c.Name))), combo, setCombo);
        }
        var items = new[] { ("", "Нет") }.Concat(Catalog.Animations.Select(a => (a.Id, a.Name))).ToList();
        Section(p, "Появление");
        Chips(p, items, animIn, id => setIn(id, inSec));
        if (!string.IsNullOrEmpty(animIn))
            SliderRow(p, "Длительность", 0.1, Math.Max(0.2, Math.Min(5, len)), inSec, Sec, v => setDurations(v, outSec), 0.6);
        Section(p, "Исчезновение", 12);
        Chips(p, items, animOut, id => setOut(id, outSec));
        if (!string.IsNullOrEmpty(animOut))
            SliderRow(p, "Длительность", 0.1, Math.Max(0.2, Math.Min(5, len)), outSec, Sec, v => setDurations(inSec, v), 0.6);
    }

    /// <summary>Filter strength and manual correction; used by the properties panel and the left "Коррекция" tab.</summary>
    private void BuildColorControls(Panel p, ColorSettings c, Action<ColorSettings> tweak, Action<ColorSettings> set,
        Func<ColorSettings>? latest = null)
    {
        ColorSettings Latest(ColorSettings fallback) => latest?.Invoke() ?? this.Latest(fallback);
        if (!string.IsNullOrEmpty(c.Filter))
        {
            Section(p, $"Фильтр «{Catalog.Filter(c.Filter)?.Name ?? c.Filter}»");
            SliderRow(p, "Сила", 0, 1, c.FilterAmount, Pct, v => tweak(Latest(c) with { FilterAmount = v }), 1);
            ActionButton(p, "Убрать фильтр", () => set(c with { Filter = "", FilterAmount = 1 }), ghost: true);
        }
        Section(p, "Свет", 12);
        SliderRow(p, "Яркость", -1, 1, c.Brightness, Signed, v => tweak(Latest(c) with { Brightness = v }), 0);
        SliderRow(p, "Контраст", -1, 1, c.Contrast, Signed, v => tweak(Latest(c) with { Contrast = v }), 0);
        SliderRow(p, "Светлые участки", -1, 1, c.Highlights, Signed, v => tweak(Latest(c) with { Highlights = v }), 0);
        SliderRow(p, "Тени", -1, 1, c.Shadows, Signed, v => tweak(Latest(c) with { Shadows = v }), 0);
        Section(p, "Цвет", 12);
        SliderRow(p, "Насыщенность", -1, 1, c.Saturation, Signed, v => tweak(Latest(c) with { Saturation = v }), 0);
        SliderRow(p, "Температура", -1, 1, c.Temperature, Signed, v => tweak(Latest(c) with { Temperature = v }), 0);
        SliderRow(p, "Оттенок", -1, 1, c.Tint, Signed, v => tweak(Latest(c) with { Tint = v }), 0);
        Section(p, "Эффекты", 12);
        SliderRow(p, "Выцветание", 0, 1, c.Fade, Pct, v => tweak(Latest(c) with { Fade = v }), 0);
        SliderRow(p, "Виньетка", 0, 1, c.Vignette, Pct, v => tweak(Latest(c) with { Vignette = v }), 0);
        ActionButton(p, "Сбросить коррекцию", () => set(ColorSettings.None with { Filter = c.Filter, FilterAmount = c.FilterAmount }), ghost: true);
    }

    /// <summary>The colour of the clip being edited as it is now (sliders fire after earlier edits landed).</summary>
    private ColorSettings Latest(ColorSettings fallback) => ColorTarget()?.Look.Color ?? fallback;

    // ================================================================ text and subtitles

    private void BuildTextInspector(Overlay o, string tab)
    {
        var p = InspectorBody;
        if (tab == "Анимация")
        {
            BuildOverlayAnimation(p, o);
            return;
        }
        Section(p, o.Kind == OverlayKind.Subtitle ? "Строка субтитров" : "Текст");
        var box = new TextBox
        {
            Text = o.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64, FontSize = 14,
            Margin = new Thickness(0, 0, 0, 12), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        box.TextChanged += (_, _) => EditOverlay(x => x with { Text = box.Text }, true);
        p.Children.Add(box);

        Section(p, "Стиль", 4);
        Chips(p, Catalog.TextStyles.Select(s => (s.Id, s.Name)), "", id =>
        {
            var style = Catalog.TextStyles.First(s => s.Id == id);
            EditOverlay(x => style.Apply(x));
        });

        Section(p, "Шрифт", 8);
        var fonts = new ComboBox { Margin = new Thickness(0, 0, 0, 10), Focusable = false, ItemsSource = Catalog.Fonts, SelectedItem = o.Font };
        if (!Catalog.Fonts.Contains(o.Font)) fonts.Text = o.Font;
        fonts.SelectionChanged += (_, _) => { if (fonts.SelectedItem is string f) EditOverlay(x => x with { Font = f }); };
        p.Children.Add(fonts);
        SliderRow(p, "Размер", 16, 240, o.Size, v => $"{Math.Round(v):0}", v => EditOverlay(x => x with { Size = Math.Round(v) }, true), 72);
        var styleRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        p.Children.Add(styleRow);
        ToggleRow(p, "Жирный", o.Bold, v => EditOverlay(x => x with { Bold = v }));
        ToggleRow(p, "Курсив", o.Italic, v => EditOverlay(x => x with { Italic = v }));

        Section(p, "Цвет текста", 8);
        Swatches(p, o.Fill, hex => EditOverlay(x => x with { Fill = hex }), allowNone: false);
        Section(p, "Обводка", 8);
        Swatches(p, o.StrokeWidth > 0 ? o.Stroke : "", hex => EditOverlay(x => hex == ""
            ? x with { StrokeWidth = 0 }
            : x with { Stroke = hex, StrokeWidth = x.StrokeWidth > 0 ? x.StrokeWidth : 6 }), allowNone: true);
        if (o.StrokeWidth > 0)
            SliderRow(p, "Толщина обводки", 1, 16, o.StrokeWidth, v => $"{Math.Round(v):0}", v => EditOverlay(x => x with { StrokeWidth = Math.Round(v) }, true), 6);
        Section(p, "Плашка", 8);
        Swatches(p, o.Plate, hex => EditOverlay(x => x with { Plate = hex == "" ? "" : "#E6" + hex[1..] }), allowNone: true);
        ToggleRow(p, "Тень", o.Shadow, v => EditOverlay(x => x with { Shadow = v }));

        BuildPlacement(p, o);
    }

    private void BuildPlacement(Panel p, Overlay o)
    {
        var local = Math.Clamp((Position - o.Start).TotalSeconds, 0, o.Length.TotalSeconds);
        var now = o.Keys.Count > 0 ? Keys.At(o.Keys, local) : new Keyframe(local, o.Scale, o.X, o.Y, o.Rotation, o.Opacity);
        Section(p, "Положение", 12);
        SliderRow(p, "Масштаб", 0.1, 4, now.Scale, Pct, v => EditOverlay(x => PlaceOverlay(x, k => k with { Scale = v }), true), 1);
        SliderRow(p, "По горизонтали", 0, 1, now.X, v => Signed(v - 0.5), v => EditOverlay(x => PlaceOverlay(x, k => k with { X = v }), true), 0.5);
        SliderRow(p, "По вертикали", 0, 1, now.Y, v => Signed(v - 0.5), v => EditOverlay(x => PlaceOverlay(x, k => k with { Y = v }), true), 0.5);
        SliderRow(p, "Поворот", -180, 180, now.Rotation, Deg, v => EditOverlay(x => PlaceOverlay(x, k => k with { Rotation = v }), true), 0);
        SliderRow(p, "Непрозрачность", 0, 1, now.Opacity, Pct, v => EditOverlay(x => PlaceOverlay(x, k => k with { Opacity = v }), true), 1);
        Hint(p, "Элемент можно перетащить прямо в кадре просмотра.");
        BuildKeyControls(p, o.Keys, local, now, keys => EditOverlay(x => x with { Keys = keys }));
    }

    // ================================================================ keyframes

    private double ClipLocal(Segment s) =>
        Math.Clamp((Position - _project.StartOf(_project.IndexOf(s.Id))).TotalSeconds, 0, s.Length.TotalSeconds);

    /// <summary>Changes the clip's placement: the keyframe at the playhead when it has keyframes, else the fixed values.</summary>
    private Segment PlaceClip(Segment x, Func<Keyframe, Keyframe> change)
    {
        var l = x.Look;
        if (l.Keys.Count == 0)
        {
            var k = change(new Keyframe(0, l.Scale, l.X, l.Y, l.Rotation, l.Opacity));
            return x with { Look = l with { Scale = k.Scale, X = k.X, Y = k.Y, Rotation = k.Rotation, Opacity = k.Opacity } };
        }
        var local = ClipLocal(x);
        return x with { Look = l with { Keys = Keys.Upsert(l.Keys, change(Keys.At(l.Keys, local) with { Time = local })) } };
    }

    private Overlay PlaceOverlay(Overlay x, Func<Keyframe, Keyframe> change)
    {
        if (x.Keys.Count == 0)
        {
            var k = change(new Keyframe(0, x.Scale, x.X, x.Y, x.Rotation, x.Opacity));
            return x with { Scale = k.Scale, X = k.X, Y = k.Y, Rotation = k.Rotation, Opacity = k.Opacity };
        }
        var local = Math.Clamp((Position - x.Start).TotalSeconds, 0, x.Length.TotalSeconds);
        return x with { Keys = Keys.Upsert(x.Keys, change(Keys.At(x.Keys, local) with { Time = local })) };
    }

    private void BuildKeyControls(Panel p, IReadOnlyList<Keyframe> keys, double local, Keyframe now, Action<IReadOnlyList<Keyframe>> set)
    {
        Section(p, "Ключевые кадры", 16);
        Hint(p, keys.Count == 0
            ? "Поставьте кадр, переместите курсор, измените положение: между кадрами движение рассчитается плавно."
            : $"Кадров: {keys.Count}. Изменения в положении записываются в кадр под курсором.");
        var row = new WrapPanel();
        p.Children.Add(row);
        if (Keys.HasKeyAt(keys, local))
            ActionButton(row, "Убрать кадр здесь", () => set(Keys.RemoveAt(keys, local)));
        else
            ActionButton(row, "\u25C6  Поставить кадр", () => set(Keys.Upsert(keys, now with { Time = local })));
        if (keys.Count > 0)
            ActionButton(row, "Убрать все", () => set(Array.Empty<Keyframe>()), ghost: true);
    }

    private void BuildOverlayAnimation(Panel p, Overlay o) =>
        BuildAnimationControls(p, o.AnimIn, o.AnimInSec, o.AnimOut, o.AnimOutSec, o.Length.TotalSeconds,
            (id, sec) => EditOverlay(x => x with { AnimIn = id, AnimInSec = sec }),
            (id, sec) => EditOverlay(x => x with { AnimOut = id, AnimOutSec = sec }),
            (inSec, outSec) => EditOverlay(x => x with { AnimInSec = inSec, AnimOutSec = outSec }, true),
            o.Combo, id => EditOverlay(x => x with { Combo = id }));

    // ================================================================ stickers and effects

    private void BuildStickerInspector(Overlay o, string tab)
    {
        var p = InspectorBody;
        if (tab == "Анимация")
        {
            BuildOverlayAnimation(p, o);
            return;
        }
        Section(p, "Стикер");
        Chips(p, Catalog.Stickers.Select(s => (s.Id, s.Name)), string.IsNullOrEmpty(o.ImagePath) ? o.Sticker : "",
            id => EditOverlay(x => x with { Sticker = id, ImagePath = "" }));
        BuildPlacement(p, o);
    }

    private static readonly (double Pitch, string Name)[] Voices =
    {
        (0, "Обычный"), (-8, "Великан"), (-4, "Низкий"), (4, "Высокий"), (8, "Бурундук"), (12, "Гелий"),
    };

    /// <summary>Voice pitch, noise reduction and loudness: shared by clips and sound items.</summary>
    private void BuildSoundFx(Panel p, SoundFx fx, Action<SoundFx> set, Action<SoundFx> tweak)
    {
        Section(p, "Обработка", 12);
        ToggleRow(p, "Уменьшить шум", fx.Denoise, v => set(fx with { Denoise = v }));
        ToggleRow(p, "Выровнять громкость", fx.Normalize, v => set(fx with { Normalize = v }));
        Section(p, "Изменение голоса", 8);
        Chips(p, Voices.Select(v => (v.Pitch.ToString(Ru), v.Name)), fx.Pitch.ToString(Ru),
            id => set(fx with { Pitch = double.Parse(id, Ru) }));
        SliderRow(p, "Высота тона", -12, 12, fx.Pitch, v => $"{(v > 0 ? "+" : "")}{Math.Round(v):0} пт",
            v => tweak(fx with { Pitch = Math.Round(v) }), 0);
        Hint(p, "Обработка готовится в фоне за пару секунд; до этого фрагмент играет без звука.");
    }

    private void BuildAudioInspector(Overlay o, string tab)
    {
        var p = InspectorBody;
        p.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(o.Title) ? System.IO.Path.GetFileName(o.AudioPath) : o.Title,
            Style = (Style)FindResource("Muted"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 0, 0, 12), ToolTip = o.AudioPath,
        });
        if (tab == "Голос")
        {
            BuildSoundFx(p, o.Sound, fx => EditOverlay(x => x with { Sound = fx }), fx => EditOverlay(x => x with { Sound = fx }, true));
            return;
        }
        Section(p, "Громкость");
        SliderRow(p, "Громкость", 0, 2, o.Volume, Pct, v => EditOverlay(x => x with { Volume = v }, true), 1);
        var max = Math.Max(0.1, Math.Min(10, o.Length.TotalSeconds / 2));
        SliderRow(p, "Нарастание", 0, max, o.FadeIn, Sec, v => EditOverlay(x => x with { FadeIn = v }, true), 0);
        SliderRow(p, "Затухание", 0, max, o.FadeOut, Sec, v => EditOverlay(x => x with { FadeOut = v }, true), 0);
        Section(p, "Музыка");
        ToggleRow(p, "Приглушать под голос", o.Duck, v => EditOverlay(x => x with { Duck = v }));
        Hint(p, "Музыка становится тише, когда говорит микрофон или голосовой чат. Слышно в сохранённом видео");
        ActionButton(p, "Отметить доли метками", () => _ = MarkBeatsAsync(o));
        Hint(p, "Края клипов и разрезы прилипают к меткам, так склейки попадают в ритм");
        Hint(p, "Потяните края на дорожке, чтобы укоротить звук. Левый край сдвигает и начало внутри файла.");
    }

    private void BuildEffectInspector(Overlay o)
    {
        var p = InspectorBody;
        if (o.Effect == "grade")
        {
            Section(p, "Корректирующий слой");
            Hint(p, "Цвет меняется у всего, что идёт под слоем, пока длится его отрезок.");
            Section(p, "Фильтр", 8);
            Chips(p, new[] { ("", "Нет") }.Concat(Catalog.Filters.Select(f => (f.Id, f.Name))), o.Color.Filter,
                id => EditOverlay(x => x with { Color = x.Color with { Filter = id, FilterAmount = 1 } }));
            BuildColorControls(p, o.Color, c => EditOverlay(x => x with { Color = c }, true), c => EditOverlay(x => x with { Color = c }),
                () => SelectedOverlay?.Color ?? o.Color);
            return;
        }
        Section(p, "Эффект");
        Chips(p, Catalog.Effects.Select(e => (e.Id, e.Name)), o.Effect, id => EditOverlay(x => x with { Effect = id }));
        if (Catalog.Effects.FirstOrDefault(e => e.Id == o.Effect) is { } def) Hint(p, def.Hint);
        if (o.Effect != "mirror")
            SliderRow(p, "Сила", 0.05, 1, o.Intensity, Pct, v => EditOverlay(x => x with { Intensity = v }, true), 0.5);
        Hint(p, "Эффект действует на видео под ним, пока идёт его отрезок на слое. Потяните края, чтобы изменить время.");
    }
}
