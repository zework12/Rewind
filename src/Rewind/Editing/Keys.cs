using System.Globalization;

namespace Rewind.Editing;

/// <summary>Keyframe maths: linear interpolation for the preview and the same curve as an ffmpeg expression.</summary>
public static class Keys
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Keyframes closer than this are the same moment.</summary>
    public const double Tolerance = 0.04;

    /// <summary>Placement at local time <paramref name="t"/>; before the first and after the last key it holds.</summary>
    public static Keyframe At(IReadOnlyList<Keyframe> keys, double t)
    {
        if (keys.Count == 1 || t <= keys[0].Time) return keys[0];
        if (t >= keys[^1].Time) return keys[^1];
        for (var i = 1; i < keys.Count; i++)
        {
            if (t > keys[i].Time) continue;
            var a = keys[i - 1];
            var b = keys[i];
            var k = (t - a.Time) / Math.Max(1e-6, b.Time - a.Time);
            return new Keyframe(t, L(a.Scale, b.Scale, k), L(a.X, b.X, k), L(a.Y, b.Y, k), L(a.Rotation, b.Rotation, k),
                L(a.Opacity, b.Opacity, k));
        }
        return keys[^1];
    }

    private static double L(double a, double b, double k) => a + (b - a) * k;

    /// <summary>Adds a keyframe, replacing one at the same moment; the list stays sorted.</summary>
    public static IReadOnlyList<Keyframe> Upsert(IReadOnlyList<Keyframe> keys, Keyframe key) =>
        keys.Where(k => Math.Abs(k.Time - key.Time) > Tolerance).Append(key).OrderBy(k => k.Time).ToList();

    public static IReadOnlyList<Keyframe> RemoveAt(IReadOnlyList<Keyframe> keys, double time) =>
        keys.Where(k => Math.Abs(k.Time - time) > Tolerance).ToList();

    public static bool HasKeyAt(IReadOnlyList<Keyframe> keys, double time) => keys.Any(k => Math.Abs(k.Time - time) <= Tolerance);

    /// <summary>Whether a property actually changes between keyframes.</summary>
    public static bool Varies(IReadOnlyList<Keyframe> keys, Func<Keyframe, double> pick) =>
        keys.Count > 1 && keys.Any(k => Math.Abs(pick(k) - pick(keys[0])) > 1e-9);

    /// <summary>The interpolated property as an ffmpeg expression of <paramref name="t"/> (local time).</summary>
    public static string Expr(IReadOnlyList<Keyframe> keys, Func<Keyframe, double> pick, string t)
    {
        string F(double v) => v.ToString("0.######", Inv);
        if (keys.Count == 0) return "0";
        var expr = F(pick(keys[^1]));
        for (var i = keys.Count - 1; i >= 1; i--)
        {
            var a = keys[i - 1];
            var b = keys[i];
            var seg = $"({F(pick(a))}+({F(pick(b) - pick(a))})*(({t})-{F(a.Time)})/{F(Math.Max(1e-6, b.Time - a.Time))})";
            expr = $"if(lt({t},{F(b.Time)}),{seg},{expr})";
        }
        return $"if(lt({t},{F(keys[0].Time)}),{F(pick(keys[0]))},{expr})";
    }
}
