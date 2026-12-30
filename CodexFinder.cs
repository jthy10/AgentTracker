using System.Diagnostics;
using System.Text.Json;

namespace AgentTracker;

/// <summary>Finds recent Codex chats, their names, and whether Codex is still running.</summary>
public sealed class CodexFinder
{
    private readonly Dictionary<string, (long Length, DateTime Last)> _seen = [];
    private readonly Dictionary<string, string> _names = [];
    private JsonlTail? _index;
    private DateTime? _runningSince;
    private DateTime _nextLook;

    /// <summary>Goes up with every name that was read.</summary>
    public int Names { get; private set; }

    /// <summary>Adds recently used chats to the open ones and drops those that have become old.</summary>
    public void Discover(Dictionary<string, Transcript> open, DateTime cutoff)
    {
        var files = Calls.CodexFiles(".jsonl").ToHashSet();
        foreach (var f in files)
        {
            try
            {
                if (!_seen.TryGetValue(f, out var s) || s.Length != new FileInfo(f).Length)
                {
                    using var fs = JsonlTail.Open(f);
                    _seen[f] = s = (fs.Length, CodexTranscript.LastWritten(fs) ?? File.GetLastWriteTimeUtc(f));
                }
                if (s.Last > cutoff) open.TryAdd(f, new CodexTranscript(f)); else open.Remove(f);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        foreach (var gone in _seen.Keys.Where(f => !files.Contains(f)).ToList()) { _seen.Remove(gone); open.Remove(gone); }

        ReadNames();
    }

    private void ReadNames()
    {
        var file = Path.Combine(Calls.CodexRoot, "session_index.jsonl");
        if (!File.Exists(file)) return;
        try
        {
            (_index ??= new(file)).Poll(_ => true, o =>
            {
                if (Calls.Str(o, "id") is { } id && Calls.Str(o, "thread_name") is { Length: > 0 } name) { _names[id] = name; Names++; }
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    /// <summary>When the Codex process that has run longest was started, or null when there is none.</summary>
    private static DateTime? RunningSince()
    {
        DateTime? first = null;
        foreach (var p in Process.GetProcessesByName("codex"))
            using (p)
                try { var at = p.StartTime.ToUniversalTime(); if (first is null || at < first) first = at; }
                catch (System.ComponentModel.Win32Exception) { first = DateTime.MinValue; }   // running, but not ours to ask
                catch (InvalidOperationException) { }   // just closed
        return first;
    }

    /// <summary>
    /// Codex doesn't say which chats are live, so a turn without an end counts as running while a Codex process from
    /// before its last record is still there, for up to six hours of silence.
    /// </summary>
    public bool StillRunning(DateTime lastActivity)
    {
        // Listing every process is slow, so it is only done while a chat depends on it.
        if (DateTime.UtcNow >= _nextLook) { _runningSince = RunningSince(); _nextLook = DateTime.UtcNow.AddSeconds(5); }
        return _runningSince is { } at && at <= lastActivity && DateTime.UtcNow - lastActivity < TimeSpan.FromHours(6);
    }

    /// <summary>Names the chats, and counts what subagents and automatic reviews used under the chat they work for.</summary>
    public void Join(IReadOnlyList<CodexTranscript> all)
    {
        foreach (var t in all) t.Title = _names.GetValueOrDefault(t.SessionId);
        var byId = all.DistinctBy(t => t.SessionId).ToDictionary(t => t.SessionId);
        foreach (var g in all.Where(t => t.Parent != null).GroupBy(Top))
            if (g.Key is { } top) top.CountHelpers(g);

        CodexTranscript? Top(CodexTranscript t)
        {
            for (int i = 0; i < 10 && t.Parent is { } id; i++) { if (!byId.TryGetValue(id, out var up)) return null; t = up; }
            return t.Parent is null ? t : null;
        }
    }
}
