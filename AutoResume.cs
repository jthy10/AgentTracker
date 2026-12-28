using System.IO;
using System.Text.Json;

namespace AgentTracker;

/// <summary>A chat that was cut off by a usage limit and has not moved since.</summary>
public sealed record LimitStop(string SessionId, string Title, string Cwd, string? Model, string Mode, DateTime At, DateTime ResetsAt)
{
    // A resumed copy of a chat repeats the original's records, so the moment of the stop identifies it, not the chat.
    public string Key => At.ToString("O");
}

/// <summary>
/// Continues chats after a usage limit resets, through the official "claude --bg --resume".
/// Each stop is resumed at most once, and only if nothing else has continued the chat first.
/// </summary>
public sealed class AutoResume
{
    // Claude Code can continue an open chat by itself; it gets this long to do so before this app steps in.
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);
    // Work that reset long ago (the PC was off) is left for the person to restart.
    private static readonly TimeSpan TooLate = TimeSpan.FromHours(6);
    private const int MaxPerDay = 3;
    private const string Message = "The usage limit has reset. Check where things stand, then continue the task you were working on.";

    private sealed record Attempt(string SessionId, DateTime At, bool Ok);
    private sealed record Saved(bool Enabled, Dictionary<string, Attempt> Attempts);

    private readonly string _file;
    private readonly Func<LimitStop, CancellationToken, Task<string?>> _resume;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Attempt> _attempts = [];
    private bool _enabled;

    /// <param name="resume">Continues one chat; returns what went wrong, or null.</param>
    public AutoResume(string file, Func<LimitStop, CancellationToken, Task<string?>>? resume = null)
    {
        _file = file;
        _resume = resume ?? Launch;
        try
        {
            if (JsonSerializer.Deserialize<Saved>(File.ReadAllText(file)) is not { } s) return;
            _enabled = s.Enabled;
            foreach (var (k, a) in s.Attempts.Where(a => DateTime.UtcNow - a.Value.At < TimeSpan.FromDays(14))) _attempts[k] = a;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    /// <summary>What went wrong last, in words for the person.</summary>
    public string? Problem { get; private set; }

    public bool Enabled
    {
        get => _enabled;
        set { lock (_lock) { _enabled = value; Problem = null; Save(); } }
    }

    public string Describe(LimitStop s)
    {
        lock (_lock)
        {
            if (_attempts.TryGetValue(s.Key, out var a)) return a.Ok ? "Continued" : "Couldn't resume";
            if (!_enabled || !CanStill(s, DateTime.UtcNow)) return "Limit reached";
            var at = s.ResetsAt + Grace;
            return at <= DateTime.UtcNow ? "Resuming soon" : "Resumes " + at.ToLocalTime().ToString(at - DateTime.UtcNow < TimeSpan.FromHours(20) ? "t" : "ddd h tt");
        }
    }

    private bool CanStill(LimitStop s, DateTime now) =>
        now - s.ResetsAt < TooLate
        && _attempts.Values.Count(a => a.SessionId == s.SessionId && now - a.At < TimeSpan.FromDays(1)) < MaxPerDay;

    /// <summary>The next chat that is ready to continue, or null.</summary>
    public LimitStop? Due(IReadOnlyList<LimitStop> stops, DateTime now)
    {
        lock (_lock)
            return !_enabled ? null : stops.Where(s => now >= s.ResetsAt + Grace && !_attempts.ContainsKey(s.Key) && CanStill(s, now)).MinBy(s => s.At);
    }

    /// <summary>True once a fresh reading shows room under every limit.</summary>
    public static bool HasRoom(LimitsView limits, LimitStop s) =>
        limits.State == LimitState.Ok && limits.AsOf > s.ResetsAt && limits.Windows.All(w => w.Percent < 98);

    public async Task Resume(LimitStop s, CancellationToken stop)
    {
        // Written down before starting, so a crash can never lead to the same work being started twice.
        lock (_lock) { _attempts[s.Key] = new(s.SessionId, DateTime.UtcNow, true); if (!Save()) { Problem = "Couldn't save, so nothing was resumed."; _attempts[s.Key] = _attempts[s.Key] with { Ok = false }; return; } }
        var error = await _resume(s, stop);
        if (error is null) return;
        lock (_lock) { _attempts[s.Key] = _attempts[s.Key] with { Ok = false }; Problem = $"Couldn't resume \"{s.Title}\": {error}"; Save(); }
    }

    private bool Save()
    {
        try { File.WriteAllText(_file, JsonSerializer.Serialize(new Saved(_enabled, _attempts))); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<string?> Launch(LimitStop s, CancellationToken stop)
    {
        if (ClaudeCli.Find() is not { } exe) return "Claude Code wasn't found.";
        if (!Directory.Exists(s.Cwd)) return "its folder is gone.";
        var args = new List<string> { "--bg", "--resume", s.SessionId, "--permission-mode", s.Mode };
        if (s.Model != null) args.AddRange(["--model", s.Model]);
        args.Add(Message);
        try
        {
            var (code, output) = await ClaudeCli.Run(exe, s.Cwd, stop, [.. args]);
            if (code == 0) return null;
            return output.Contains("not trusted", StringComparison.OrdinalIgnoreCase)
                ? $"run claude once in {s.Cwd} and accept the trust prompt." : output.Trim().Split('\n')[0].Trim();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        { return e.Message; }
    }
}
