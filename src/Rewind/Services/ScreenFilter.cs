using System.Runtime.InteropServices;

namespace Rewind.Services;

public sealed record FilterPreset(string Key, string Title, string Description);

/// <summary>
/// Game filters as a colour matrix over the whole screen (Windows Magnification API, the same mechanism as
/// the built-in colour filters). Nothing is injected into games, so anti-cheat systems are not involved.
/// Works in windowed and borderless full-screen modes; exclusive full screen bypasses it.
/// </summary>
public static class ScreenFilter
{
    public static readonly FilterPreset[] Presets =
    [
        new("none", "Без эффекта", "Только настройки яркости, контраста и цвета"),
        new("vivid", "Насыщенные цвета", "Сочнее цвета и чуть выше контраст"),
        new("bw", "Чёрно-белый", "Монохромное изображение"),
        new("sepia", "Сепия", "Тёплые тона старой фотографии"),
        new("film", "Старая плёнка", "Выцветшие цвета и мягкий контраст"),
        new("night", "Ночной режим", "Приглушённая яркость и тёплый свет"),
        new("cold", "Холодный", "Синеватые тени и прохладный баланс"),
        new("protan", "Для дальтоников: протанопия", "Коррекция при слабом восприятии красного"),
        new("deutan", "Для дальтоников: дейтеранопия", "Коррекция при слабом восприятии зелёного"),
        new("tritan", "Для дальтоников: тританопия", "Коррекция при слабом восприятии синего"),
        new("invert", "Негатив", "Инвертированные цвета"),
    ];

    [DllImport("Magnification.dll")] private static extern bool MagInitialize();
    [DllImport("Magnification.dll")] private static extern bool MagUninitialize();
    [DllImport("Magnification.dll")] private static extern bool MagSetFullscreenColorEffect(float[] effect);

    private static bool _initialized;

    public static bool IsActive { get; private set; }

    /// <summary>Applies the filter from the settings, or removes it. Call on the UI thread.</summary>
    public static bool Apply(AppSettings s)
    {
        var m = s.FilterEnabled ? Build(s) : null;
        if (m is null || IsIdentity(m))
        {
            Clear();
            return true;
        }
        try
        {
            if (!_initialized) _initialized = MagInitialize();
            if (!_initialized) return false;
            IsActive = MagSetFullscreenColorEffect(Flatten(m));
            if (!IsActive) Logger.Warn($"Screen filter: MagSetFullscreenColorEffect failed ({Marshal.GetLastWin32Error()})");
            return IsActive;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static void Clear()
    {
        if (!_initialized) return;
        MagSetFullscreenColorEffect(Flatten(Identity()));
        MagUninitialize();
        _initialized = false;
        IsActive = false;
    }

    // ------------------------------------------------------------------ matrices
    // Row-vector convention: [r g b a 1] × M, the fifth row is the offset (as in GDI+ ColorMatrix).

    public static float[,] Build(AppSettings s)
    {
        var preset = Lerp(Identity(), PresetMatrix(s.FilterPreset), Math.Clamp(s.FilterIntensity, 0, 100) / 100f);
        var m = preset;
        m = Mul(m, Saturation(1 + s.FilterSaturation / 100f));
        m = Mul(m, Temperature(s.FilterTemperature / 100f));
        m = Mul(m, Contrast(1 + s.FilterContrast / 100f));
        m = Mul(m, Brightness(s.FilterBrightness / 200f));
        return m;
    }

    private static float[,] PresetMatrix(string key) => key switch
    {
        "vivid" => Mul(Saturation(1.45f), Contrast(1.12f)),
        "bw" => Saturation(0),
        "sepia" => From3(0.393f, 0.349f, 0.272f, 0.769f, 0.686f, 0.534f, 0.189f, 0.168f, 0.131f),
        "film" => Mul(Mul(Saturation(0.55f), Contrast(0.82f)), Mul(Temperature(0.35f), Brightness(0.04f))),
        "night" => Mul(Mul(Brightness(-0.12f), Temperature(0.6f)), Saturation(0.85f)),
        "cold" => Mul(Temperature(-0.5f), Contrast(1.05f)),
        "protan" => Daltonize(false, 0.152286f, 1.052583f, -0.204868f, 0.114503f, 0.786281f, 0.099216f, -0.003882f, -0.048116f, 1.051998f),
        "deutan" => Daltonize(false, 0.367322f, 0.860646f, -0.227968f, 0.280085f, 0.672501f, 0.047413f, -0.011820f, 0.042940f, 0.968881f),
        "tritan" => Daltonize(true, 1.255528f, -0.076749f, -0.178779f, -0.078411f, 0.930809f, 0.147602f, 0.004733f, 0.691367f, 0.303900f),
        "invert" => Invert(),
        _ => Identity(),
    };

    private static float[,] Identity()
    {
        var m = new float[5, 5];
        for (var i = 0; i < 5; i++) m[i, i] = 1;
        return m;
    }

    /// <summary>3×3 colour mix given column-major as in the usual "out = M · in" notation (r', g', b' rows).</summary>
    private static float[,] From3(float rr, float rg, float rb, float gr, float gg, float gb, float br, float bg, float bb)
    {
        // out.r = rr*r + gr*g + br*b etc. — sepia's classic coefficients are written per input channel.
        var m = Identity();
        m[0, 0] = rr; m[0, 1] = rg; m[0, 2] = rb;
        m[1, 0] = gr; m[1, 1] = gg; m[1, 2] = gb;
        m[2, 0] = br; m[2, 1] = bg; m[2, 2] = bb;
        return m;
    }

    /// <summary>
    /// Colour-blindness correction (daltonization): the colour information the viewer cannot see
    /// (difference to the Machado 2009 simulation, severity 1) is shifted into channels they can see.
    /// Parameters are the simulation matrix in "out = S · in" notation, row by row.
    /// </summary>
    private static float[,] Daltonize(bool blueYellow, params float[] sim)
    {
        float[,] S = { { sim[0], sim[1], sim[2] }, { sim[3], sim[4], sim[5] }, { sim[6], sim[7], sim[8] } };
        var E = blueYellow
            ? new float[,] { { 1, 0, 0.7f }, { 0, 1, 0.7f }, { 0, 0, 0 } }
            : new float[,] { { 0, 0, 0 }, { 0.7f, 1, 0 }, { 0.7f, 0, 1 } };
        var c = new float[3, 3];
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++)
            {
                var sum = 0f;
                for (var k = 0; k < 3; k++) sum += E[i, k] * ((k == j ? 1 : 0) - S[k, j]);
                c[i, j] = (i == j ? 1 : 0) + sum;
            }
        // c is "out = C · in"; the row-vector form is its transpose.
        var m = Identity();
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++) m[j, i] = c[i, j];
        return m;
    }

