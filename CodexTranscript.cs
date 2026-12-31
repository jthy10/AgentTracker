using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentTracker;

/// <summary>What one Codex chat has done so far, worked out from its session file.</summary>
public sealed partial class CodexTranscript(string path) : Transcript(path)
{
    private readonly JsonlTail _tail = new(path);
    private CodexCalls _reader = new();
    private bool _described;

    public override Provider Provider => Provider.Codex;
    /// <summary>The chat this one works for, when it is a subagent or an automatic review.</summary>
    public string? Parent { get; private set; }
    /// <summary>The plan limits as Codex last wrote them down here.</summary>
    public LimitsView? Limits { get; private set; }
    private bool _limitReached;

    public override void Poll()
    {
        if (_tail.Poll(Wanted, Row, Restart)) Version++;
    }

    private void Restart()
    {
        Reset();
        (_reader, _described, Parent, Limits, _limitReached) = (new(), false, null, null, false);
    }

    private static bool Wanted(ReadOnlySpan<byte> line)
    {
        // Every record names its type near the start; tool output and the model's own text are skipped unread.
        var h = line[..Math.Min(320, line.Length)];
        return CodexCalls.Wanted(line) || h.IndexOf("\"type\":\"session_meta\""u8) >= 0 || h.IndexOf("\"type\":\"task_"u8) >= 0
            || h.IndexOf("\"type\":\"turn_aborted\""u8) >= 0 || h.IndexOf("\"type\":\"UserMessage\""u8) >= 0
            || h.IndexOf("\"type\":\"user_message\""u8) >= 0 || h.IndexOf("\"type\":\"error\""u8) >= 0
            || h.IndexOf("\"type\":\"function_call\""u8) >= 0 || h.IndexOf("\"type\":\"custom_tool_call\""u8) >= 0
            || h.IndexOf("\"type\":\"function_call_output\""u8) >= 0;
    }

