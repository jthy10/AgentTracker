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

    private DateTime _next;
    private LimitState _state = LimitState.Checking;
    private LimitsView? _printed;

    /// <summary>Why the last check failed, for the developer report.</summary>
    public string? Problem { get; private set; }

    /// <summary>Makes the next <see cref="Refresh"/> ask again right away.</summary>
    public void AskSoon() => _next = default;

    public async Task<LimitsView> Refresh(CancellationToken stop)
    {
        if (DateTime.UtcNow >= _next)
        {
            _next = DateTime.UtcNow + Every;
            _state = await Ask(stop);
        }
        var cached = ReadCache();
        var best = cached is { Windows.Count: > 0 } && (_printed is null || cached.AsOf >= _printed.AsOf) ? cached : _printed;
        return best is null ? new(_state == LimitState.Ok ? LimitState.Unavailable : _state, null, [])
            : best with { State = _state, Windows = [.. best.Windows.Where(w => w.ResetsAt is null || w.ResetsAt > DateTime.UtcNow)] };
    }

    private async Task<LimitState> Ask(CancellationToken stop)
    {
        Problem = null;
        if (FindClaude() is not { } exe) { Problem = "claude.exe not found"; return LimitState.Unavailable; }
        try
        {
            var asked = DateTime.UtcNow;
            // /usage is answered by the program itself and spends no tokens.
            using var report = JsonDocument.Parse(await Run(exe, stop,
                "-p", "/usage", "--output-format", "json", "--no-session-persistence", "--strict-mcp-config"));
            var text = report.RootElement.GetProperty("result").GetString() ?? "";
            if (ReadCache()?.AsOf >= asked) return LimitState.Ok;

            // Some versions only print the limits and leave the cached copy alone.
            var lines = Regex.Matches(text, @"^\W*(?<l>[^:\n]+):\s*(?<p>\d+(\.\d+)?)% used(?:.*?resets (?<r>[^(\n]+?)\s*(?:\((?<z>[^)\n]+)\))?\s*$)?", RegexOptions.Multiline)
                .Select(m => new LimitView(Label(m.Groups["l"].Value.Trim()),
                    double.Parse(m.Groups["p"].Value, System.Globalization.CultureInfo.InvariantCulture),
                    ResetTime(m.Groups["r"].Value, m.Groups["z"].Value))).ToList();
            if (lines.Count > 0) { _printed = new(LimitState.Ok, DateTime.UtcNow, lines); return LimitState.Ok; }

            // Signed out, the report still succeeds but leaves the limits out.
            Problem = $"no limits in the report from {exe}";
            using var auth = JsonDocument.Parse(await Run(exe, stop, "auth", "status"));
            return auth.RootElement.TryGetProperty("loggedIn", out var on) && on.ValueKind == JsonValueKind.False
                ? LimitState.SignInNeeded : LimitState.Unavailable;
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException
            or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            stop.ThrowIfCancellationRequested();
            Problem = $"{exe}: {e.Message}";
            return LimitState.Unavailable;
        }
    }

    private static string Label(string printed) => printed switch
    {
        "Current session" => "5-hour limit",
        "Current week (all models)" => "Weekly limit",
        _ => printed.Replace("Current week", "Weekly")
    };

    /// <summary>Reads "Dec 28, 5:40am" in the named time zone; null when it is written some other way.</summary>
    private static DateTime? ResetTime(string text, string zone)
    {
        string[] formats = ["MMM d, h:mmtt", "MMM d, htt", "h:mmtt", "htt"];
        if (!DateTime.TryParseExact(text.Trim(), formats, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var at)) return null;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var tz)) tz = TimeZoneInfo.Local;
        try
        {
            var utc = TimeZoneInfo.ConvertTimeToUtc(at, tz);
            // The year is never printed, and the date is left out when it is close.
            if (utc < DateTime.UtcNow.AddDays(-30)) utc = utc.AddYears(1);
            else if (utc < DateTime.UtcNow && !text.Contains(',')) utc = utc.AddDays(1);
            return utc;
        }
        catch (ArgumentException) { return null; }   // a time skipped by daylight saving
    }

    private static async Task<string> Run(string exe, CancellationToken stop, params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args)
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath(),
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            p.StandardInput.Close();
            var errors = p.StandardError.ReadToEndAsync(limit.Token);
            var text = await p.StandardOutput.ReadToEndAsync(limit.Token);
            await errors;
            await p.WaitForExitAsync(limit.Token);
            return text;
        }
        finally { if (!p.HasExited) p.Kill(true); }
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
                found.Add(new(kind switch { "session" => "5-hour limit", "weekly_all" => "Weekly limit",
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
        if (FindClaude() is not { } exe) return false;
        try { Process.Start(new ProcessStartInfo(exe, "auth login") { UseShellExecute = true })?.Dispose(); return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static string? FindClaude()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var installed = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(home, ".local", "bin")).Select(d => Path.Combine(d.Trim('"'), "claude.exe")).FirstOrDefault(File.Exists);
        if (installed != null) return installed;

        // Otherwise use the newest copy that the Claude desktop app keeps for itself.
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true };
        return new[] { Path.Combine(roaming, "Claude", "claude-code") }
            .Concat(Directory.Exists(Path.Combine(local, "Claude-Data"))
                ? Directory.EnumerateDirectories(Path.Combine(local, "Claude-Data")).Select(d => Path.Combine(d, "claude-code")) : [])
            .Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d, "claude.exe", opts))
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }
}
