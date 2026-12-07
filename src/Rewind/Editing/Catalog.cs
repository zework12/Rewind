using System.Windows;
using System.Windows.Media;

namespace Rewind.Editing;

/// <summary>Named choice shown in the editor's panels.</summary>
public sealed record CatalogItem(string Id, string Name, string Hint = "");

/// <summary>Filter preset: grading applied before the manual correction, scaled by the filter strength.</summary>
public sealed record FilterPreset(string Id, string Name, GradeParams Grade);

/// <summary>Everything the colour grade can do. Values are −1..1 except Mono, Sepia and Vignette (0..1).</summary>
public readonly record struct GradeParams(
    double Brightness = 0, double Contrast = 0, double Saturation = 0, double Temperature = 0, double Tint = 0,
    double Highlights = 0, double Shadows = 0, double Fade = 0, double Vignette = 0,
    double Mono = 0, double Sepia = 0, double ShadowTone = 0, double HighlightTone = 0);

/// <summary>Sticker drawn with vectors so it stays sharp at any size.</summary>
public sealed record StickerDef(string Id, string Name, Func<DrawingGroup> Draw);

/// <summary>Ready-made text look.</summary>
public sealed record TextStyle(string Id, string Name, Func<Overlay, Overlay> Apply);

/// <summary>The editor's built-in filters, transitions, animations, effects, stickers and text styles.</summary>
public static class Catalog
{
    public static readonly FilterPreset[] Filters =
    {
        new("vivid", "Яркий", new GradeParams(Contrast: 0.15, Saturation: 0.35)),
        new("warm", "Тёплый", new GradeParams(Temperature: 0.35, Saturation: 0.1)),
        new("cool", "Холодный", new GradeParams(Temperature: -0.35, Tint: -0.05)),
        new("film", "Кино", new GradeParams(Contrast: 0.15, Saturation: -0.05, ShadowTone: -0.45, HighlightTone: 0.4)),
        new("sunset", "Закат", new GradeParams(Temperature: 0.5, Tint: 0.15, Contrast: 0.1, Saturation: 0.1)),
        new("neon", "Неон", new GradeParams(Contrast: 0.25, Saturation: 0.6, Tint: 0.2)),
        new("pastel", "Пастель", new GradeParams(Brightness: 0.08, Saturation: -0.3, Fade: 0.2)),
        new("soft", "Мягкий", new GradeParams(Contrast: -0.15, Highlights: -0.2, Fade: 0.1)),
        new("drama", "Драма", new GradeParams(Contrast: 0.35, Saturation: -0.15, Vignette: 0.4)),
        new("vintage", "Винтаж", new GradeParams(Temperature: 0.2, Saturation: -0.25, Fade: 0.25, Vignette: 0.35)),
        new("sepia", "Сепия", new GradeParams(Sepia: 1, Contrast: 0.05)),
        new("mono", "Ч/б", new GradeParams(Mono: 1, Contrast: 0.15)),
        new("noir", "Нуар", new GradeParams(Mono: 1, Contrast: 0.45, Brightness: -0.05, Vignette: 0.5)),
        new("summer", "Лето", new GradeParams(Brightness: 0.06, Temperature: 0.25, Saturation: 0.3, Contrast: 0.08)),
        new("night", "Ночь", new GradeParams(Brightness: -0.12, Temperature: -0.4, Contrast: 0.2, Saturation: -0.1, Vignette: 0.35)),
        new("retro", "Ретро", new GradeParams(Sepia: 0.35, Temperature: 0.15, Fade: 0.3, Saturation: -0.1)),
        new("matte", "Матовый", new GradeParams(Fade: 0.4, Saturation: -0.15, Contrast: -0.05)),
        new("crisp", "Чёткий", new GradeParams(Contrast: 0.25, Highlights: -0.15, Shadows: 0.15, Saturation: 0.1)),
        new("teal", "Бирюза", new GradeParams(ShadowTone: -0.8, HighlightTone: 0.6, Contrast: 0.15, Saturation: 0.1)),
        new("oldbw", "Старое ч/б", new GradeParams(Mono: 1, Fade: 0.3, Contrast: 0.1, Vignette: 0.45)),
        new("rose", "Розовый", new GradeParams(Tint: 0.35, Temperature: 0.1, Brightness: 0.05, Fade: 0.1)),
    };

