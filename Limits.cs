using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentTracker;

public sealed record LimitView(string Label, double Percent, DateTime? ResetsAt);
public enum LimitState { Checking, Ok, SignInNeeded, Unavailable }
public sealed record LimitsView(LimitState State, DateTime? AsOf, IReadOnlyList<LimitView> Windows);

/// <summary>
/// Plan limits (5-hour, weekly). The official claude program is asked for its own usage report every few
/// minutes and the result is read from the copy it keeps. This app never reads or sends a login token.
/// </summary>
public sealed class Limits
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    private static readonly string StateFile = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } d
        ? Path.Combine(d, ".claude.json")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");

    public const string SessionLabel = "5-hour limit";

    private DateTime _next;
    private LimitState _state = LimitState.Checking;
    private LimitsView? _printed;
    private DateTime _ignoreBefore;

    /// <summary>Why the last check failed, for the developer report.</summary>
    public string? Problem { get; private set; }

    /// <summary>Makes the next <see cref="Refresh"/> ask again right away.</summary>
    public void AskSoon() => _next = default;

    /// <summary>Signs Claude Code on this PC out through the official program. Returns what went wrong, or null.</summary>
    public async Task<string?> SignOut(CancellationToken stop)
    {
        if (ClaudeCli.Find() is not { } exe) return "Claude Code wasn't found.";
        try
        {
            var (code, output) = await ClaudeCli.Run(exe, Path.GetTempPath(), stop, "auth", "logout");
            if (code != 0) return output.Trim().Split('\n')[0].Trim();
            _ignoreBefore = DateTime.UtcNow;   // the copy on disk may still hold the old account's limits
            _printed = null;
            _state = LimitState.SignInNeeded;
            AskSoon();
            return null;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        { return e.Message; }
    }

    public async Task<LimitsView> Refresh(CancellationToken stop)
    {
        if (DateTime.UtcNow >= _next)
        {
            _next = DateTime.UtcNow + Every;
            _state = await Ask(stop);
        }
        var cached = ReadCache() is { } c && c.AsOf > _ignoreBefore ? c : null;
        var best = cached is { Windows.Count: > 0 } && (_printed is null || cached.AsOf >= _printed.AsOf) ? cached : _printed;
        return best is null ? new(_state == LimitState.Ok ? LimitState.Unavailable : _state, null, [])
            : best with { State = _state, Windows = [.. best.Windows.Where(w => w.ResetsAt is null || w.ResetsAt > DateTime.UtcNow)] };
    }

    private async Task<LimitState> Ask(CancellationToken stop)
    {
        Problem = null;
        if (ClaudeCli.Find() is not { } exe) { Problem = "claude.exe not found"; return LimitState.Unavailable; }
        try
        {
            var asked = DateTime.UtcNow;
            // /usage is answered by the program itself and spends no tokens.
            using var report = JsonDocument.Parse(await Ask(exe, stop,
                "-p", "/usage", "--output-format", "json", "--no-session-persistence", "--strict-mcp-config"));
            var text = report.RootElement.GetProperty("result").GetString() ?? "";
            if (ReadCache()?.AsOf >= asked) return LimitState.Ok;

            // Some versions only print the limits and leave the cached copy alone.
            var lines = Regex.Matches(text, @"^\W*(?<l>[^:\n]+):\s*(?<p>\d+(\.\d+)?)% used(?:.*?resets (?<r>[^(\n]+?)\s*(?:\((?<z>[^)\n]+)\))?\s*$)?", RegexOptions.Multiline)
                .Select(m => new LimitView(Label(m.Groups["l"].Value.Trim()),
                    double.Parse(m.Groups["p"].Value, System.Globalization.CultureInfo.InvariantCulture),
                    ResetTime(m.Groups["r"].Value, m.Groups["z"].Value, DateTime.UtcNow))).ToList();
            if (lines.Count > 0) { _printed = new(LimitState.Ok, DateTime.UtcNow, lines); return LimitState.Ok; }

            // Signed out, the report still succeeds but leaves the limits out.
            Problem = $"no limits in the report from {exe}";
            using var auth = JsonDocument.Parse(await Ask(exe, stop, "auth", "status"));
            if (!auth.RootElement.TryGetProperty("loggedIn", out var on) || on.ValueKind != JsonValueKind.False) return LimitState.Unavailable;
            _printed = null;
            return LimitState.SignInNeeded;
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException
            or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            stop.ThrowIfCancellationRequested();
            Problem = $"{exe}: {e.Message}";
            return LimitState.Unavailable;
        }
    }

    private static async Task<string> Ask(string exe, CancellationToken stop, params string[] args) =>
        (await ClaudeCli.Run(exe, Path.GetTempPath(), stop, args)).Output;

    private static string Label(string printed) => printed switch
    {
        "Current session" => SessionLabel,
        "Current week (all models)" => "Weekly limit",
        _ => printed.Replace("Current week", "Weekly")
    };

    /// <summary>
    /// Reads "Dec 28, 5:40am" or "5:40am" in the named time zone, as the first such time after the given moment.
    /// Null when it is written some other way.
    /// </summary>
    public static DateTime? ResetTime(string text, string zone, DateTime after)
    {
        string[] dated = ["MMM d, h:mmtt", "MMM d, htt"], timeOnly = ["h:mmtt", "htt"];
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var tz)) tz = TimeZoneInfo.Local;
        var from = TimeZoneInfo.ConvertTimeFromUtc(after, tz);
        DateTime at;
        if (DateTime.TryParseExact($"{from.Year} {text.Trim()}", [.. dated.Select(f => "yyyy " + f)], inv, default, out at))
        { if (at < from.AddDays(-30)) at = at.AddYears(1); }   // the year is never printed
        else if (DateTime.TryParseExact(text.Trim(), timeOnly, inv, default, out at))
        { at = from.Date + at.TimeOfDay; if (at < from) at = at.AddDays(1); }
        else return null;
        try { return TimeZoneInfo.ConvertTimeToUtc(at, tz); }
        catch (ArgumentException) { return null; }   // a time skipped by daylight saving
    }

    private static LimitsView? ReadCache()
    {
        try
        {
            using var fs = new FileStream(StateFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (!doc.RootElement.TryGetProperty("cachedUsageUtilization", out var c)) return null;
            var asOf = DateTimeOffset.FromUnixTimeMilliseconds(c.GetProperty("fetchedAtMs").GetInt64()).UtcDateTime;
            var found = new List<LimitView>();
            foreach (var l in c.GetProperty("utilization").GetProperty("limits").EnumerateArray())
            {
                DateTime? resets = l.TryGetProperty("resets_at", out var r) && r.ValueKind == JsonValueKind.String
                    && r.TryGetDateTimeOffset(out var at) ? at.UtcDateTime : null;
                var kind = l.GetProperty("kind").GetString() ?? "";
                found.Add(new(kind switch { "session" => SessionLabel, "weekly_all" => "Weekly limit",
                    _ => char.ToUpper(kind.FirstOrDefault('?')) + kind[Math.Min(1, kind.Length)..].Replace('_', ' ') },
                    l.GetProperty("percent").GetDouble(), resets));
            }
            return new(LimitState.Ok, asOf, found);
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException
            or UnauthorizedAccessException or FormatException) { return null; }
    }

    /// <summary>Opens the official sign-in in its own window; the person completes it there.</summary>
    public static bool OpenSignIn()
    {
        if (ClaudeCli.Find() is not { } exe) return false;
        try { Process.Start(new ProcessStartInfo(exe, "auth login") { UseShellExecute = true })?.Dispose(); return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
