using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentTracker;

/// <summary>Numbers, times and model names the way the window shows them.</summary>
public static partial class Words
{
    public static string Short(TimeSpan t) =>
        t.TotalSeconds < 60 ? $"{(int)t.TotalSeconds}s"
        : t.TotalHours < 1 ? $"{t.Minutes}m {t.Seconds:00}s"
        : $"{(int)t.TotalHours}h {t.Minutes:00}m";

    public static string Count(long n) => n switch
    {
        < 1000 => n.ToString(),
        < 999_500 => $"{n / 1000.0:0}K",
        < 10_000_000 => (n / 1e6).ToString("0.0", CultureInfo.CurrentCulture) + "M",
        < 1_000_000_000 => $"{n / 1e6:0}M",
        _ => (n / 1e9).ToString("0.0", CultureInfo.CurrentCulture) + "B"
    };

    public static string Rough(TimeSpan t) =>
        t.TotalSeconds < 60 ? "< 1 min"
        : t.TotalMinutes < 60 ? $"~{Math.Ceiling(t.TotalMinutes)} min"
        : $"~{(int)t.TotalHours}h {t.Minutes:00}m";

    public static string Resets(DateTime? at) => at is null ? "" : "resets in " + ((at.Value - DateTime.UtcNow) switch
    {
        { TotalDays: >= 1 } t => $"{t.Days}d {t.Hours}h",
        { TotalHours: >= 1 } t => $"{t.Hours}h {t.Minutes:00}m",
        var t => $"{Math.Max(1, (int)t.TotalMinutes)}m"
    });

    /// <summary>claude-opus-5-6 becomes Opus 5.6.</summary>
    public static string Model(string? id)
    {
        if (id is null) return "";
        if (id.StartsWith("gpt-")) return "GPT-" + string.Join(" ", id[4..].Split('-').Select(w => w.Length == 0 ? w : char.ToUpper(w[0]) + w[1..]));
        var m = Claude().Match(id);
        return !m.Success ? id : char.ToUpper(m.Groups[1].Value[0]) + m.Groups[1].Value[1..] + " " + m.Groups[2].Value
            + (m.Groups[3].Success ? "." + m.Groups[3].Value : "");
    }

    [GeneratedRegex(@"^claude-([a-z]+)-(\d+)(?:-(\d{1,2}))?(?!\d)")] private static partial Regex Claude();
}