    private void Row(JsonElement o)
    {
        if (Calls.Time(o) is not { } ts || !o.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return;
        if (ts < LastActivity) ts = LastActivity;
        LastActivity = ts;

        if (_reader.Read(o) is { } call)
        {
            Count(call);
            Model = call.Model;
            Context = call.Used.Input + call.Used.Cached;
        }
        var kind = Str(p, "type");
        switch (Str(o, "type"))
        {
            case "session_meta" when !_described:   // a forked chat repeats its parent's description after its own
                _described = true;
                SessionId = Str(p, "id") ?? SessionId;
                Cwd = Str(p, "cwd");
                Parent = Str(p, "parent_thread_id");
                break;
            case "turn_context": Model = Str(p, "model") ?? Model; Cwd ??= Str(p, "cwd"); break;
            case "event_msg": Event(kind, p, ts); break;
            case "response_item" when kind is "function_call" or "custom_tool_call": Tool(Str(p, "name") ?? "", p, ts); break;
            case "response_item": Ask(false, ts); break;
        }
    }

    private void Event(string? kind, JsonElement p, DateTime ts)
    {
        switch (kind)
        {
            case "task_started": Begin(ts); break;
            case "task_complete":
                EndTurn(ts);
                if (_limitReached) HitLimit(ts);
                break;
            case "turn_aborted":
                EndTurn(ts);
                if (Prompts.Count > 0) Prompts[^1].Interrupted = true;
                break;
            case "error":
                if (p.TryGetProperty("codex_error_info", out var info) && info.ToString().Contains("usage_limit", StringComparison.OrdinalIgnoreCase)) HitLimit(ts);
                break;
            case "item_completed" when p.TryGetProperty("item", out var item) && Str(item, "type") == "UserMessage":
                var text = new StringBuilder();
                if (item.TryGetProperty("content", out var parts) && parts.ValueKind == JsonValueKind.Array)
                    foreach (var c in parts.EnumerateArray()) text.Append(Str(c, "type") == "text" ? Str(c, "text") + "\n" : "[image] ");
                Asked(Str(item, "id"), text.ToString(), ts);
                break;
            case "user_message": Asked(null, Str(p, "message") ?? "", ts); break;   // older versions
            case "token_count": ReadLimits(p, ts); break;
        }
    }

    private void Begin(DateTime ts)
    {
        if (!TurnOpen) Turns.Add((ts, null));
        Limit = null; _limitReached = false; Activity = null; Ask(false, ts);
    }

    private void Asked(string? id, string text, DateTime ts)
    {
        // Codex puts a list of attached files in front of what the person wrote.
        var own = OwnWords().Match(text);
        text = Clean(own.Success ? own.Groups[1].Value is var t && string.IsNullOrWhiteSpace(t) ? "[pasted text]" : t : text);
        // Some versions write a message down in both the old and the new way.
        if (Prompts.Count > 0 && Prompts[^1].Text == text && ts - Prompts[^1].Start < TimeSpan.FromSeconds(3)) return;
        Prompts.Add(new Prompt { Id = id ?? ts.Ticks.ToString(), Text = text, Start = ts });
        Ask(false, ts);
    }

    private void Tool(string name, JsonElement p, DateTime ts)
    {
        if (!TurnOpen) Begin(ts);
        var code = Str(p, "input") ?? "";   // newer versions call their tools from a short script
        var used = name == "exec" ? ToolName().Matches(code).Select(m => m.Groups[1].Value).ToList() : [name];
        if (used.Contains("update_plan") && Prompts.Count > 0
            && (name == "exec" ? ScriptPlan(code) : JsonPlan(Str(p, "arguments"))) is { Count: > 0 } plan)
        {
            var now = Prompts[^1];
            now.Interrupted = false;
            SetPlan(now, plan, ts);
        }
        Ask(used.Contains("request_user_input"), ts);
        if (used.Find(t => t != "update_plan") is { } tool) Activity = Describe(tool);
    }

    private static List<(string, string?)> JsonPlan(string? arguments)
    {
        try
        {
            using var doc = JsonDocument.Parse(arguments ?? "");
            return !doc.RootElement.TryGetProperty("plan", out var plan) || plan.ValueKind != JsonValueKind.Array ? []
                : [.. plan.EnumerateArray().Where(s => Str(s, "step") != null).Select(s => (Str(s, "step")!, Str(s, "status")))];
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return []; }
    }

    private const string Quoted = """("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|`(?:\\.|[^`\\])*`)""";
    [GeneratedRegex($$"""["']?\bstep["']?\s*:\s*{{Quoted}}\s*,\s*["']?status["']?\s*:\s*["'`](\w+)""")] private static partial Regex PlanStep();
    [GeneratedRegex(@"\\(.)")] private static partial Regex Escaped();
    [GeneratedRegex(@"\btools\.(\w+)")] private static partial Regex ToolName();
    [GeneratedRegex(@"^\s*# Files .*?^## My request[^\n]*\n(.*)", RegexOptions.Singleline | RegexOptions.Multiline)] private static partial Regex OwnWords();

    private static List<(string, string?)> ScriptPlan(string code) =>
        [.. PlanStep().Matches(code[code.IndexOf("tools.update_plan", StringComparison.Ordinal)..])
            .Select(m => (Escaped().Replace(m.Groups[1].Value[1..^1], "$1"), (string?)m.Groups[2].Value))];

    private static string Describe(string tool) => tool switch
    {
        "exec_command" or "shell_command" or "shell" or "write_stdin" or "exec" => "Running a command",
        "wait" or "sleep" => "Waiting for a command",
        "apply_patch" => "Writing files",
        "view_image" => "Looking at an image",
        "spawn_agent" or "wait_agent" or "followup_task" or "send_message" => "Working with a subagent",
        "request_user_input" => "Asking you a question",
        _ when tool.Contains("web") => "Searching the web",
        _ => "Using " + tool[(tool.LastIndexOf("__") is var k and >= 0 ? k + 2 : 0)..].Replace('_', ' ')
    };

    private void ReadLimits(JsonElement p, DateTime ts)
    {
        if (!p.TryGetProperty("rate_limits", out var r) || r.ValueKind != JsonValueKind.Object
            || Str(r, "limit_id") is not (null or "codex")) return;   // other ids are extra limits of single models
        var found = new List<LimitView>();
        foreach (var name in new[] { "primary", "secondary" })
            if (r.TryGetProperty(name, out var w) && w.ValueKind == JsonValueKind.Object
                && w.TryGetProperty("used_percent", out var used) && used.ValueKind == JsonValueKind.Number && used.TryGetDouble(out var percent))
                found.Add(new(Calls.Num(w, "window_minutes") switch
                {
                    300 => AgentTracker.Limits.SessionLabel, 10080 => "Weekly limit",
                    0 => "Limit",
                    var m when m % 1440 == 0 => $"{m / 1440}-day limit",
                    var m => $"{Math.Max(1, m / 60)}-hour limit"
                }, percent, Calls.Num(w, "resets_at") is > 0 and < 253_402_300_800 and var at ? DateTimeOffset.FromUnixTimeSeconds(at).UtcDateTime : null));
        if (found.Count > 0) Limits = new(LimitState.Ok, ts, found);
        _limitReached = Str(r, "rate_limit_reached_type") != null;
    }

    private void HitLimit(DateTime ts)
    {
        EndTurn(ts);
        var full = Limits?.Windows.Where(w => w.Percent >= 100 && w.ResetsAt > ts).Max(w => w.ResetsAt);
        Limit = (ts, full ?? ts.AddHours(5));
    }

    /// <summary>
    /// When anything was last written. Codex keeps its files open, and Windows doesn't update their date until they are
    /// closed, so the last record is asked instead. Null when it can't be told.
    /// </summary>
    public static DateTime? LastWritten(FileStream fs)
    {
        foreach (var size in new[] { 64 * 1024, 4 * 1024 * 1024 })
        {
            var tail = new byte[Math.Min(size, fs.Length)];
            fs.Seek(-tail.Length, SeekOrigin.End);
            fs.ReadExactly(tail);
            var mark = "{\"timestamp\":\""u8;
            for (int end = tail.Length, at; (at = tail.AsSpan(0, end).LastIndexOf(mark)) >= 0; end = at)
            {
                if (at > 0 ? tail[at - 1] != '\n' : tail.Length < fs.Length) continue;
                var text = tail.AsSpan(at + mark.Length);
                if (text.IndexOf((byte)'"') is > 0 and var n && DateTime.TryParse(Encoding.ASCII.GetString(text[..n]), null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var when)) return when;
            }
            if (tail.Length == fs.Length) break;
        }
        return null;
    }
}
