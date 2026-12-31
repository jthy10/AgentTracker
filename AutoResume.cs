using System.Text.Json;

namespace AgentTracker;

/// <summary>A chat that was cut off by a usage limit and has not moved since.</summary>
public sealed record LimitStop(string SessionId, string Title, string Cwd, string? Model, string Mode, DateTime At, DateTime ResetsAt)
{
    // A resumed copy of a chat repeats the original's records, so the moment of the stop identifies it, not the chat.
    public string Key => At.ToString("O");
}

/// <summary>How an attempt to continue a chat went.</summary>
/// <param name="Error">What went wrong, or null.</param>
/// <param name="Unsure">It may have started all the same.</param>
public readonly record struct Outcome(string? Error, bool Unsure = false);

/// <summary>
/// Continues chats after a usage limit resets, through the official "claude --bg --resume".
/// Each stop is resumed at most once, and only if nothing else has continued the chat first.
/// A start that surely failed is tried again; one that may have worked never is.
/// </summary>
public sealed class AutoResume
{
    // Claude Code can continue an open chat by itself; it gets this long to do so before this app steps in.
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);
    // Work that reset long ago (the PC was off) is left for the person to restart.
    private static readonly TimeSpan TooLate = TimeSpan.FromHours(6);
    private const int MaxPerDay = 3, MaxTries = 3, Full = 98;
    private const string Message = "The usage limit has reset. Check where things stand, then continue the task you were working on.";

    private readonly string _file;
    private readonly Func<LimitStop, CancellationToken, Task<Outcome>> _resume;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Attempt> _attempts = [];
    // When a chat's own limit has reset but another one is still full, it waits for that one.
    private readonly Dictionary<string, DateTime> _waits = [];
    // Chats still waiting, so they are found again after a restart however long ago they stopped.
    private readonly HashSet<string> _pending = [];
    private string? _starting;
    private bool _enabled;

    /// <param name="resume">Continues one chat; returns how that went.</param>
    public AutoResume(string file, Func<LimitStop, CancellationToken, Task<Outcome>>? resume = null)
    {
        _file = file;
        _resume = resume ?? Launch;
        try
        {
            if (JsonSerializer.Deserialize(File.ReadAllText(file), Json.Default.ResumeSaved) is not { } s) return;
            _enabled = s.Enabled;
            foreach (var (k, a) in s.Attempts.Where(a => DateTime.UtcNow - a.Value.At < TimeSpan.FromDays(14))) _attempts[k] = a;
            foreach (var (k, at) in (s.Waits ?? []).Where(w => DateTime.UtcNow - w.Value < TimeSpan.FromDays(14))) _waits[k] = at;
            _pending.UnionWith(s.Pending ?? []);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    /// <summary>What went wrong last, in words for the person.</summary>
    public string? Problem { get; private set; }

    public bool Enabled
    {
        get => _enabled;
        set { lock (_lock) { _enabled = value; Problem = null; if (!Save()) Problem = "Couldn't save this setting."; } }
    }

    public string Describe(LimitStop s)
    {
        lock (_lock)
        {
            if (_starting == s.Key) return "Resuming…";
            if (_attempts.TryGetValue(s.Key, out var a))
                return a.Ok ? "Continued" : a.Unsure ? "May have resumed" : _enabled && MoreTries(a) && CanStill(s, DateTime.UtcNow) ? "Trying again soon" : "Couldn't resume";
            if (!_enabled || !CanStill(s, DateTime.UtcNow)) return "Limit reached";
            var at = ResetsAt(s) + Grace;
            return at <= DateTime.UtcNow ? "Resuming soon" : "Resumes " + at.ToLocalTime().ToString(at - DateTime.UtcNow < TimeSpan.FromHours(20) ? "t" : "ddd h tt");
        }
    }

    /// <summary>When the last limit that holds this chat up resets, as far as is known.</summary>
    public DateTime ResetsAt(LimitStop s) { lock (_lock) return _waits.TryGetValue(s.Key, out var at) && at > s.ResetsAt ? at : s.ResetsAt; }

    // Attempts from before 1.8 have no number of tries, and nothing tells whether those started.
    private static bool MoreTries(Attempt a) => a is { Ok: false, Unsure: false, Tries: > 0 and < MaxTries };
    private static TimeSpan Pause(Attempt a) => TimeSpan.FromMinutes(a.Tries == 1 ? 2 : 10);

    private bool CanStill(LimitStop s, DateTime now) =>
        now - ResetsAt(s) < TooLate
        && _attempts.Values.Count(a => (a.Ok || a.Unsure) && a.SessionId == s.SessionId && now - a.At < TimeSpan.FromDays(1)) < MaxPerDay;

    /// <summary>The next chat that is ready to continue, or null.</summary>
    public LimitStop? Due(IReadOnlyList<LimitStop> stops, DateTime now)
    {
        lock (_lock)
            return !_enabled ? null : stops.Where(s => now >= ResetsAt(s) + Grace && CanStill(s, now)
                && (!_attempts.TryGetValue(s.Key, out var a) || MoreTries(a) && now >= a.At + Pause(a))).MinBy(s => s.At);
    }

    /// <summary>True once a fresh reading shows room under every limit this chat counts toward. Otherwise it waits for the full one to reset.</summary>
    public bool Ready(LimitsView limits, LimitStop s, DateTime now)
    {
        lock (_lock)
        {
            if (limits.State != LimitState.Ok || !(limits.AsOf > ResetsAt(s))) return false;
            var full = limits.Windows.Where(w => w.Percent >= Full && w.AppliesTo(s.Model)).ToList();
            if (full.Count == 0) return true;
            _waits[s.Key] = full.Max(w => w.ResetsAt ?? now.AddMinutes(30));
            Save();
            return false;
        }
    }

    /// <summary>Whether this chat was still waiting for a limit when that was last written down.</summary>
    public bool IsPending(string sessionId) { lock (_lock) return _pending.Contains(sessionId); }

    /// <summary>Writes down which chats are waiting.</summary>
    /// <param name="unread">Chats that couldn't be read yet; what was known about them stays.</param>
    public void Remember(IReadOnlyList<LimitStop> stops, IEnumerable<string> unread, DateTime now)
    {
        lock (_lock)
        {
            var waiting = stops.Where(s => CanStill(s, now) && (!_attempts.TryGetValue(s.Key, out var a) || MoreTries(a))).Select(s => s.SessionId)
                .Concat(unread.Where(_pending.Contains)).ToHashSet();
            if (waiting.SetEquals(_pending)) return;
            _pending.Clear();
            _pending.UnionWith(waiting);
            Save();
        }
    }

    public async Task Resume(LimitStop s, CancellationToken stop)
    {
        // Written down before starting, so a crash can never lead to the same work being started twice.
        lock (_lock)
        {
            var tries = _attempts.TryGetValue(s.Key, out var before) ? before.Tries + 1 : 1;
            _attempts[s.Key] = new(s.SessionId, DateTime.UtcNow, false, tries, true);
            if (!Save()) { Problem = "Couldn't save, so nothing was resumed."; _attempts[s.Key] = _attempts[s.Key] with { Unsure = false }; return; }
            _starting = s.Key;
        }
        Outcome end = new("it was interrupted.", true);
        try { end = await _resume(s, stop); }
        finally
        {
            lock (_lock)
            {
                _starting = null;
                _attempts[s.Key] = _attempts[s.Key] with { Ok = end.Error is null, Unsure = end.Error != null && end.Unsure };
                Problem = end.Error is null ? null
                    : end.Unsure ? $"\"{s.Title}\" may not have resumed: {end.Error} Look in \"claude agents\" before you continue it."
                    : $"Couldn't resume \"{s.Title}\": {end.Error}";
                Save();
            }
        }
    }

    private bool Save()
    {
        try { Files.Save(_file, JsonSerializer.Serialize(new(_enabled, _attempts, _waits, [.. _pending]), Json.Default.ResumeSaved)); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<Outcome> Launch(LimitStop s, CancellationToken stop)
    {
        if (ClaudeCli.Find() is not { } exe) return new("Claude Code wasn't found.");
        if (!Directory.Exists(s.Cwd)) return new("its folder is gone.");
        if (ClaudeCli.BilledBy() is { } key) return new($"{key} is set, so the work would be billed to an API account.");
        var args = new List<string> { "--bg", "--resume", s.SessionId, "--permission-mode", s.Mode };
        if (s.Model != null) args.AddRange(["--model", s.Model]);
        args.Add(Message);
        try
        {
            var (code, output) = await ClaudeCli.Run(exe, s.Cwd, stop, [.. args]);
            if (code == 0) return default;
            return new(output.Contains("not trusted", StringComparison.OrdinalIgnoreCase)
                ? $"run claude once in {s.Cwd} and accept the trust prompt." : output.Trim().Split('\n')[0].Trim());
        }
        catch (System.ComponentModel.Win32Exception e) { return new(e.Message); }   // the program didn't start at all
        catch (OperationCanceledException) { return new("Claude Code took too long to answer.", true); }
        catch (Exception e) when (e is IOException or InvalidOperationException) { return new(e.Message, true); }
    }
}
