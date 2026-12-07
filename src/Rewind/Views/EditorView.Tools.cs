using System.Windows;
using System.Windows.Controls;
using Rewind.Editing;
using Rewind.Utilities;

namespace Rewind.Views;

/// <summary>"Приёмы" tab: templates, automatic edits, zoom on a moment, freeze frame with a caption, text to speech.</summary>
public partial class EditorView
{
    // Tool settings live here so rebuilding the panel after an edit keeps them.
    private double _pauseDb = -42;
    private double _pauseMin = 0.8;
    private int _momentCount = 6;
    private double _momentLength = 6;
    private double _zoom = 1.6;
    private string _freezeText = "Вот это момент";
    private double _freezeSec = 2.5;
    private string _ttsText = "";
    private string? _ttsVoice;
    private double _ttsRate = 1;
    private bool _ttsBusy;

    private void BuildToolsPanel()
    {
        var p = LeftBody;

        Section(p, "Шаблоны");
        Hint(p, "Готовые заготовки: собирают монтаж и выставляют формат сохранения");
        ActionButton(p, "Шортс с субтитрами", ApplyShortsTemplate);
        ActionButton(p, "Нарезка для Discord", () => ApplyHighlightTemplate(5, 6, "discord", title: null));
        ActionButton(p, "Хайлайт с заставкой", () => ApplyHighlightTemplate(_momentCount, _momentLength, "youtube", title: "Лучшие моменты"));

        Section(p, "Удаление пауз", 20);
        Hint(p, "Вырезает места, где ничего не слышно ни на одной дорожке");
        SliderRow(p, "Тишина ниже", -60, -20, _pauseDb, v => $"{v:0} дБ", v => _pauseDb = v, -42);
        SliderRow(p, "Пауза дольше", 0.3, 3, _pauseMin, Sec, v => _pauseMin = v, 0.8);
        ActionButton(p, "В выбранном клипе", () => RemovePauses(selectedOnly: true));
        ActionButton(p, "Во всех клипах", () => RemovePauses(selectedOnly: false), ghost: true);

        Section(p, "Лучшие моменты", 20);
        Hint(p, "Самые громкие места и ваши метки из всех клипов монтажа. Лента заменяется нарезкой, отменить можно через Ctrl+Z");
        SliderRow(p, "Моментов", 3, 12, _momentCount, v => $"{v:0}", v => _momentCount = (int)Math.Round(v), 6);
        SliderRow(p, "Длина момента", 3, 15, _momentLength, Sec, v => _momentLength = v, 6);
        ActionButton(p, "Собрать нарезку", () => BuildHighlights(_momentCount, _momentLength));

        Section(p, "Увеличение на моменте", 20);
        Hint(p, "Плавно приближает кадр в точке воспроизведения и возвращает обратно через пару секунд");
        SliderRow(p, "Приближение", 1.2, 2.5, _zoom, v => $"×{v:0.0}", v => _zoom = v, 1.6);
        ActionButton(p, "Приблизить здесь", ZoomHere);

        Section(p, "Стоп-кадр с надписью", 20);
        var freezeBox = new TextBox { Text = _freezeText, Margin = new Thickness(0, 0, 0, 8) };
        freezeBox.TextChanged += (_, _) => _freezeText = freezeBox.Text;
        p.Children.Add(freezeBox);
        SliderRow(p, "Длительность", 1, 6, _freezeSec, Sec, v => _freezeSec = v, 2.5);
        ActionButton(p, "Добавить в точке воспроизведения", FreezeWithCaption);

        Section(p, "Озвучка текста", 20);
        Hint(p, "Голоса Windows, работает без интернета. Озвучка добавляется на дорожку музыки");
        var text = new TextBox { Text = _ttsText, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64, Margin = new Thickness(0, 0, 0, 8) };
        text.TextChanged += (_, _) => _ttsText = text.Text;
        p.Children.Add(text);
        var voices = Tts.Voices();
        if (voices.Count == 0) Hint(p, "В Windows не найдено голосов для озвучки");
        else
        {
            var box = new ComboBox { ItemsSource = voices.Select(v => v.Name).ToList(), Margin = new Thickness(0, 0, 0, 8), Focusable = false };
            var index = Math.Max(0, voices.ToList().FindIndex(v => v.Id == _ttsVoice));
            box.SelectedIndex = index;
            _ttsVoice = voices[index].Id;
            box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) _ttsVoice = voices[box.SelectedIndex].Id; };
            p.Children.Add(box);
            SliderRow(p, "Скорость", 0.5, 2, _ttsRate, Pct, v => _ttsRate = v, 1);
            ActionButton(p, _ttsBusy ? "Озвучивание…" : "Озвучить и добавить", () => _ = SpeakAsync());
        }
    }

    // ---------------------------------------------------------------- templates

    private void ApplyShortsTemplate()
    {
        SetExportPreset("shorts");
        OpenLeftTab("subtitles");
        SetStatus(_project.Overlays.Any(o => o.Kind == OverlayKind.Subtitle)
            ? "Формат сохранения: вертикальное видео 9:16 с субтитрами"
            : "Формат сохранения: вертикальное видео 9:16. Нажмите «Распознать речь», чтобы добавить субтитры");
    }

    private void ApplyHighlightTemplate(int count, double length, string preset, string? title)
    {
        if (!BuildHighlights(count, length)) return;
        if (title is not null)
        {
            var item = new Overlay(Guid.NewGuid(), OverlayKind.Text, 0, TimeSpan.Zero, TimeSpan.FromSeconds(Math.Min(3, _project.Duration.TotalSeconds)))
            {
                Text = title, Size = 96, AnimIn = "fade", AnimOut = "fade", Y = 0.5,
            };
            _project.AddOverlay(item with { Track = _project.FreeTrack(item.Start, item.Length) });
            if (_project.Segments.Count > 0) _project.Replace(_project.Segments[0] with { FadeIn = 0.6 });
        }
        SetExportPreset(preset);
        SeekTo(TimeSpan.Zero);
    }

    // ---------------------------------------------------------------- automatic edits

    private void RemovePauses(bool selectedOnly)
    {
        var threshold = Math.Pow(10, _pauseDb / 20);
        var targets = selectedOnly
            ? (SelectedSegment ?? (_project.IndexAt(Position) is var i && i >= 0 ? _project.Segments[i] : null)) is { } one ? new[] { one } : []
            : _project.Segments.ToArray();
        if (targets.Length == 0)
        {
            SetStatus("Выберите клип на ленте", error: true);
            return;
        }
        var removed = TimeSpan.Zero;
        var changed = 0;
        foreach (var s in targets)
        {
            if (!_sources.TryGetValue(s.Source, out var src)) continue;
            var parts = AutoEdit.WithoutPauses(s, src, threshold, _pauseMin);
            if (parts is null) continue;
            removed += s.Length - parts.Aggregate(TimeSpan.Zero, (a, x) => a + x.Length);
            _project.ReplaceSegment(s.Id, parts);
            changed++;
        }
        SetStatus(changed == 0
            ? "Пауз такой длины не найдено"
            : $"Вырезано пауз: {TimeFormat.ClockPrecise(removed)}. Отменить — Ctrl+Z");
    }

    private bool BuildHighlights(int count, double length)
    {
        var sources = _project.Segments.Select(s => s.Source).Distinct()
            .Where(_sources.ContainsKey).Select(k => _sources[k]).ToList();
        if (sources.Count == 0)
        {
            SetStatus("Добавьте на ленту клипы, из которых собрать нарезку", error: true);
            return false;
        }
        var reel = AutoEdit.Highlights(sources, count, length);
        if (reel.Count == 0)
        {
            SetStatus("Звук клипов ещё анализируется, повторите через несколько секунд", error: true);
            return false;
        }
        _project.ReplaceSegments(reel);
        _timeline.ZoomToFit();
        SetStatus($"Собрано моментов: {reel.Count}, {TimeFormat.ClockPrecise(_project.Duration)}. Отменить — Ctrl+Z");
        return true;
    }

    private void ZoomHere()
    {
        var i = _project.IndexAt(Position);
        if (i < 0)
        {
            SetStatus("Поставьте курсор на клип", error: true);
            return;
        }
        var s = _project.Segments[i];
        var local = ClipLocal(s);
        var len = s.Length.TotalSeconds;
        var l = s.Look;
        var keys = l.Keys.Count > 0 ? l.Keys : [new Keyframe(0, l.Scale, l.X, l.Y, l.Rotation, l.Opacity)];
        Keyframe At(double t, double scale) => Keys.At(keys, t) with { Time = Math.Clamp(t, 0, len), Scale = scale };
        var baseScale = Keys.At(keys, local).Scale;
        foreach (var k in new[]
                 {
                     At(local - 0.3, baseScale), At(local + 0.25, baseScale * _zoom),
                     At(local + 1.75, baseScale * _zoom), At(local + 2.25, baseScale),
                 })
            keys = Keys.Upsert(keys, k);
        _project.Replace(s with { Look = l with { Keys = keys } });
        SetStatus($"Приближение ×{_zoom:0.0} добавлено ключевыми кадрами");
    }

    private void FreezeWithCaption()
    {
        if (_project.InsertFreeze(Position, _freezeSec) is not { } still)
        {
            SetStatus("Поставьте курсор на клип", error: true);
            return;
        }
        var start = _project.StartOf(_project.IndexOf(still.Id));
        var item = new Overlay(Guid.NewGuid(), OverlayKind.Text, 0, start, TimeSpan.FromSeconds(_freezeSec))
        {
            Text = string.IsNullOrWhiteSpace(_freezeText) ? "Текст" : _freezeText.Trim(), AnimIn = "fade", AnimOut = "fade",
        };
        AddOverlayItem(item, "Стоп-кадр с надписью добавлен");
    }

    private async Task SpeakAsync()
    {
        if (_ttsBusy) return;
        if (string.IsNullOrWhiteSpace(_ttsText))
        {
            SetStatus("Введите текст для озвучки", error: true);
            return;
        }
        _ttsBusy = true;
        SetStatus("Озвучивание…");
        try
        {
            var path = await Tts.SpeakAsync(_ttsText.Trim(), _ttsVoice, _ttsRate);
            var title = _ttsText.Trim();
            await AddAudioFileAsync(path, "Озвучка: " + (title.Length > 30 ? title[..30] + "…" : title), PlacementStart());
        }
        catch (Exception ex)
        {
            Services.Logger.Warn($"TTS: {ex.Message}");
            SetStatus("Не удалось озвучить текст: " + ex.Message, error: true);
        }
        finally
        {
            _ttsBusy = false;
        }
    }

    // ---------------------------------------------------------------- music beats

    private async Task MarkBeatsAsync(Overlay o)
    {
        SetStatus("Поиск долей в музыке…");
        try
        {
            var beats = await AutoEdit.BeatsAsync(o.AudioPath, o.AudioStream, o.AudioOffset, o.Length.TotalSeconds);
            if (beats.Count == 0)
            {
                SetStatus("Не удалось найти ритм в этом звуке", error: true);
                return;
            }
            _project.AddMarkers(beats.Select(b => o.Start + TimeSpan.FromSeconds(b)));
            SetStatus($"Отмечено долей: {beats.Count} ({60 / ((beats[^1] - beats[0]) / Math.Max(1, beats.Count - 1)):0} уд./мин). Края клипов и разрезы прилипают к меткам");
        }
        catch (Exception ex)
        {
            SetStatus("Не удалось разобрать музыку: " + ex.Message, error: true);
        }
    }

    // ---------------------------------------------------------------- export presets

    private bool _exportVertical;
    private int _exportMaxMb;

    private static readonly (string Id, string Name)[] ExportPresets =
    [
        ("custom", "Свой формат"),
        ("youtube", "YouTube"),
        ("shorts", "TikTok и Shorts"),
        ("discord", "Discord, до 10 МБ"),
        ("telegram", "Telegram"),
    ];

    private void SetExportPreset(string id)
    {
        var i = Array.FindIndex(ExportPresets, p => p.Id == id);
        if (i >= 0 && ExportPresetBox.SelectedIndex != i) ExportPresetBox.SelectedIndex = i;
        else ApplyExportPreset(id);
    }

    private void ApplyExportPreset(string id)
    {
        _exportVertical = id == "shorts";
        _stage.SetVertical(_exportVertical);
        UpdateFrameInfo();
        _exportMaxMb = id == "discord" ? 10 : 0;
        (int size, int fps) = id switch
        {
            "youtube" => (1, 60),
            "shorts" => (0, 60),
            "discord" => (2, 30),
            "telegram" => (2, 60),
            _ => (-1, -1),
        };
        if (size >= 0) ExportSizeBox.SelectedIndex = size;
        if (fps > 0 && ExportFpsBox.ItemsSource is IEnumerable<string> items)
        {
            var idx = items.ToList().FindIndex(x => x.StartsWith(fps.ToString()));
            if (idx >= 0) ExportFpsBox.SelectedIndex = idx;
        }
        var custom = id == "custom";
        ExportSizeBox.IsEnabled = custom || id == "youtube" || id == "telegram";
        ExportFpsBox.IsEnabled = true;
    }
}
