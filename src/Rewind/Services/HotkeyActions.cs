namespace Rewind.Services;

/// <summary>One global shortcut: what it does, where its key is stored, and whether its feature is switched on.</summary>
public sealed record HotkeyAction(
    string Id,
    string Title,
    string Note,
    Func<AppSettings, string> Get,
    Action<AppSettings, string> Set,
    Func<AppSettings, bool> IsOn);

public static class HotkeyActions
{
    public static readonly HotkeyAction[] All =
    [
        new("save", "Сохранить повтор", "Сохраняет последние минуты в библиотеку",
            s => s.Hotkey, (s, v) => s.Hotkey = v, _ => true),
        new("overlay", "Панель Rewind", "Открывает поверх игры панель с повторами, статистикой и фильтрами",
            s => s.OverlayHotkey, (s, v) => s.OverlayHotkey = v, _ => true),
        new("stats", "Статистика поверх игры", "Показывает и скрывает частоту кадров и загрузку компьютера",
            s => s.StatsHotkey, (s, v) => s.StatsHotkey = v, _ => true),
        new("screenshot", "Снимок экрана", "Сохраняет кадр экрана в папку «Снимки экрана»",
            s => s.ScreenshotHotkey, (s, v) => s.ScreenshotHotkey = v, s => s.ScreenshotEnabled),
        new("record", "Запись", "Начинает и останавливает запись без ограничения по длительности",
            s => s.RecordHotkey, (s, v) => s.RecordHotkey = v, s => s.RecordingEnabled),
        new("mic", "Микрофон в записи", "Выключает и включает запись микрофона",
            s => s.MicHotkey, (s, v) => s.MicHotkey = v, s => s.MicHotkeyEnabled),
        new("marker", "Метка", "Отмечает момент: в редакторе он будет виден на ленте",
            s => s.MarkerHotkey, (s, v) => s.MarkerHotkey = v, s => s.MarkersEnabled),
    ];

    public static HotkeyAction Find(string id) => All.First(a => a.Id == id);
}
