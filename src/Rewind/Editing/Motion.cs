using System.Globalization;

namespace Rewind.Editing;

/// <summary>Placement changes on top of an item's own look. Dx and Dy are fractions of the frame size.</summary>
public readonly record struct Pose(double Scale = 1, double Dx = 0, double Dy = 0, double Rotation = 0, double Opacity = 1)
{
    public static readonly Pose Identity = new(1, 0, 0, 0, 1);

    public Pose Then(Pose o) => new(Scale * o.Scale, Dx + o.Dx, Dy + o.Dy, Rotation + o.Rotation, Opacity * o.Opacity);
}

/// <summary>
/// Time curves of animations and effects. The preview evaluates them directly; the exporter writes the same formulas
/// as ffmpeg expressions (the *Expr methods), so both move identically.
/// </summary>
public static class Motion
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static double Ease(double e) => 1 - Math.Pow(1 - Math.Clamp(e, 0, 1), 3);

    private static double BackOut(double e)
    {
        e = Math.Clamp(e, 0, 1);
        const double c = 1.70158;
        return 1 + (c + 1) * Math.Pow(e - 1, 3) + c * Math.Pow(e - 1, 2);
    }

    /// <summary>
    /// Pose of an animation at progress <paramref name="e"/> (0 = hidden, 1 = settled).
    /// <paramref name="distance"/> is how far slides travel, as a fraction of the frame.
    /// </summary>
    public static Pose Anim(string id, double e, double distance)
    {
        if (string.IsNullOrEmpty(id) || e >= 1) return Pose.Identity;
        e = Math.Clamp(e, 0, 1);
        var E = Ease(e);
        return id switch
        {
            "fade" => new Pose(Opacity: e),
            "zoomin" => new Pose(Scale: 0.6 + 0.4 * E, Opacity: e),
            "zoomout" => new Pose(Scale: 1.4 - 0.4 * E, Opacity: e),
            "slideleft" => new Pose(Dx: (1 - E) * distance, Opacity: Math.Min(1, e * 2)),
            "slideright" => new Pose(Dx: -(1 - E) * distance, Opacity: Math.Min(1, e * 2)),
            "slideup" => new Pose(Dy: (1 - E) * distance, Opacity: Math.Min(1, e * 2)),
            "slidedown" => new Pose(Dy: -(1 - E) * distance, Opacity: Math.Min(1, e * 2)),
            "spin" => new Pose(Scale: 0.3 + 0.7 * E, Rotation: -(1 - E) * 180, Opacity: e),
            "pop" => new Pose(Scale: Math.Max(0.01, BackOut(e)), Opacity: Math.Min(1, e * 3)),
            _ => Pose.Identity,
        };
    }

    /// <summary>Entrance and exit combined for an item of length <paramref name="len"/> at local time <paramref name="t"/>.</summary>
    public static Pose InOut(string animIn, double inSec, string animOut, double outSec, double t, double len, double distance)
    {
        var pose = Pose.Identity;
        if (!string.IsNullOrEmpty(animIn) && inSec > 0 && t < inSec) pose = pose.Then(Anim(animIn, t / inSec, distance));
        if (!string.IsNullOrEmpty(animOut) && outSec > 0 && t > len - outSec) pose = pose.Then(Anim(animOut, (len - t) / outSec, distance));
        return pose;
    }

    /// <summary>Animation lengths limited so entrance and exit never overlap.</summary>
    public static (double In, double Out) Fit(string animIn, double inSec, string animOut, double outSec, double len)
    {
        var i = string.IsNullOrEmpty(animIn) ? 0 : Math.Clamp(inSec, 0.1, 5);
        var o = string.IsNullOrEmpty(animOut) ? 0 : Math.Clamp(outSec, 0.1, 5);
        if (i + o > len && i + o > 0)
        {
            var k = len / (i + o);
            i *= k;
            o *= k;
        }
        return (i, o);
    }

    // ---------------------------------------------------------------- looping motions

    /// <summary>Pose of a looping motion at local time <paramref name="t"/>.</summary>
    public static Pose Combo(string id, double t) => id switch
    {
        "swing" => new Pose(Rotation: 6 * Math.Sin(t * Math.PI * 2 / 1.6)),
        "pulse" => new Pose(Scale: 1 + 0.06 * Math.Sin(t * Math.PI * 2 / 0.9)),
        "bounce" => new Pose(Dy: -0.04 * Math.Abs(Math.Sin(t * Math.PI / 0.6))),
        "float" => new Pose(Dy: 0.02 * Math.Sin(t * Math.PI * 2 / 2.4)),
        "jitter" => new Pose(Dx: 0.006 * Math.Sin(t * 53), Dy: 0.006 * Math.Cos(t * 47)),
        "spin" => new Pose(Rotation: t * 90),
        _ => Pose.Identity,
    };

    /// <summary>The same looping motion as ffmpeg expressions: scale, shift x, shift y (fractions), angle.</summary>
    public static (string Scale, string Dx, string Dy, string Rot) ComboExpr(string id, string t) => id switch
    {
        "swing" => ("1", "0", "0", $"6*sin(({t})*PI*2/1.6)"),
        "pulse" => ($"(1+0.06*sin(({t})*PI*2/0.9))", "0", "0", "0"),
        "bounce" => ("1", "0", $"(-0.04*abs(sin(({t})*PI/0.6)))", "0"),
        "float" => ("1", "0", $"(0.02*sin(({t})*PI*2/2.4))", "0"),
        "jitter" => ("1", $"(0.006*sin(({t})*53))", $"(0.006*cos(({t})*47))", "0"),
        "spin" => ("1", "0", "0", $"(({t})*90)"),
        _ => ("1", "0", "0", "0"),
    };

    /// <summary>Joins two expressions with an operator, skipping neutral parts.</summary>
    public static string Join(string a, string b, string op, string neutral) =>
        a == neutral ? b : b == neutral ? a : $"({a}){op}({b})";

    // ---------------------------------------------------------------- effects

    /// <summary>Picture shift and zoom of a moving-camera effect at effect time <paramref name="t"/>.</summary>
    public static (double Scale, double Dx, double Dy) Camera(string effect, double intensity, double t) => effect switch
    {
        "shake" => (1.08, 0.025 * intensity * Math.Sin(t * 41), 0.025 * intensity * Math.Cos(t * 33)),
        "pulse" => (1 + 0.12 * intensity * Math.Abs(Math.Sin(Math.PI * 2 * t)), 0, 0),
        _ => (1, 0, 0),
    };

    /// <summary>White flash amount, 0..1: two quick bursts per second.</summary>
    public static double Flash(double intensity, double t)
    {
        var phase = t % 0.5;
        return phase < 0.18 ? intensity * Math.Pow(1 - phase / 0.18, 2) : 0;
    }

    // ---------------------------------------------------------------- ffmpeg expressions

    private static string F(double v) => v.ToString("0.######", Inv);

    /// <summary>Eased progress for an animation running over [from, from+dur] of variable <paramref name="v"/>, rising or falling.</summary>
    private static string Progress(string v, double from, double dur, bool rising) => rising
        ? $"clip(({v}-{F(from)})/{F(dur)},0,1)"
        : $"clip(({F(from + dur)}-{v})/{F(dur)},0,1)";

    private static string EaseExpr(string e) => $"(1-pow(1-{e},3))";

    /// <summary>One multiplicative term of the scale for an animation, as an ffmpeg expression.</summary>
    private static string ScaleTerm(string id, string e) => id switch
    {
        "zoomin" => $"(0.6+0.4*{EaseExpr(e)})",
        "zoomout" => $"(1.4-0.4*{EaseExpr(e)})",
        "spin" => $"(0.3+0.7*{EaseExpr(e)})",
        "pop" => $"max(0.01,1+2.70158*pow({e}-1,3)+1.70158*pow({e}-1,2))",
        _ => "1",
    };

    private static string ShiftTerm(string id, string e, bool x, double distance) => (id, x) switch
    {
        ("slideleft", true) => $"((1-{EaseExpr(e)})*{F(distance)})",
        ("slideright", true) => $"(-(1-{EaseExpr(e)})*{F(distance)})",
        ("slideup", false) => $"((1-{EaseExpr(e)})*{F(distance)})",
        ("slidedown", false) => $"(-(1-{EaseExpr(e)})*{F(distance)})",
        _ => "0",
    };

    private static string RotTerm(string id, string e) => id == "spin" ? $"(-(1-{EaseExpr(e)})*180)" : "0";

    /// <summary>
    /// Scale, shift (fraction of frame) and rotation (degrees) of entrance and exit as ffmpeg expressions of
    /// <paramref name="v"/>, the local time variable. Opacity is handled separately with fade filters.
    /// </summary>
    public static (string Scale, string Dx, string Dy, string Rot) InOutExpr(string v, string animIn, double inSec,
        string animOut, double outSec, double len, double distance)
    {
        var scale = new List<string>();
        var dx = new List<string>();
        var dy = new List<string>();
        var rot = new List<string>();
        void Add(string id, string e)
        {
            scale.Add(ScaleTerm(id, e));
            dx.Add(ShiftTerm(id, e, true, distance));
            dy.Add(ShiftTerm(id, e, false, distance));
            rot.Add(RotTerm(id, e));
        }
        if (!string.IsNullOrEmpty(animIn) && inSec > 0) Add(animIn, Progress(v, 0, inSec, rising: true));
        if (!string.IsNullOrEmpty(animOut) && outSec > 0) Add(animOut, Progress(v, len - outSec, outSec, rising: false));
        static string Join(List<string> parts, string op, string empty)
        {
            var real = parts.Where(p => p != "1" && p != "0").ToList();
            return real.Count == 0 ? empty : string.Join(op, real);
        }
        return (Join(scale, "*", "1"), Join(dx, "+", "0"), Join(dy, "+", "0"), Join(rot, "+", "0"));
    }

    /// <summary>Opacity ramps of an animation for a linear fade filter: (fade-in seconds, fade-out seconds).</summary>
    public static (double In, double Out) FadeRamps(string animIn, double inSec, string animOut, double outSec)
    {
        static double Ramp(string id, double sec) => id switch
        {
            "" => 0,
            "slideleft" or "slideright" or "slideup" or "slidedown" => sec / 2,
            "pop" => sec / 3,
            _ => sec,
        };
        return (string.IsNullOrEmpty(animIn) ? 0 : Ramp(animIn, inSec), string.IsNullOrEmpty(animOut) ? 0 : Ramp(animOut, outSec));
    }

    public static string CameraExpr(string effect, double intensity, string t, out string scale) => effect switch
    {
        "shake" => (scale = "1.08", $"{F(0.025 * intensity)}*sin(({t})*41)|{F(0.025 * intensity)}*cos(({t})*33)").Item2,
        "pulse" => (scale = $"(1+{F(0.12 * intensity)}*abs(sin(2*PI*({t}))))", "0|0").Item2,
        _ => (scale = "1", "0|0").Item2,
    };

    public static string FlashExpr(double intensity, string t) =>
        $"if(lt(mod({t},0.5),0.18),{F(intensity)}*pow(1-mod({t},0.5)/0.18,2),0)";
}
