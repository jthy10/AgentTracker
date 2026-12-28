using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentTracker;

public enum StepStatus { Pending, Active, Done }

public sealed class Step
{
    public required string Text;
    public StepStatus Status;
    public DateTime? Start, End;
}

public sealed class Prompt
{
    public required string Id;
    public required string Text;
    public DateTime Start;
    public List<Step> Steps = [];
    public bool Wrapped;      // the agent reported the work finished
    public bool Blocked;      // the agent stopped to wait for an answer
    public bool Interrupted;
    public DateTime? WrappedAt;
    public List<(DateTime At, List<Step> Steps)> History = [];   // the plan as it stood after each update
}

/// <summary>Tokens as billed: new input, output, and input re-read from cache (far cheaper, usually far larger).</summary>
public readonly record struct Tokens(long Input, long Output, long Cached)
{
    public long Fresh => Input + Output;
    public static Tokens operator +(Tokens a, Tokens b) => new(a.Input + b.Input, a.Output + b.Output, a.Cached + b.Cached);
}

/// <summary>What one Claude Code chat has done so far, worked out from its transcript.</summary>
public sealed class Transcript(string path)
{
    public string Path { get; } = path;
    public string SessionId { get; } = System.IO.Path.GetFileNameWithoutExtension(path);
    public string? Title { get; private set; }
    public string? Cwd { get; private set; }
    public string? Activity { get; private set; }
    public string? Model { get; private set; }
    /// <summary>Tokens the model had in view on its latest reply.</summary>
    public long Context { get; private set; }
    public bool AskingUser { get; private set; }
    public DateTime LastActivity { get; private set; }
    public List<Prompt> Prompts { get; } = [];

    // Stretches of time in which the agent was working. A null end is a turn still in flight.
    private readonly List<(DateTime Start, DateTime? End)> _turns = [];
    private List<Step> _carried = [];   // the plan from the previous prompt, in case the next one keeps using it
    /// <summary>When a usage limit cut the chat off, and when it said the limit resets. Null once the chat moves on.</summary>
    public (DateTime At, DateTime ResetsAt)? Limit { get; private set; }
    /// <summary>The permission mode the person last used here.</summary>
    public string? Mode { get; private set; }
    /// <summary>The folder Claude Code filed this chat under, which is where it can be resumed from.</summary>
    public string? Home { get; private set; }

    private readonly JsonlTail _tail = new(path);
    private readonly Dictionary<string, JsonlTail> _subagents = [];
    private readonly Dictionary<string, (DateTime At, Tokens Used)> _calls = [];
    private DateTime _nextSubagentScan;

    public bool TurnOpen => _turns.Count > 0 && _turns[^1].End is null;

