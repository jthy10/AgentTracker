using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentTracker;

/// <param name="Model">The kind of model this limit is for, such as Opus, or null when it is for all of them.</param>
public sealed record LimitView(string Label, double Percent, DateTime? ResetsAt, string? Model = null)
{
    /// <summary>Whether this limit can stop a chat with this model. When in doubt, it can.</summary>
    public bool AppliesTo(string? model) => Model is null || model is null || model.Contains(Model.Split(' ')[0], StringComparison.OrdinalIgnoreCase);
}
public enum LimitState { Checking, Ok, SignInNeeded, Unavailable }
/// <param name="NoSession">The plan has weekly limits but no 5-hour one, so there are no 5-hour sessions to start.</param>
public sealed record LimitsView(LimitState State, DateTime? AsOf, IReadOnlyList<LimitView> Windows, bool NoSession = false);

/// <summary>
/// Plan limits (5-hour, weekly). The official claude program is asked for its own usage report every few
/// minutes and the result is read from the copy it keeps. This app never reads or sends a login token.
/// </summary>
public sealed partial class Limits
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5), Idle = TimeSpan.FromMinutes(15);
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

    /// <summary>
    /// Whether a chat has worked since the last check. Starting claude is by far the most work this app causes, and
    /// without a chat the limits hardly move, so then it is asked less often.
    /// </summary>
    public bool Busy { get; set; } = true;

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
            _next = DateTime.UtcNow + (Busy ? Every : Idle);
            Busy = false;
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
            var lines = Printed().Matches(text)
                .Select(m => new LimitView(Label(m.Groups["l"].Value.Trim()),
                    double.Parse(m.Groups["p"].Value, System.Globalization.CultureInfo.InvariantCulture),
                    ResetTime(m.Groups["r"].Value, m.Groups["z"].Value, DateTime.UtcNow), OnlyFor(m.Groups["l"].Value))).ToList();
            if (lines.Count > 0) { _printed = FromReport(DateTime.UtcNow, lines); return LimitState.Ok; }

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

    [GeneratedRegex(@"^\W*(?<l>[^:\n]+):\s*(?<p>\d+(\.\d+)?)% used(?:.*?resets (?<r>[^(\n]+?)\s*(?:\((?<z>[^)\n]+)\))?\s*$)?", RegexOptions.Multiline)]
    private static partial Regex Printed();

    /// <summary>The printed report leaves out a limit the plan doesn't have.</summary>
    public static LimitsView FromReport(DateTime at, IReadOnlyList<LimitView> lines) =>
        new(LimitState.Ok, at, lines, lines.Any(l => l.Label == "Weekly limit") && lines.All(l => l.Label != SessionLabel));

    /// <summary>"Current week (Sonnet only)" is for Sonnet; "Current week (all models)" is for every model.</summary>
    public static string? OnlyFor(string printed) =>
        Bracketed().Match(printed) is { Success: true } m && !m.Groups[1].Value.StartsWith("all", StringComparison.OrdinalIgnoreCase) ? m.Groups[1].Value : null;
    [GeneratedRegex(@"\((.+?)(?: only)?\)")] private static partial Regex Bracketed();

    private static string Label(string printed) => printed switch
    {
        "Current session" => SessionLabel,
        "Current week (all models)" => "Weekly limit",
        _ => printed.Replace("Current week", "Weekly")
    };

    /// <summary>
    /// Reads "Dec 28, 5:40am", "Jan 6, 2027, 1am" or "5:40am" in the named time zone, as the first such time after the given moment.
    /// Null when it is written some other way.
    /// </summary>
    public static DateTime? ResetTime(string text, string zone, DateTime after)
    {
        string[] full = ["MMM d, yyyy, h:mmtt", "MMM d, yyyy, htt"], dated = ["MMM d, h:mmtt", "MMM d, htt"], timeOnly = ["h:mmtt", "htt"];
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var tz = Zone(zone);
        var from = TimeZoneInfo.ConvertTimeFromUtc(after, tz);
        DateTime at;
        if (DateTime.TryParseExact(text.Trim(), full, inv, default, out at)) { }   // the year is printed when it isn't this one
        else if (DateTime.TryParseExact($"{from.Year} {text.Trim()}", [.. dated.Select(f => "yyyy " + f)], inv, default, out at))
        { if (at < from.AddDays(-30)) at = at.AddYears(1); }
        else if (DateTime.TryParseExact(text.Trim(), timeOnly, inv, default, out at))
        { at = from.Date + at.TimeOfDay; if (at < from) at = at.AddDays(1); }
        else return null;
        try { return TimeZoneInfo.ConvertTimeToUtc(at, tz); }
        catch (ArgumentException) { return null; }   // a time skipped by daylight saving
    }

    /// <summary>The zone with this name, which Claude Code writes the way "America/Denver" does, or else this PC's own.</summary>
    private static unsafe TimeZoneInfo Zone(string name)
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById(name, out var tz)) return tz;
        try
        {
            // Windows' own names differ, and its ICU library knows both. It is large, so it is only asked here.
            var windows = stackalloc char[128];
            int error = 0, n;
            fixed (char* p = name) n = GetWindowsTimeZoneID(p, name.Length, windows, 128, &error);
            if (error <= 0 && n is > 0 and < 128 && TimeZoneInfo.TryFindSystemTimeZoneById(new string(windows, 0, n), out tz)) return tz;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return TimeZoneInfo.Local;
    }

    [System.Runtime.InteropServices.LibraryImport("icu.dll", EntryPoint = "ucal_getWindowsTimeZoneID")]
    private static unsafe partial int GetWindowsTimeZoneID(char* id, int length, char* result, int capacity, int* error);

    private (DateTime Written, long Length) _cacheSeen;
    private LimitsView? _cache;

    private LimitsView? ReadCache()
    {
        try
        {
            var file = new FileInfo(StateFile);
            if (!file.Exists) return null;
            var now = (file.LastWriteTimeUtc, file.Length);
            if (now == _cacheSeen) return _cache;
            _cache = ParseCache();
            // Caught while it was being written: look again next time.
            _cacheSeen = _cache is null ? default : now;
            return _cache;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static LimitsView? ParseCache()
    {
        try
        {
            using var fs = new FileStream(StateFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            return FromCache(doc.RootElement);
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException
            or UnauthorizedAccessException or FormatException or ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>The limits in the copy Claude Code keeps of its usage report, or null when there is none.</summary>
    public static LimitsView? FromCache(JsonElement root)
    {
        if (!root.TryGetProperty("cachedUsageUtilization", out var c)) return null;
        var asOf = DateTimeOffset.FromUnixTimeMilliseconds(c.GetProperty("fetchedAtMs").GetInt64()).UtcDateTime;
        var found = new List<LimitView>();
        var use = c.GetProperty("utilization");
        foreach (var l in use.GetProperty("limits").EnumerateArray())
        {
            DateTime? resets = l.TryGetProperty("resets_at", out var r) && r.ValueKind == JsonValueKind.String
                && r.TryGetDateTimeOffset(out var at) ? at.UtcDateTime : null;
            var kind = l.GetProperty("kind").GetString() ?? "";
            var model = l.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.Object && scope.TryGetProperty("model", out var of)
                ? Calls.Str(of, "display_name") is { Length: > 0 } called ? called : null : null;
            found.Add(new(kind switch { "weekly_scoped" when model != null => $"Weekly {model}", "session" => SessionLabel, "weekly_all" => "Weekly limit",
                _ => char.ToUpper(kind.FirstOrDefault('?')) + kind[Math.Min(1, kind.Length)..].Replace('_', ' ') },
                l.GetProperty("percent").GetDouble(), resets, model));
        }
        // Only a plan without the limit says so outright: between sessions the others still list it, at 0%.
        var none = use.TryGetProperty("five_hour", out var five) && five.ValueKind == JsonValueKind.Null
            && found.Any(w => w.Label == "Weekly limit") && found.All(w => w.Label != SessionLabel);
        return new(LimitState.Ok, asOf, found, none);
    }

    /// <summary>Opens the official sign-in in its own window; the person completes it there. Null when it can't be opened.</summary>
    public static Process? OpenSignIn() => ClaudeCli.OpenWindow(ClaudeCli.Find(), "auth login");
}
