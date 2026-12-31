using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentTracker;

public enum Provider { Claude, Codex }

/// <summary>One model reply and what it used. The id is the same wherever a copy of the reply turns up.</summary>
public readonly record struct Call(string Id, DateTime At, string Model, Tokens Used);

/// <summary>Finds the token use in the records of Claude Code and Codex.</summary>
public static class Calls
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static string Root(string variable, string folder) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } d ? d : Path.Combine(Home, folder);
    public static readonly string ClaudeRoot = Root("CLAUDE_CONFIG_DIR", ".claude"), CodexRoot = Root("CODEX_HOME", ".codex");

    /// <summary>Every Codex chat file with this ending, archived chats included.</summary>
    public static IEnumerable<string> CodexFiles(string ending) =>
        new[] { "sessions", "archived_sessions" }.Select(d => Path.Combine(CodexRoot, d)).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Where(f => f.EndsWith(ending, StringComparison.OrdinalIgnoreCase));

    /// <summary>A short stand-in for a reply's id, so the ids themselves needn't be kept. The usage log uses it too.</summary>
    public static ulong Key(Provider provider, string id)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{provider} {id}"), hash);
        return BitConverter.ToUInt64(hash);
    }

    public static bool ClaudeWanted(ReadOnlySpan<byte> line) => line.IndexOf("\"type\":\"assistant\""u8) >= 0;

    public static Call? Claude(JsonElement o)
    {
        if (!o.TryGetProperty("message", out var m) || Str(m, "id") is not { } id
            || !m.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object || Time(o) is not { } at) return null;
        var model = Str(m, "model") ?? "";
        if (model.StartsWith('<')) return null;   // a message the program made up itself, not a model reply
        return new(id, at, model, new(Num(u, "input_tokens") + Num(u, "cache_creation_input_tokens"),
            Num(u, "output_tokens"), Num(u, "cache_read_input_tokens")));
    }

    /// <summary>A message the program wrote itself in the model's place, such as an error. It used no tokens.</summary>
    public static bool MadeUp(JsonElement o) => o.TryGetProperty("message", out var m) && Str(m, "model") is ['<', ..];

    public static string? Str(JsonElement o, string k) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    public static long Num(JsonElement o, string k) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
    public static DateTime? Time(JsonElement o) =>
        DateTime.TryParse(Str(o, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
}

/// <summary>
/// Reads token use from one Codex chat file, which takes a little memory: the model is named in one record and its use
/// in another, and newer versions write each reply's use twice.
/// </summary>
public sealed class CodexCalls
{
    public string Model { get; set; } = "";
    /// <summary>This file has per-reply records, so the running totals next to them say nothing new.</summary>
    public bool Exact { get; set; }

    public static bool Wanted(ReadOnlySpan<byte> line)
    {
        var head = line[..Math.Min(200, line.Length)];
        return head.IndexOf("\"type\":\"turn_context\""u8) >= 0 || head.IndexOf("\"type\":\"token_usage_record\""u8) >= 0
            || head.IndexOf("\"type\":\"token_count\""u8) >= 0;
    }

    public Call? Read(JsonElement o)
    {
        if (!o.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return null;
        switch (Calls.Str(o, "type"))
        {
            case "turn_context": Model = Calls.Str(p, "model") ?? Model; return null;
            case "token_usage_record":
                if (Calls.Str(p, "response_id") is not { } id || !p.TryGetProperty("usage", out var u) || Calls.Time(o) is not { } at) return null;
                Exact = true;
                return new(id, at, Calls.Str(p, "model") ?? Model, Used(u));
            case "event_msg" when !Exact && Calls.Str(p, "type") == "token_count":
                if (!p.TryGetProperty("info", out var i) || i.ValueKind != JsonValueKind.Object || Calls.Time(o) is not { } when
                    || !i.TryGetProperty("last_token_usage", out var last) || !i.TryGetProperty("total_token_usage", out var total)) return null;
                // These have no id. A subagent's file starts with a copy of its parent's records under new times, and the
                // running total together with the latest use tells such a copy from a new reply.
                return new($"{Used(total)}{Used(last)}", when, Model, Used(last));
            default: return null;
        }
    }

    /// <summary>Codex counts cached input as part of the input; here the two are kept apart.</summary>
    private static Tokens Used(JsonElement u)
    {
        var cached = Calls.Num(u, "cached_input_tokens");
        return new(Math.Max(0, Calls.Num(u, "input_tokens") - cached), Calls.Num(u, "output_tokens"), cached);
    }
}