    public static FilterPreset? Filter(string? id) => Filters.FirstOrDefault(f => f.Id == id);

    /// <summary>Transitions; the id is the matching ffmpeg xfade name.</summary>
    public static readonly CatalogItem[] Transitions =
    {
        new("fade", "Наплыв", "Один кадр плавно сменяется другим"),
        new("fadeblack", "Через чёрный", "Затемнение и выход из темноты"),
        new("fadewhite", "Через белый", "Вспышка между кадрами"),
        new("slideleft", "Сдвиг влево", "Новый кадр выталкивает старый влево"),
        new("slideright", "Сдвиг вправо", "Новый кадр выталкивает старый вправо"),
        new("slideup", "Сдвиг вверх", "Новый кадр поднимается снизу"),
        new("wipeleft", "Шторка", "Граница проходит справа налево"),
        new("circleopen", "Круг", "Новый кадр раскрывается из центра"),
        new("zoomin", "Приближение", "Старый кадр наезжает и растворяется"),
        new("slidedown", "Сдвиг вниз", "Новый кадр опускается сверху"),
        new("wiperight", "Шторка вправо", "Граница проходит слева направо"),
        new("wipeup", "Шторка вверх", "Граница поднимается снизу"),
        new("wipedown", "Шторка вниз", "Граница опускается сверху"),
        new("smoothleft", "Мягкая шторка", "Шторка с размытой границей"),
        new("circleclose", "Круг внутрь", "Старый кадр сжимается к центру"),
        new("coverleft", "Наезд справа", "Новый кадр въезжает поверх старого"),
        new("coverright", "Наезд слева", "Новый кадр въезжает поверх старого"),
        new("revealleft", "Уход влево", "Старый кадр уезжает и открывает новый"),
        new("revealright", "Уход вправо", "Старый кадр уезжает и открывает новый"),
    };

    /// <summary>Entrance animations; exits use the same ids played backwards.</summary>
    public static readonly CatalogItem[] Animations =
    {
        new("fade", "Появление"),
        new("zoomin", "Приближение"),
        new("zoomout", "Отдаление"),
        new("slideleft", "Справа"),
        new("slideright", "Слева"),
        new("slideup", "Снизу"),
        new("slidedown", "Сверху"),
        new("spin", "Вращение"),
        new("pop", "Отскок"),
    };

    /// <summary>Motions that repeat for the item's whole length.</summary>
    public static readonly CatalogItem[] Combos =
    {
        new("swing", "Покачивание"),
        new("pulse", "Пульсация"),
        new("bounce", "Прыжки"),
        new("float", "Парение"),
        new("jitter", "Дрожь"),
        new("spin", "Кружение"),
    };

    public static readonly CatalogItem[] Masks =
    {
        new("linear", "Линия"),
        new("mirror", "Полоса"),
        new("circle", "Круг"),
        new("rect", "Прямоугольник"),
        new("heart", "Сердце"),
        new("star", "Звезда"),
    };

    public static readonly CatalogItem[] Effects =
    {
        new("blur", "Размытие", "Размывает изображение"),
        new("shake", "Тряска", "Камера дрожит"),
        new("pulse", "Пульс", "Ритмичное приближение"),
        new("flash", "Вспышки", "Короткие белые вспышки"),
        new("rgb", "Сдвиг цвета", "Каналы расходятся, как при сбое"),
        new("grain", "Зерно", "Плёночный шум"),
        new("vignette", "Виньетка", "Затемнённые края кадра"),
        new("mirror", "Зеркало", "Отражение по горизонтали"),
        new("mono", "Чёрно-белое", "Кадр без цвета"),
        new("oldfilm", "Старое кино", "Ч/б, зерно и тёмные края"),
        new("dim", "Затемнение", "Кадр темнеет"),
        new("negative", "Негатив", "Цвета наоборот"),
        new("zoom", "Наезд камеры", "Плавное приближение за время эффекта"),
    };

    public static readonly string[] Fonts =
    {
        "Segoe UI", "Bahnschrift", "Arial", "Arial Black", "Impact", "Georgia", "Times New Roman",
        "Verdana", "Trebuchet MS", "Comic Sans MS", "Segoe Print", "Consolas",
    };

    public static readonly string[] Palette =
    {
        "#FFFFFF", "#000000", "#FFD43B", "#FF6B3D", "#FF4757", "#E64980", "#9775FA", "#4DABF7", "#38D9A9", "#69DB7C",
    };