    public void Poll()
    {
        _tail.Poll(Wanted, Row, Reset);

        // Subagents write transcripts of their own; only their token use matters here.
        if (DateTime.UtcNow >= _nextSubagentScan)
        {
            _nextSubagentScan = DateTime.UtcNow.AddSeconds(5);
            var dir = System.IO.Path.Combine(System.IO.Path.ChangeExtension(Path, null), "subagents");
            if (Directory.Exists(dir))
                foreach (var f in Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.AllDirectories))
                    if (!_subagents.ContainsKey(f)) _subagents[f] = new JsonlTail(f);
        }
        foreach (var s in _subagents.Values) s.Poll(l => l.IndexOf("\"type\":\"assistant\""u8) >= 0, CountTokens);
    }

    private static bool Wanted(ReadOnlySpan<byte> line) =>
        line[..Math.Min(40, line.Length)].IndexOf("-title\""u8) >= 0
        || line.IndexOf("\"type\":\"user\""u8) >= 0
        || line.IndexOf("\"type\":\"assistant\""u8) >= 0
        || line.IndexOf("\"type\":\"system\""u8) >= 0;

    private void Reset()
    {
        Prompts.Clear(); _turns.Clear(); _calls.Clear(); _subagents.Clear(); _carried = [];
        _nextSubagentScan = default;
        Title = Activity = Model = Cwd = Mode = Home = null; Limit = null; Context = 0; AskingUser = false; LastActivity = default;
    }

    private void CountTokens(JsonElement o)
    {
        if (!o.TryGetProperty("message", out var m) || Str(m, "id") is not { } id
            || !m.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object
            || !DateTime.TryParse(Str(o, "timestamp"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)) return;
        var model = Str(m, "model") ?? "";
        if (model.StartsWith('<')) return;   // a message the program made up itself, not a model reply
        long N(string k) => u.TryGetProperty(k, out var v) && v.TryGetInt64(out var n) ? n : 0;
        var used = new Tokens(N("input_tokens") + N("cache_creation_input_tokens"), N("output_tokens"), N("cache_read_input_tokens"));
        // One reply spans several rows that all repeat its usage, so it is counted once, by id.
        _calls[id] = (at, used);
        if (Flag(o, "isSidechain")) return;
        Model = model;
        Context = used.Input + used.Cached;
    }

    /// <summary>Tokens used between two moments, subagents included.</summary>
    public Tokens Used(DateTime from, DateTime to)
    {
        var sum = default(Tokens);
        foreach (var (at, t) in _calls.Values) if (at > from && at <= to) sum += t;
        return sum;
    }

    public IEnumerable<(string Id, DateTime At, Tokens Used)> Calls => _calls.Select(c => (c.Key, c.Value.At, c.Value.Used));

    private void Row(JsonElement o)
    {
        var type = Str(o, "type");
        if (type == "custom-title") { Title = Str(o, "customTitle") ?? Title; return; }
        if (type == "ai-title") { Title ??= Str(o, "aiTitle"); return; }
        if (type is not ("user" or "assistant" or "system") || Flag(o, "isSidechain")) return;
        if (!DateTime.TryParse(Str(o, "timestamp"), null,
                System.Globalization.DateTimeStyles.RoundtripKind, out var ts)) return;

        // Compaction can write rows slightly out of order; time never runs backwards here.
        if (type == "assistant") CountTokens(o);
        if (ts < LastActivity) ts = LastActivity;
        LastActivity = ts;
        Cwd ??= Str(o, "cwd");   // where the chat started; the agent may move around later

        if (Home is null && Str(o, "cwd") is { } dir
            && Regex.Replace(dir, "[^A-Za-z0-9]", "-").Equals(new FileInfo(Path).Directory!.Name, StringComparison.OrdinalIgnoreCase)) Home = dir;
        if (Str(o, "permissionMode") is { } mode) Mode = mode;

        if (type == "assistant" && Flag(o, "isApiErrorMessage")) { ApiError(o, ts); return; }
        if (type == "system") { if (Str(o, "subtype") == "stop_hook_summary") EndTurn(ts); }
        else if (o.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c))
        {
            if (type == "user") UserRow(o, c, ts);
            else AssistantRow(m, c, ts);
        }
    }

    private void ApiError(JsonElement o, DateTime ts)
    {
        EndTurn(ts);
        var text = o.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array
            ? string.Concat(c.EnumerateArray().Select(b => Str(b, "text"))) : "";
        // Only limits that come back by themselves; spending caps and credits need the person.
        if (Str(o, "error") != "rate_limit" || !Regex.IsMatch(text, @"hit your (5-hour|session|weekly|usage|[A-Za-z]+ weekly)? ?limit", RegexOptions.IgnoreCase)) return;
        var r = Regex.Match(text, @"resets (?:at )?(?<r>[^(\n]+?)\s*\((?<z>[^)\n]+)\)");
        // With no time given, five hours is the longest a session limit can last.
        Limit = (ts, (r.Success ? Limits.ResetTime(r.Groups["r"].Value, r.Groups["z"].Value, ts) : null) ?? ts.AddHours(5));
    }

    private void UserRow(JsonElement o, JsonElement content, DateTime ts)
    {
        string text = "";
        bool toolResult = false;
        if (content.ValueKind == JsonValueKind.String) text = content.GetString()!;
        else if (content.ValueKind == JsonValueKind.Array)
            foreach (var b in content.EnumerateArray())
            {
                if (Str(b, "type") == "tool_result") toolResult = true;
                else if (Str(b, "type") == "text") text += Str(b, "text") + "\n";
                else if (Str(b, "type") == "image") text += "[image] ";
            }

        if (toolResult) { AskingUser = false; return; }
        if (text.StartsWith("[Request interrupted"))
        {
            EndTurn(ts);
            if (Prompts.Count > 0) Prompts[^1].Interrupted = true;
            return;
        }
        if (Flag(o, "isCompactSummary")) return;

        // Older records carry no origin; there, a plain message that is not markup is the person's.
        var kind = o.TryGetProperty("origin", out var org) && org.ValueKind == JsonValueKind.Object
            ? Str(org, "kind") : null;
        bool human = kind == "human" || (kind is null && !Flag(o, "isMeta") && !text.TrimStart().StartsWith('<'));

        if (human)
        {
            text = Clean(text);
            if (Prompts.Count > 0 && Prompts[^1].Steps.Count > 0) _carried = Prompts[^1].Steps;
            Prompts.Add(new Prompt { Id = Str(o, "uuid") ?? ts.Ticks.ToString(), Text = text, Start = ts });
            AskingUser = false;
        }
        else if (kind is null) return;   // injected context, not the start of a turn

        // Anything else that wakes the agent (a finished background task, another session)
        // is more work on the prompt already in hand.
        if (!TurnOpen) _turns.Add((ts, null));
        Limit = null;
        Activity = null;
    }

    private void AssistantRow(JsonElement m, JsonElement content, DateTime ts)
    {
        Limit = null;
        if (!TurnOpen)
        {
            // One reply is written as several rows, so a turn may go on right after its "end".
            if (_turns.Count > 0 && ts - _turns[^1].End < TimeSpan.FromMinutes(2)) _turns[^1] = (_turns[^1].Start, null);
            else _turns.Add((ts, null));
        }
        if (content.ValueKind == JsonValueKind.Array)
            foreach (var b in content.EnumerateArray())
                if (Str(b, "type") == "tool_use" && b.TryGetProperty("input", out var input))
                    ToolUse(Str(b, "name") ?? "", input, ts);
        if (Str(m, "stop_reason") == "end_turn") EndTurn(ts);
    }

    private void ToolUse(string name, JsonElement input, DateTime ts)
    {
        if (input.ValueKind != JsonValueKind.Object) return;
        var p = Prompts.Count > 0 ? Prompts[^1] : null;
        if (name.EndsWith("__update_plan"))
        {
            if (p is null) return;
            Plan(p, input, ts);
            p.History.Add((ts, [.. p.Steps.Select(s => new Step { Text = s.Text, Status = s.Status, Start = s.Start, End = s.End })]));
            return;
        }
        if (name.EndsWith("__wrap_up"))
        {
            if (p is null) return;
            if (Flag(input, "blocked")) { p.Blocked = true; return; }
            foreach (var s in p.Steps) Finish(s, ts);
            p.Wrapped = true; p.WrappedAt = ts;
            return;
        }
        AskingUser = name == "AskUserQuestion";
        Activity = Describe(name, input);
    }

    private void Plan(Prompt p, JsonElement input, DateTime ts)
    {
        p.Wrapped = p.Blocked = p.Interrupted = false;

        if (input.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            var old = p.Steps;
            p.Steps = [];
            foreach (var it in items.EnumerateArray())
            {
                if (Str(it, "content") is not { } text) continue;
                var s = old.Find(x => x.Text == text) ?? new Step { Text = text };
                p.Steps.Add(s);
                switch (Str(it, "status"))
                {
                    case "completed": Finish(s, ts); break;
                    case "in_progress": Begin(s, ts); break;
                    default: s.Status = StepStatus.Pending; s.Start = s.End = null; break;
                }
            }
            return;
        }

        if (p.Steps.Count == 0)
            p.Steps = [.. _carried.Select(s => new Step { Text = s.Text, Status = s.Status,
                Start = s.Status == StepStatus.Active ? p.Start : null })];

        if (input.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.Array)
            foreach (var d in done.EnumerateArray())
                if (At(d) is { } s) Finish(s, ts);
        if (input.TryGetProperty("start", out var start) && At(start) is { } st) Begin(st, ts);
        if (Flag(input, "advance"))
        {
            foreach (var s in p.Steps.Where(s => s.Status == StepStatus.Active)) Finish(s, ts);
            if (p.Steps.Find(s => s.Status == StepStatus.Pending) is { } next) Begin(next, ts);
        }

        Step? At(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var i)
            && i >= 1 && i <= p.Steps.Count ? p.Steps[i - 1] : null;
    }

    private static void Begin(Step s, DateTime ts)
    {
        if (s.Status == StepStatus.Active) return;
        s.Status = StepStatus.Active; s.Start = ts; s.End = null;
    }

    private static void Finish(Step s, DateTime ts)
    {
        if (s.Status == StepStatus.Done) return;
        s.Status = StepStatus.Done;
        if (s.Start != null) s.End = ts;   // a step never seen running has no known duration
    }

    private void EndTurn(DateTime ts)
    {
        if (TurnOpen) _turns[^1] = (_turns[^1].Start, ts);
        Activity = null;
    }

    /// <summary>The process is gone or idle although the transcript shows no end: it stopped at its last record.</summary>
    public void CloseStale() => EndTurn(LastActivity);

    /// <summary>Time the agent actually worked between two moments, leaving out the idle gaps between turns.</summary>
    public TimeSpan Worked(DateTime from, DateTime to)
    {
        var sum = TimeSpan.Zero;
        foreach (var (a, b) in _turns)
        {
            var s = a > from ? a : from;
            var e = b is { } x && x < to ? x : to;
            if (e > s) sum += e - s;
        }
        return sum;
    }

    private static string Describe(string tool, JsonElement i)
    {
        string? File() => System.IO.Path.GetFileName(Str(i, "file_path") ?? "");
        return tool switch
        {
            "Bash" or "PowerShell" => Str(i, "description") ?? "Running a command",
            "Read" => $"Reading {File()}",
            "Edit" or "Write" => $"Writing {File()}",
            "Grep" or "Glob" => "Searching files",
            "Agent" => $"Subagent: {Str(i, "description")}",
            "WebSearch" => "Searching the web",
            "AskUserQuestion" => "Asking you a question",
            _ => "Using " + tool[(tool.LastIndexOf("__") is var k and >= 0 ? k + 2 : 0)..].Replace('_', ' ')
        };
    }

    private static string Clean(string t)
    {
        t = Regex.Replace(t, @"<system-reminder>.*?</system-reminder>", "", RegexOptions.Singleline);
        t = Regex.Replace(t, @"</?[a-z_-]+( [^<>]*)?>", " ");
        t = Regex.Replace(t, @"\s+", " ").Trim();
        return t.Length == 0 ? "(no text)" : t.Length > 400 ? t[..400] + "…" : t;
    }

    private static string? Str(JsonElement o, string k) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Flag(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
}
