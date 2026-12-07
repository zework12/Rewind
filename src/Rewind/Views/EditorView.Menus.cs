using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Rewind.Editing;
using Rewind.Services;

namespace Rewind.Views;

/// <summary>The editor's main menu, the right-click menu of the timeline, and the clipboard operations behind them.</summary>
public partial class EditorView
{
    private object? _clipboard;
    private object? _clipboardParams;

    /// <summary>Raised by «Настройки записи» in the menu; the host shows its settings page.</summary>
    public event Action? SettingsRequested;

    // ================================================================ building menus

    private MenuItem Item(string header, Action? click, string gesture = "", bool enabled = true, params object[] children)
    {
        var mi = new MenuItem
        {
            Header = header, InputGestureText = gesture, IsEnabled = enabled && (click is not null || children.Length > 0),
            Style = (Style)FindResource("AppMenuItem"),
        };
        if (click is not null) mi.Click += (_, _) => click();
        foreach (var c in children) mi.Items.Add(c is "-" ? Sep() : c);
        return mi;
    }

    private Separator Sep() => new() { Style = (Style)FindResource("AppMenuSeparator") };

    private ContextMenu Menu(params object[] items)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("AppContextMenu") };
        foreach (var i in items) menu.Items.Add(i is "-" ? Sep() : i);
        return menu;
    }

    private void OnMenu(object sender, RoutedEventArgs e)
    {
        var hasSel = _timeline.Selected is not null;
        var hasSubs = _project.Overlays.Any(o => o.Kind == OverlayKind.Subtitle);
        var menu = Menu(
            Item("Файл", null, "", true,
                Item("Новый проект", () => _ = NewProjectAsync(), "Ctrl+N"),
                Item("Переименовать проект…", RenameProject),
                "-",
                Item("Импорт видео…", () => OnAddClip(this, new RoutedEventArgs()), "Ctrl+I"),
                Item("Импорт музыки…", () => ShowLeftTab("sound")),
                Item("Загрузить субтитры .srt…", ImportSrt),
                Item("Сохранить субтитры .srt…", ExportSrt, "", hasSubs),
                "-",
                Item("Сохранить видео…", () => OnExport(this, new RoutedEventArgs()), "Ctrl+E", _project.Segments.Count > 0)),
            Item("Изменить", null, "", true,
                Item("Отменить", () => _project.Undo(), "Ctrl+Z", _project.CanUndo),
                Item("Повторить", () => _project.Redo(), "Ctrl+Y", _project.CanRedo),
                "-",
                Item("Копировать", Copy, "Ctrl+C", hasSel),
                Item("Вырезать", Cut, "Ctrl+X", hasSel),
                Item("Вставить", Paste, "Ctrl+V", _clipboard is not null),
                Item("Дублировать", Duplicate, "Ctrl+D", hasSel),
                Item("Удалить", DeleteSelected, "Delete", hasSel),
                "-",
                Item("Разрезать", Split, "S", _project.Segments.Count > 0),
                Item("Очистить ленту", () => OnClear(this, new RoutedEventArgs()), "", _project.Segments.Count + _project.Overlays.Count > 0)),
            Item("Размещение", null, "", true,
                Item("Весь монтаж на экране", () => _timeline.ZoomToFit()),
                Item("Приблизить ленту", () => _timeline.ZoomTo(_timeline.PxPerSec * 1.5, _timeline.PlayheadX), "Ctrl+колесо"),
                Item("Отдалить ленту", () => _timeline.ZoomTo(_timeline.PxPerSec / 1.5, _timeline.PlayheadX))),
            Item("Ещё", null, "", true,
                Item("Маркер", ToggleMarker, "M"),
                Item("Стоп-кадр", Freeze, "F", _project.Segments.Count > 0),
                Item("Открыть папку с повторами", OpenClipsFolder)),
            Item("Помощь", null, "", true,
                Item("Горячие клавиши", () => _timeline.Select(null))),
            "-",
            Item("Настройки записи", () => SettingsRequested?.Invoke()),
            Item("Вернуться на главную", GoHome));
        menu.PlacementTarget = MenuButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void ShowTimelineMenu(Point at) => OpenTimelineMenu(at);

    private ContextMenu OpenTimelineMenu(Point at)
    {
        var seg = SelectedSegment;
        var ov = SelectedOverlay;
        var hasSel = seg is not null || ov is not null;
        var items = new List<object>
        {
            Item("Копировать", Copy, "Ctrl+C", hasSel),
            Item("Вырезать", Cut, "Ctrl+X", hasSel),
            Item("Вставить", Paste, "Ctrl+V", _clipboard is not null),
            Item("Копировать параметры", CopyParams, "Ctrl+Shift+C", hasSel),
            Item("Вставить параметры", PasteParams, "Ctrl+Shift+V", hasSel && CanPasteParams()),
            Item("Удалить", DeleteSelected, "Delete", hasSel),
        };
        if (hasSel)
        {
            items.Add("-");
            items.Add(Item("Изменить", null, "", true,
                Item("Разрезать", Split, "S"),
                Item("Удалить слева", () => TrimSide(keepRight: true), "Q", seg is not null),
                Item("Удалить справа", () => TrimSide(keepRight: false), "W", seg is not null),
                Item("Стоп-кадр", Freeze, "F", seg is not null),
                Item("Дублировать", Duplicate, "Ctrl+D")));
        }
        if (seg is not null)
        {
            items.Add(Item("Извлечь звук", ExtractAudio, "Ctrl+Shift+S", !seg.IsFreeze));
            items.Add("-");
            items.Add(Item("Экспортировать выбранный фрагмент…", () => _ = ExportSelectionAsync()));
            items.Add(Item(seg.Disabled ? "Включить фрагмент" : "Деактивировать фрагмент", ToggleDisabled, "V"));
            items.Add(Item("Заменить клип…", () => _ = ReplaceClipAsync()));
            items.Add(Item("Открыть папку с файлом", () => Reveal(seg.Source)));
        }
        else if (ov is not null)
        {
            items.Add("-");
            items.Add(Item(ov.Disabled ? "Включить элемент" : "Деактивировать элемент", ToggleDisabled, "V"));
            if (ov.IsAudio || !string.IsNullOrEmpty(ov.ImagePath))
                items.Add(Item("Открыть папку с файлом", () => Reveal(ov.IsAudio ? ov.AudioPath : ov.ImagePath)));
        }
        var menu = Menu(items.ToArray());
        menu.PlacementTarget = _timeline;
        menu.Placement = PlacementMode.RelativePoint;
        menu.HorizontalOffset = at.X;
        menu.VerticalOffset = at.Y;
        menu.IsOpen = true;
        return menu;
    }

    // ================================================================ clipboard

    private void Copy()
    {
        _clipboard = (object?)SelectedSegment ?? SelectedOverlay;
        if (_clipboard is not null) SetStatus("Скопировано. Ctrl+V вставит в позицию курсора");
    }

    private void Cut()
    {
        Copy();
        if (_clipboard is not null) DeleteSelected();
    }

    private void Paste()
    {
        var pos = Position;
        switch (_clipboard)
        {
            case Segment s:
            {
                var copy = s with { Id = Guid.NewGuid(), Gains = (double[])s.Gains.Clone() };
                var at = _project.Segments.Count == 0 ? 0 : pos >= _project.ClipsDuration ? _project.Segments.Count : _project.IndexAt(pos) + 1;
                _project.Append(new[] { copy }, at);
                _timeline.Select(copy.Id);
                SetStatus("Фрагмент вставлен");
                break;
            }
            case Overlay o:
            {
                var copy = o with { Id = Guid.NewGuid(), Start = pos };
                copy = copy with { Track = _project.FreeTrack(copy.Start, copy.Length, audio: copy.IsAudio) };
                _project.AddOverlay(copy);
                _timeline.Select(copy.Id);
                SetStatus("Элемент вставлен");
                break;
            }
        }
    }

    private void CopyParams()
    {
        _clipboardParams = (object?)SelectedSegment ?? SelectedOverlay;
        if (_clipboardParams is not null) SetStatus("Параметры скопированы. Ctrl+Shift+V применит их к выбранному");
    }

    private bool CanPasteParams() => (_clipboardParams, (object?)SelectedSegment ?? SelectedOverlay) switch
    {
        (Segment, Segment) => true,
        (Overlay a, Overlay b) => a.Kind == b.Kind,
        _ => false,
    };

    /// <summary>Applies the copied look (placement, colour, animation, speed, sound) without changing what is shown.</summary>
    private void PasteParams()
    {
        if (!CanPasteParams()) return;
        switch (_clipboardParams)
        {
            case Segment src when SelectedSegment is { } dst:
                _project.Replace(dst with
                {
                    Look = src.Look with { Transition = dst.Look.Transition, TransitionSec = dst.Look.TransitionSec },
                    Speed = dst.IsFreeze ? dst.Speed : src.Speed, Sound = src.Sound, FadeIn = src.FadeIn, FadeOut = src.FadeOut,
                    Gains = (double[])src.Gains.Clone(),
                });
                break;
            case Overlay src when SelectedOverlay is { } dst:
                _project.ReplaceOverlay(src with
                {
                    Id = dst.Id, Track = dst.Track, Start = dst.Start, Length = dst.Length, Text = dst.Text,
                    Sticker = dst.Sticker, ImagePath = dst.ImagePath, AudioPath = dst.AudioPath, AudioStream = dst.AudioStream,
                    AudioOffset = dst.AudioOffset, Title = dst.Title, Disabled = dst.Disabled,
                });
                break;
        }
        SetStatus("Параметры применены");
    }

    // ================================================================ clip operations

    private void ToggleDisabled()
    {
        if (SelectedSegment is { } s)
        {
            _project.Replace(s with { Disabled = !s.Disabled });
            SetStatus(s.Disabled ? "Фрагмент снова включён" : "Фрагмент деактивирован: на его месте чёрный кадр и тишина");
        }
        else if (SelectedOverlay is { } o)
        {
            _project.ReplaceOverlay(o with { Disabled = !o.Disabled });
            SetStatus(o.Disabled ? "Элемент снова включён" : "Элемент деактивирован");
        }
    }

    private async Task ReplaceClipAsync()
    {
        if (SelectedSegment is not { } s) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Заменить клип",
            Filter = "Видео (*.mp4;*.mkv;*.mov;*.webm)|*.mp4;*.mkv;*.mov;*.m4v;*.webm;*.avi;*.ts|Все файлы|*.*",
            InitialDirectory = Directory.Exists(_settings.ClipsFolder) ? _settings.ClipsFolder : null,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var src = await PrepareSourceAsync(dialog.FileName);
        if (src is null) return;
        var current = _project.Segments.FirstOrDefault(x => x.Id == s.Id);
        if (current is null) return;
        // Keep the length on the timeline where the new clip allows it.
        var length = current.IsFreeze ? TimeSpan.FromMilliseconds(40) : current.SourceLength;
        var outT = length < src.Duration ? length : src.Duration;
        _project.Replace(current with { Source = src.Path, In = TimeSpan.Zero, Out = outT });
        SetStatus($"Клип заменён на «{src.Title}»");
    }

    private async Task ExportSelectionAsync()
    {
        if (SelectedSegment is not { } s || _exportCts is not null) return;
        var i = _project.IndexOf(s.Id);
        var start = _project.StartOf(i);
        var end = start + s.Length;
        var part = new EditProject();
        part.ReplaceContent(new[] { s with { Look = s.Look with { Transition = "" } } },
            _project.Overlays.Where(o => o.Start < end && o.End > start).Select(o =>
            {
                var from = o.Start < start ? start : o.Start;
                var to = o.End > end ? end : o.End;
                return o with { Start = from - start, Length = to - from, AudioOffset = o.AudioOffset + (from - o.Start).TotalSeconds };
            }).Where(o => o.Length >= Overlay.MinLength));
        for (var l = 0; l < Lanes.Count; l++)
        {
            part.LaneStates[l].Volume = _project.LaneStates[l].Volume;
            part.LaneStates[l].Muted = _project.LaneStates[l].Muted;
        }
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить фрагмент", Filter = "Видео MP4 (*.mp4)|*.mp4", DefaultExt = ".mp4", AddExtension = true,
            OverwritePrompt = true,
            InitialDirectory = Directory.Exists(_settings.ClipsFolder) ? _settings.ClipsFolder : null,
            FileName = $"{_project.Name} — фрагмент {i + 1}.mp4",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        await ExportToAsync(dialog.FileName, part);
    }

    private void RenameProject()
    {
        var dialog = new LibraryRenameDialog(_project.Name, name =>
        {
            if (string.IsNullOrWhiteSpace(name)) return "Введите название";
            _project.Name = name.Trim();
            Save();
            UpdateUi(Position);
            return null;
        }) { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();
    }

    private void Reveal(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Logger.Warn($"Cannot reveal '{path}': {ex.Message}");
        }
    }

    private void OpenClipsFolder()
    {
        try
        {
            Directory.CreateDirectory(_settings.ClipsFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.ClipsFolder}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Logger.Warn($"Open clips folder failed: {ex.Message}");
        }
    }
}
