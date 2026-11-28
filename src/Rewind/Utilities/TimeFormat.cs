using System.Globalization;

namespace Rewind.Utilities;

/// <summary>Formatting helpers for durations, sizes and Russian plural forms used by the library and player.</summary>
public static class TimeFormat
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>0:07, 4:32, 1:02:09.</summary>
    public static string Clock(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes}:{t.Seconds:00}";
    }

    /// <summary>Clock with tenths of a second: 0:07.4.</summary>
    public static string ClockPrecise(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        var tenths = t.Milliseconds / 100;
        return $"{Clock(t)}.{tenths}";
    }

    public static string Size(long bytes)
    {
        const double kb = 1024, mb = kb * 1024, gb = mb * 1024;
        return bytes switch
        {
            >= (long)gb => (bytes / gb).ToString("0.0", Ru) + " ГБ",
            >= (long)mb => (bytes / mb).ToString(bytes >= 100 * mb ? "0" : "0.0", Ru) + " МБ",
            >= (long)kb => (bytes / kb).ToString("0", Ru) + " КБ",
            _ => bytes.ToString(Ru) + " Б",
        };
    }

    public static string Date(DateTime t) => t.ToString("d MMMM yyyy, HH:mm", Ru);

    /// <summary>Russian plural: Plural(5, "клип", "клипа", "клипов") → "клипов".</summary>
    public static string Plural(long n, string one, string few, string many)
    {
        var n100 = Math.Abs(n) % 100;
        var n10 = n100 % 10;
        if (n100 is >= 11 and <= 14) return many;
        return n10 switch { 1 => one, >= 2 and <= 4 => few, _ => many };
    }

    /// <summary>"5 минут", "1 минуту", "90 секунд" — for the empty-state hint.</summary>
    public static string BufferLength(int seconds)
    {
        if (seconds % 60 == 0)
        {
            var m = seconds / 60;
            return $"{m} {Plural(m, "минуту", "минуты", "минут")}";
        }
        return $"{seconds} {Plural(seconds, "секунду", "секунды", "секунд")}";
    }
}
