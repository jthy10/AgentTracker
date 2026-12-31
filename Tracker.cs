using System.Text.Json;

namespace AgentTracker;

public enum RunState { Working, NeedsYou, Limited, Stopped, Done }

public sealed record StepView(string Text, StepStatus Status, TimeSpan? Worked, Tokens Used, double Fill);
public sealed record PromptView(string Id, string Text, RunState State, double? Percent, TimeSpan? Eta,
    TimeSpan Worked, Tokens Used, DateTime Start, string? Activity, IReadOnlyList<StepView> Steps, string? Status = null);
public sealed record ChatView(string Id, string Title, string Project, string? Model, long Context, RunState State,
    DateTime LastActivity, IReadOnlyList<PromptView> Prompts, Provider Provider = Provider.Claude);
public sealed record Snapshot(IReadOnlyList<ChatView> Chats, IReadOnlyList<LimitStop> Stops, LimitsView? CodexLimits = null);

/// <summary>Finds recent Claude Code and Codex chats on this computer and works out how far along each one is.</summary>
public sealed class Tracker(AutoResume? resume = null)
{
    private const int MaxChats = 20, MaxPrompts = 12;
    // Files are always looked at this far back, even when fewer are listed. Chats that wait longer for a limit are remembered by name.
    private const int LeastDays = 2;

    /// <summary>How many days of finished chats to list.</summary>
    public int Days { get; set; } = LeastDays;

    private static readonly string Root = Calls.ClaudeRoot;

    private readonly Dictionary<string, Transcript> _open = [];
    private DateTime _nextScan, _nextCodexScan;
    private readonly CodexFinder _codex = new();

    private sealed record Live(string? Name, string? Status);

    public IEnumerable<Transcript> Transcripts => _open.Values;
    /// <summary>Chats whose files couldn't be read so far.</summary>
    public IEnumerable<string> Unread => _open.Values.Where(t => t.LastActivity == default).Select(t => t.SessionId);

    // The last answer, handed out again for as long as nothing has changed.
    private Snapshot? _last;
    private int _stamp;
    private DateTime _nextFull;
    private TimeSpan _typical;
    private readonly Dictionary<string, (int Version, Live? Live, TimeSpan Typical, ChatView View)> _views = [];

    /// <summary>Whether any chat is in the middle of a turn.</summary>
    public bool Busy { get; private set; }

    /// <summary>Makes the next <see cref="Poll"/> look for chats and work everything out again right away.</summary>
    public void LookAgain()
    {
        _nextScan = _nextCodexScan = _nextFull = default;
        _views.Clear();   // a chat that was only renamed counts as unchanged
    }