    public static readonly TextStyle[] TextStyles =
    {
        new("plain", "Обычный", o => o with { Fill = "#FFFFFF", StrokeWidth = 0, Plate = "", Shadow = true, Bold = true }),
        new("outline", "Обводка", o => o with { Fill = "#FFFFFF", Stroke = "#000000", StrokeWidth = 6, Plate = "", Shadow = false, Bold = true }),
        new("yellow", "Жёлтый", o => o with { Fill = "#FFD43B", Stroke = "#000000", StrokeWidth = 6, Plate = "", Shadow = false, Bold = true, Font = "Impact" }),
        new("plate", "Плашка", o => o with { Fill = "#FFFFFF", StrokeWidth = 0, Plate = "#CC000000", Shadow = false, Bold = true }),
        new("light", "Светлая плашка", o => o with { Fill = "#141415", StrokeWidth = 0, Plate = "#F2FFFFFF", Shadow = false, Bold = true }),
        new("accent", "Акцент", o => o with { Fill = "#FFFFFF", StrokeWidth = 0, Plate = "#FF4757", Shadow = false, Bold = true }),
        new("meme", "Мем", o => o with { Fill = "#FFFFFF", Stroke = "#000000", StrokeWidth = 8, Plate = "", Shadow = false, Bold = false, Font = "Impact" }),
        new("neon", "Неон", o => o with { Fill = "#E6FCF5", Stroke = "#38D9A9", StrokeWidth = 4, Plate = "", Shadow = true, Bold = true, Font = "Bahnschrift" }),
        new("title", "Заголовок", o => o with { Fill = "#FFFFFF", StrokeWidth = 0, Plate = "", Shadow = true, Bold = true, Font = "Arial Black", Size = 120, Y = 0.45 }),
        new("lower", "Нижняя плашка", o => o with { Fill = "#FFFFFF", StrokeWidth = 0, Plate = "#E6141415", Shadow = false, Bold = true, Size = 44, X = 0.27, Y = 0.83 }),
        new("caption", "Подпись", o => o with { Fill = "#FFFFFF", StrokeWidth = 0, Plate = "", Shadow = true, Bold = false, Italic = true, Size = 40, Y = 0.9 }),
        new("typewriter", "Моноширинный", o => o with { Fill = "#69DB7C", StrokeWidth = 0, Plate = "#CC000000", Shadow = false, Bold = false, Font = "Consolas", Size = 52 }),
    };

    // ---------------------------------------------------------------- stickers

    public static readonly StickerDef[] Stickers =
    {
        new("arrow", "Стрелка", () => Arrow("#FF4757")),
        new("arrow-yellow", "Жёлтая стрелка", () => Arrow("#FFD43B")),
        new("circle", "Обвести", () => Ring("#FF4757")),
        new("box", "Рамка", () => Frame("#FFD43B")),
        new("star", "Звезда", () => Star("#FFD43B")),
        new("heart", "Сердце", () => Heart("#FF4757")),
        new("check", "Галочка", () => Badge("#38D9A9", "M30,52 L44,66 L72,36")),
        new("cross", "Крестик", () => Badge("#FF4757", "M34,34 L66,66 M66,34 L34,66")),
        new("bubble", "Реплика", () => Bubble("#FFFFFF")),
        new("burst", "Взрыв", () => Burst("#FFD43B", "#FF6B3D")),
        new("question", "Вопрос", () => Mark("#4DABF7", "?")),
        new("exclaim", "Внимание", () => Mark("#FF6B3D", "!")),
        new("wow", "WOW", () => Label("WOW", "#FFD43B", "#E64980")),
        new("gg", "GG", () => Label("GG", "#FFFFFF", "#9775FA")),
        new("lol", "LOL", () => Label("LOL", "#FFFFFF", "#38D9A9")),
        new("fail", "FAIL", () => Label("FAIL", "#FFFFFF", "#FF4757")),
        new("sub", "Подписаться", () => Label("ПОДПИСАТЬСЯ", "#FFFFFF", "#FF4757")),
        new("new", "Новое", () => Label("НОВОЕ", "#141415", "#69DB7C")),
        new("top", "Топ", () => Label("ТОП", "#141415", "#FFD43B")),
        new("ring-yellow", "Жёлтый круг", () => Ring("#FFD43B")),
        new("frame-red", "Красная рамка", () => Frame("#FF4757")),
        new("star-white", "Белая звезда", () => Star("#FFFFFF")),
    };

