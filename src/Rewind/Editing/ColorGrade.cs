using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Rewind.Editing;

/// <summary>
/// The colour grade as one function of (r, g, b). The export bakes it into a 3D lookup table for ffmpeg's lut3d;
/// the preview shader (Assets/Shaders/Grade.hlsl) evaluates the same formulas, so both look the same.
/// </summary>
public static class ColorGrade
{
    public const int LutSize = 33;

    /// <summary>Filter preset blended by its strength, then the manual correction on top.</summary>
    public static (double R, double G, double B) Apply(double r, double g, double b, ColorSettings c)
    {
        if (Catalog.Filter(c.Filter) is { } preset && c.FilterAmount > 0)
        {
            var (fr, fg, fb) = Grade(r, g, b, preset.Grade);
            var a = Math.Clamp(c.FilterAmount, 0, 1);
            r += (fr - r) * a;
            g += (fg - g) * a;
            b += (fb - b) * a;
        }
        return Grade(r, g, b, new GradeParams(c.Brightness, c.Contrast, c.Saturation, c.Temperature, c.Tint,
            c.Highlights, c.Shadows, c.Fade));
    }

    /// <summary>Total vignette strength, 0..1.</summary>
    public static double Vignette(ColorSettings c) =>
        Math.Clamp(c.Vignette + (Catalog.Filter(c.Filter)?.Grade.Vignette ?? 0) * Math.Clamp(c.FilterAmount, 0, 1), 0, 1);

    private static (double, double, double) Grade(double r, double g, double b, GradeParams p)
    {
        // white balance
        r += 0.12 * p.Temperature;
        b -= 0.12 * p.Temperature;
        g -= 0.08 * p.Tint;
        r += 0.03 * p.Tint;
        b += 0.03 * p.Tint;

        // exposure and contrast
        r += 0.22 * p.Brightness;
        g += 0.22 * p.Brightness;
        b += 0.22 * p.Brightness;
        var k = p.Contrast >= 0 ? 1 + p.Contrast * 1.2 : 1 + p.Contrast * 0.7;
        r = (r - 0.5) * k + 0.5;
        g = (g - 0.5) * k + 0.5;
        b = (b - 0.5) * k + 0.5;

        // tone ranges
        var l = Luma(r, g, b);
        var sw = (1 - Math.Clamp(l, 0, 1)) * (1 - Math.Clamp(l, 0, 1));
        var hw = Math.Clamp(l, 0, 1) * Math.Clamp(l, 0, 1);
        var lift = 0.25 * p.Shadows * sw + 0.25 * p.Highlights * hw;
        r += lift;
        g += lift;
        b += lift;
        r += 0.10 * (p.ShadowTone * sw + p.HighlightTone * hw);
        b -= 0.10 * (p.ShadowTone * sw + p.HighlightTone * hw);

        // saturation
        l = Luma(r, g, b);
        var s = 1 + p.Saturation;
        r = l + (r - l) * s;
        g = l + (g - l) * s;
        b = l + (b - l) * s;

        if (p.Mono > 0)
        {
            r += (l - r) * p.Mono;
            g += (l - g) * p.Mono;
            b += (l - b) * p.Mono;
        }
        if (p.Sepia > 0)
        {
            var sr = 0.393 * r + 0.769 * g + 0.189 * b;
            var sg = 0.349 * r + 0.686 * g + 0.168 * b;
            var sb = 0.272 * r + 0.534 * g + 0.131 * b;
            r += (sr - r) * p.Sepia;
            g += (sg - g) * p.Sepia;
            b += (sb - b) * p.Sepia;
        }

        // matte: lifted blacks, softened whites
        if (p.Fade > 0)
        {
            r = p.Fade * 0.22 + r * (1 - p.Fade * 0.32);
            g = p.Fade * 0.22 + g * (1 - p.Fade * 0.32);
            b = p.Fade * 0.22 + b * (1 - p.Fade * 0.32);
        }
        return (Math.Clamp(r, 0, 1), Math.Clamp(g, 0, 1), Math.Clamp(b, 0, 1));
    }

    private static double Luma(double r, double g, double b) => 0.2126 * r + 0.7152 * g + 0.0722 * b;

    /// <summary>Writes the same grade as an Adobe .cube file for ffmpeg's lut3d.</summary>
    public static void WriteCube(ColorSettings c, string path)
    {
        const int n = LutSize;
        var sb = new StringBuilder();
        sb.Append("LUT_3D_SIZE ").Append(n).Append('\n');
        var inv = CultureInfo.InvariantCulture;
        for (var bi = 0; bi < n; bi++)
        for (var gi = 0; gi < n; gi++)
        for (var ri = 0; ri < n; ri++)
        {
            var (r, g, b) = Apply(ri / (n - 1.0), gi / (n - 1.0), bi / (n - 1.0), c);
            sb.Append(r.ToString("0.######", inv)).Append(' ')
              .Append(g.ToString("0.######", inv)).Append(' ')
              .Append(b.ToString("0.######", inv)).Append('\n');
        }
        File.WriteAllText(path, sb.ToString());
    }
}