    /// <summary>What every chat is doing. Returns the very same object when nothing has changed since the last call.</summary>
    public Snapshot Poll()
    {
        var now = DateTime.UtcNow;
        var live = ReadLive();
        if (now >= _nextScan) { Discover(live); _nextScan = now.AddSeconds(3); }
        if (now >= _nextCodexScan) { _codex.Discover(_open, now.AddDays(-Math.Max(Days, LeastDays))); _nextCodexScan = now.AddSeconds(5); }

        Busy = false;
        bool limited = false;
        var stamp = new HashCode();
        stamp.Add(Days);
        foreach (var t in _open.Values)
        {
            try { t.Poll(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            var status = t.Provider == Provider.Codex ? null : live.GetValueOrDefault(t.SessionId);
            if (t.TurnOpen && (t.Provider == Provider.Codex ? !_codex.StillRunning(t.LastActivity)
                // The status file and the transcript are written separately, so give them a moment to agree.
                : status?.Status is null or "idle" && DateTime.UtcNow - t.LastActivity > TimeSpan.FromSeconds(5)))
                t.CloseStale();
            if (t.TurnOpen && t.Provider == Provider.Claude) t.Approval(status?.Status is not (null or "busy" or "idle"), now);
            Busy |= t.TurnOpen;
            limited |= t.Limit != null;
            stamp.Add(t.Path); stamp.Add(t.Version); stamp.Add(status);
        }
        stamp.Add(_codex.Names);
        // Times only run on in chats that work or wait for a limit.
        var changed = stamp.ToHashCode() is var s && s != _stamp;
        if (!changed && !Busy && !limited && now < _nextFull && _last != null) return _last;
        _nextFull = now.AddMinutes(1);

        var codex = _open.Values.OfType<CodexTranscript>().ToList();
        if (changed) { _stamp = s; _codex.Join(codex); _typical = TypicalStep(_open.Values); }
        foreach (var gone in _views.Keys.Where(p => !_open.ContainsKey(p)).ToList()) _views.Remove(gone);

        List<ChatView> chats = [.. _open.Values.Where(t => t.Prompts.Count > 0 && t is not CodexTranscript { Parent: not null })
            .Select(t => Known(t, live.GetValueOrDefault(t.SessionId)))
            .Where(c => c.State is not (RunState.Done or RunState.Stopped) || c.LastActivity.ToUniversalTime() > DateTime.UtcNow.AddDays(-Days))
            .OrderBy(c => Rank(c.State)).ThenByDescending(Latest)
            .GroupBy(c => c.Provider).SelectMany(g => g.Take(MaxChats))
            .OrderBy(c => Rank(c.State)).ThenByDescending(Latest)];

        // Only Claude Code can continue a chat by itself.
        var stops = _open.Values.Where(t => t.Provider == Provider.Claude && t.Prompts.Count > 0).Select(t => Stop(t, live.GetValueOrDefault(t.SessionId))).OfType<LimitStop>().ToList();
        return _last = new(chats, stops, codex.Select(t => t.Limits).OfType<LimitsView>().MaxBy(l => l.AsOf));

        static DateTime Latest(ChatView c) => c.Prompts[0].State == RunState.Working ? c.Prompts[0].Start : c.LastActivity;
    }

    /// <summary>The order chats are listed in: first those that can't go on without the person.</summary>
    internal static int Rank(RunState s) => s switch { RunState.NeedsYou => 0, RunState.Working => 1, RunState.Limited => 2, _ => 3 };

    /// <summary>The view of a chat, worked out again only if the chat has changed or its clock is running.</summary>
    private ChatView Known(Transcript t, Live? live)
    {
        if (!t.TurnOpen && t.Limit is null && _views.TryGetValue(t.Path, out var v) && v.Version == t.Version && v.Live == live && v.Typical == _typical) return v.View;
        var view = View(t, live, _typical);
        _views[t.Path] = (t.Version, live, _typical, view);
        return view;
    }

    /// <summary>Gives back the room the tables grew beyond what they hold.</summary>
    public void Trim() { foreach (var t in _open.Values) t.Trim(); }

    private void Discover(Dictionary<string, Live> live)
    {
        var projects = Path.Combine(Root, "projects");
        if (!Directory.Exists(projects)) return;
        var cutoff = DateTime.UtcNow.AddDays(-Math.Max(Days, LeastDays));
        foreach (var dir in Directory.EnumerateDirectories(projects))
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*.jsonl"))
            {
                var id = Path.GetFileNameWithoutExtension(f.Name);
                if (f.LastWriteTimeUtc > cutoff || live.GetValueOrDefault(id)?.Status == "busy" || resume?.IsPending(id) == true)
                    _open.TryAdd(f.FullName, new Transcript(f.FullName));
                else if (_open.GetValueOrDefault(f.FullName)?.Limit is null) _open.Remove(f.FullName);
            }
        foreach (var gone in _open.Keys.Where(p => !File.Exists(p)).ToList()) _open.Remove(gone);
    }

    private sealed record Status(DateTime Written, long Length, int Pid, long? Started, string Session, Live Live);
    private readonly Dictionary<string, Status> _status = [];

    /// <summary>Claude Code keeps one small status file per running process.</summary>
    private Dictionary<string, Live> ReadLive()
    {
        var found = new Dictionary<string, Live>();
        var dir = new DirectoryInfo(Path.Combine(Root, "sessions"));
        if (!dir.Exists) return found;
        var here = new HashSet<string>();
        foreach (var f in dir.EnumerateFiles("*.json"))
            try
            {
                here.Add(f.Name);
                if (!_status.TryGetValue(f.Name, out var s) || s.Written != f.LastWriteTimeUtc || s.Length != f.Length)
                {
                    using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var doc = JsonDocument.Parse(fs);
                    var o = doc.RootElement;
                    _status[f.Name] = s = new(f.LastWriteTimeUtc, f.Length, o.GetProperty("pid").GetInt32(), long.TryParse(Get(o, "procStart"), out var at) ? at : null,
                        Get(o, "sessionId") ?? "", new(Get(o, "name"), Get(o, "status")));
                }
                if (IsRunning(s.Pid, s.Started)) found[s.Session] = s.Live;
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException
                or UnauthorizedAccessException or InvalidOperationException or FormatException) { }
        foreach (var gone in _status.Keys.Where(k => !here.Contains(k)).ToList()) _status.Remove(gone);
        return found;

        static string? Get(JsonElement o, string k) =>
            o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private static bool IsRunning(int pid, long? started)
    {
        const int noSuchProcess = 87;
        var p = Native.OpenProcess(Native.QueryLimited, false, pid);
        if (p == 0) return System.Runtime.InteropServices.Marshal.GetLastPInvokeError() != noSuchProcess;   // running, but not ours to ask
        try
        {
            if (!Native.GetProcessTimes(p, out var at, out var ended, out _, out _)) return true;
            // Windows reuses process ids, so the start time has to match as well.
            return ended == 0 && (started is not { } t || Math.Abs(at - t) < TimeSpan.TicksPerSecond * 2);
        }
        finally { Native.CloseHandle(p); }
    }

    private static LimitStop? Stop(Transcript t, Live? live) => t.Limit is not { } l || (t.Home ?? t.Cwd) is not { } cwd ? null
        : new(t.SessionId, live?.Name ?? t.Title ?? t.Prompts[^1].Text, cwd, t.Model,
            // Unattended work never gets more freedom than "auto", even if the chat had it.
            t.Mode switch { "acceptEdits" or "auto" or "plan" or "dontAsk" => t.Mode, "bypassPermissions" => "auto", _ => "manual" },
            l.At, l.ResetsAt);

    private ChatView View(Transcript t, Live? live, TimeSpan typical)
    {
        var now = DateTime.UtcNow;
        var views = new List<PromptView>();
        for (int i = t.Prompts.Count - 1; i >= 0 && views.Count < MaxPrompts; i--)
        {
            var p = t.Prompts[i];
            bool latest = i == t.Prompts.Count - 1;
            var end = latest ? now : t.Prompts[i + 1].Start;
            bool unfinished = p.Steps.Any(s => s.Status != StepStatus.Done);

            var state =
                latest && t.TurnOpen ? (t.AskingUser || live?.Status is not (null or "busy" or "idle") ? RunState.NeedsYou : RunState.Working)
                : latest && t.Limit != null ? RunState.Limited
                : latest && p.Blocked ? RunState.NeedsYou
                : p.Interrupted || unfinished ? RunState.Stopped
                : RunState.Done;

            var est = Estimator.For(p, s => t.Worked(s.Start!.Value, s.End ?? end), t.Worked(p.Start, end), typical);
            var steps = p.Steps.Select(s => new StepView(s.Text, s.Status,
                s.Start is null ? null : t.Worked(s.Start.Value, s.End ?? end),
                s.Start is null ? default : t.Used(s.Start.Value, s.End ?? end),
                s.Status switch { StepStatus.Done => 1, StepStatus.Active => est.ActiveFill, _ => 0 })).ToList();

            views.Add(new PromptView(p.Id, p.Text, state,
                p.Steps.Count > 0 ? est.Percent : state == RunState.Done ? 100 : null,
                state == RunState.Working && p.Steps.Count > 0 ? est.Remaining : null,
                t.Worked(p.Start, end), t.Used(p.Start, end), p.Start.ToLocalTime(),
                state is RunState.Working or RunState.NeedsYou && latest ? t.Activity : null, steps,
                state != RunState.Limited ? null
                    : t.Provider == Provider.Codex ? $"Resets {t.Limit!.Value.ResetsAt.ToLocalTime():ddd h:mm tt}"
                    : Stop(t, live) is { } stop ? resume?.Describe(stop) ?? "Limit reached" : null));
        }
        var project = Path.GetFileName((t.Cwd ?? "").TrimEnd('\\', '/'));
        if (project.StartsWith("scratch-")) project = "No project";
        return new ChatView(t.SessionId, live?.Name ?? t.Title ?? (t.Provider == Provider.Codex ? t.Prompts[0].Text : project), project, t.Model, t.Context, views[0].State,
            t.LastActivity.ToLocalTime(), views, t.Provider);
    }

    /// <summary>How long a step usually takes, from every finished step in the recent chats.</summary>
    public static TimeSpan TypicalStep(IEnumerable<Transcript> all)
    {
        var d = all.SelectMany(t => t.Prompts.SelectMany(p => p.Steps)
            .Where(s => s is { Status: StepStatus.Done, Start: not null, End: not null })
            .Select(s => t.Worked(s.Start!.Value, s.End!.Value).TotalSeconds)).Where(x => x > 1).Order().ToList();
        return TimeSpan.FromSeconds(d.Count < 5 ? 90 : d[d.Count / 2]);
    }
}

public readonly record struct Estimate(double Percent, TimeSpan Remaining, double ActiveFill);

/// <summary>
/// Steps are the only progress an agent reports, so the time left is a guess from pace:
/// the time worked on this prompt per finished step, steadied by how long steps usually take.
/// </summary>
public static class Estimator
{
    public static Estimate For(Prompt p, Func<Step, TimeSpan> worked, TimeSpan total, TimeSpan typical)
    {
        if (p.Steps.Count == 0) return default;
        double active = 0; int finished = 0, done = 0, pending = 0; bool running = false;
        foreach (var s in p.Steps)
            switch (s.Status)
            {
                case StepStatus.Done:
                    done++;
                    if (s.End > p.Start) finished++;   // steps carried over from an earlier prompt don't count
                    break;
                case StepStatus.Active: running = true; active += worked(s).TotalSeconds; break;
                default: pending++; break;
            }
        // Total time per finished step, counting the step in hand. Using all the time worked (not just the
        // time of tracked steps) keeps the pace honest when the agent rewrites its plan halfway through.
        double pace = (total + typical).TotalSeconds / (finished + 1 + (running ? 1 : 0));
        // A step that has overrun its expected length tends to keep going in proportion.
        double left = running ? Math.Max(pace - active, active * 0.35) : 0;
        double fill = running ? active / Math.Max(active + left, 1) : 0;
        double pct = 100 * (done + fill) / p.Steps.Count;
        return new Estimate(done == p.Steps.Count ? 100 : Math.Min(pct, 99),
            TimeSpan.FromSeconds(left + pending * pace), fill);
    }
}