    private static float[,] Saturation(float s)
    {
        const float lr = 0.2126f, lg = 0.7152f, lb = 0.0722f;
        var m = Identity();
        m[0, 0] = lr + (1 - lr) * s; m[0, 1] = lr * (1 - s); m[0, 2] = lr * (1 - s);
        m[1, 0] = lg * (1 - s); m[1, 1] = lg + (1 - lg) * s; m[1, 2] = lg * (1 - s);
        m[2, 0] = lb * (1 - s); m[2, 1] = lb * (1 - s); m[2, 2] = lb + (1 - lb) * s;
        return m;
    }

    private static float[,] Contrast(float c)
    {
        var m = Identity();
        var t = 0.5f * (1 - c);
        for (var i = 0; i < 3; i++)
        {
            m[i, i] = c;
            m[4, i] = t;
        }
        return m;
    }

    private static float[,] Brightness(float b)
    {
        var m = Identity();
        for (var i = 0; i < 3; i++) m[4, i] = b;
        return m;
    }

    /// <summary>Positive is warmer (more red, less blue), negative is cooler.</summary>
    private static float[,] Temperature(float t)
    {
        var m = Identity();
        m[0, 0] = 1 + 0.12f * t;
        m[1, 1] = 1 + 0.02f * t;
        m[2, 2] = 1 - 0.2f * t;
        return m;
    }

    private static float[,] Invert()
    {
        var m = Identity();
        for (var i = 0; i < 3; i++)
        {
            m[i, i] = -1;
            m[4, i] = 1;
        }
        return m;
    }

    private static float[,] Mul(float[,] a, float[,] b)
    {
        var r = new float[5, 5];
        for (var i = 0; i < 5; i++)
            for (var j = 0; j < 5; j++)
            {
                var sum = 0f;
                for (var k = 0; k < 5; k++) sum += a[i, k] * b[k, j];
                r[i, j] = sum;
            }
        return r;
    }

    private static float[,] Lerp(float[,] a, float[,] b, float t)
    {
        var r = new float[5, 5];
        for (var i = 0; i < 5; i++)
            for (var j = 0; j < 5; j++) r[i, j] = a[i, j] + (b[i, j] - a[i, j]) * t;
        return r;
    }

    private static bool IsIdentity(float[,] m)
    {
        for (var i = 0; i < 5; i++)
            for (var j = 0; j < 5; j++)
                if (Math.Abs(m[i, j] - (i == j ? 1 : 0)) > 1e-4) return false;
        return true;
    }

    private static float[] Flatten(float[,] m)
    {
        var f = new float[25];
        for (var i = 0; i < 5; i++)
            for (var j = 0; j < 5; j++) f[i * 5 + j] = m[i, j];
        return f;
    }
}