    public static StickerDef? Sticker(string? id) => Stickers.FirstOrDefault(s => s.Id == id);

    private static Brush B(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;

    private static Pen P(string hex, double w) => new(B(hex), w)
    {
        StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round,
    };

    private static DrawingGroup Group(params Drawing[] items)
    {
        var g = new DrawingGroup();
        // Fixed 100x100 design box so every sticker starts at the same size.
        g.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 100, 100))));
        foreach (var d in items) g.Children.Add(d);
        return g;
    }

    private static GeometryDrawing Geo(string? fill, Pen? pen, string data) =>
        new(fill is null ? null : B(fill), pen, Geometry.Parse(data));

    private static readonly Pen Outline = new(B("#141415"), 5) { LineJoin = PenLineJoin.Round };

    private static DrawingGroup Arrow(string color) => Group(
        Geo(color, Outline, "M8,42 L58,42 L58,22 L94,50 L58,78 L58,58 L8,58 Z"));

    private static DrawingGroup Ring(string color) => Group(
        new GeometryDrawing(null, P(color, 7), new EllipseGeometry(new Point(50, 50), 44, 32)));

    private static DrawingGroup Frame(string color) => Group(
        new GeometryDrawing(null, P(color, 6), new RectangleGeometry(new Rect(6, 18, 88, 64), 6, 6)));

    private static DrawingGroup Star(string color) => Group(
        Geo(color, Outline, "M50,6 L62,36 L94,38 L69,58 L78,90 L50,72 L22,90 L31,58 L6,38 L38,36 Z"));

    private static DrawingGroup Heart(string color) => Group(
        Geo(color, Outline, "M50,88 C20,66 6,50 6,32 C6,18 17,8 30,8 C40,8 46,14 50,22 C54,14 60,8 70,8 C83,8 94,18 94,32 C94,50 80,66 50,88 Z"));

    private static DrawingGroup Badge(string color, string mark) => Group(
        new GeometryDrawing(B(color), Outline, new EllipseGeometry(new Point(50, 50), 44, 44)),
        Geo(null, P("#FFFFFF", 9), mark));

    private static DrawingGroup Bubble(string color) => Group(
        Geo(color, Outline, "M14,14 L86,14 Q94,14 94,22 L94,60 Q94,68 86,68 L44,68 L24,88 L28,68 L14,68 Q6,68 6,60 L6,22 Q6,14 14,14 Z"),
        Geo("#141415", null, "M28,36 A5,5 0 1 1 28,46 A5,5 0 1 1 28,36 Z M50,36 A5,5 0 1 1 50,46 A5,5 0 1 1 50,36 Z M72,36 A5,5 0 1 1 72,46 A5,5 0 1 1 72,36 Z"));

    private static DrawingGroup Burst(string fill, string edge) => Group(
        Geo(fill, new Pen(B(edge), 4) { LineJoin = PenLineJoin.Round },
            "M50,2 L58,30 L84,12 L70,40 L98,46 L72,58 L90,84 L60,72 L54,98 L44,72 L16,90 L30,62 L2,54 L28,42 L12,16 L40,30 Z"));

    private static DrawingGroup Mark(string color, string glyph)
    {
        var g = Group(new GeometryDrawing(B(color), Outline, new EllipseGeometry(new Point(50, 50), 44, 44)));
        g.Children.Add(TextDrawing(glyph, 64, "#FFFFFF", 50, 50));
        return g;
    }

    private static DrawingGroup Label(string text, string fg, string bg)
    {
        var g = Group(new GeometryDrawing(B(bg), Outline, new RectangleGeometry(new Rect(4, 24, 92, 52), 12, 12)));
        g.Children.Add(TextDrawing(text, text.Length > 8 ? 13 : text.Length > 3 ? 26 : 38, fg, 50, 50));
        return g;
    }

    private static Drawing TextDrawing(string text, double size, string color, double cx, double cy)
    {
        var face = new Typeface(new FontFamily("Arial Black, Segoe UI"), FontStyles.Normal, FontWeights.Black, FontStretches.Normal);
        var ft = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, B(color), 1);
        var geo = ft.BuildGeometry(new Point(cx - ft.Width / 2, cy - ft.Height / 2));
        return new GeometryDrawing(B(color), null, geo);
    }
}
