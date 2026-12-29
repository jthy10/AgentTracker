using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentTracker;

public sealed record ModelUsage(string Model, Tokens Used);
public sealed record ProviderUsage(Provider Provider, DateTime Since, Tokens Today, Tokens Week, Tokens Month, Tokens Lifetime,
    IReadOnlyList<ModelUsage> Models);

/// <summary>
/// Lifetime token use. Claude Code deletes old chats, so every reply is noted in a file of our own the first time it is
/// seen and stays counted after its chat is gone. Only times, model names and token counts are kept, never any text.
/// </summary>
public sealed class UsageLedger
{
    private sealed record Entry(ulong Key, Provider Provider, DateTime At, string Model, Tokens Used);
    /// <summary>How far a chat file was read, and what has to be remembered to go on from there.</summary>
    private sealed record Mark(long Offset, string Model = "", bool Exact = false);
    private sealed record Reader(Provider Provider, JsonlTail Tail, CodexCalls Codex);

    private readonly string? _log, _marks;
    private readonly bool _save;
    private readonly Dictionary<ulong, Entry> _entries = [];
    private readonly Dictionary<string, Reader> _readers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Mark> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Entry> _unsaved = [];
    private readonly Lock _lock = new();
    private long _good;   // length of the part of the log that is known to be whole
    private bool _marksChanged;

    /// <summary>What went wrong with saving, or null.</summary>
    public string? Problem { get; private set; }

    /// <param name="folder">Where to keep the count, or null to keep it in memory only.</param>
    /// <param name="save">False to read an existing count without changing it.</param>
    public UsageLedger(string? folder, bool save = true)
    {
        if (folder is null) return;
        (_log, _marks, _save) = (Path.Combine(folder, "usage.log"), Path.Combine(folder, "usage.json"), save);
        Load();
    }

    /// <summary>Reads what is new in every chat on this PC. The first time that is everything, which can take a while.</summary>
    public IReadOnlyList<ProviderUsage> Refresh(CancellationToken stop)
    {
        var claude = Path.Combine(Calls.ClaudeRoot, "projects");
        var files = new List<(string Path, Provider Provider)>();
        if (Directory.Exists(claude)) files.AddRange(Directory.EnumerateFiles(claude, "*.jsonl", SearchOption.AllDirectories).Select(f => (f, Provider.Claude)));
        files.AddRange(Calls.CodexFiles(".jsonl").Concat(Calls.CodexFiles(".jsonl.zst")).Select(f => (f, Provider.Codex)));
        foreach (var (path, provider) in files)
            if (!_readers.ContainsKey(path))
            {
                var m = _known.GetValueOrDefault(path) ?? new(0);
                _readers[path] = new(provider, new(path, m.Offset), new() { Model = m.Model, Exact = m.Exact });
            }
        foreach (var gone in _readers.Keys.Except(files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase).ToList()) _readers.Remove(gone);

        Parallel.ForEach(_readers.Values, new ParallelOptions { CancellationToken = stop, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 6) }, r =>
        {
            var before = r.Tail.Offset;
            try
            {
                if (r.Provider == Provider.Claude) r.Tail.Poll(Calls.ClaudeWanted, o => Add(r.Provider, Calls.Claude(o)));
                else r.Tail.Poll(CodexCalls.Wanted, o => Add(r.Provider, r.Codex.Read(o)), () => r.Codex.Exact = false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ZstdSharp.ZstdException) { }
            if (r.Tail.Offset != before) _marksChanged = true;
        });
        if (_save) Save();
        return Sum();
    }

    private void Add(Provider provider, Call? found)
    {
        if (found is not { } c) return;
        var key = BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes($"{provider} {c.Id}")));
        lock (_lock)
        {
            var e = new Entry(key, provider, c.At, c.Model, c.Used);
            if (_entries.TryGetValue(key, out var old))
            {
                // A reply spans several records, and the later ones can hold a higher count. A copy can carry a later time.
                var most = new Tokens(Math.Max(old.Used.Input, c.Used.Input), Math.Max(old.Used.Output, c.Used.Output), Math.Max(old.Used.Cached, c.Used.Cached));
                e = old with { Used = most, At = c.At < old.At ? c.At : old.At };
                if (e == old) return;
            }
            _entries[key] = e;
            _unsaved.Add(e);
        }
    }

    private List<ProviderUsage> Sum()
    {
        DateTime today = DateTime.Today.ToUniversalTime(), week = DateTime.Today.AddDays(-6).ToUniversalTime(), month = DateTime.Today.AddDays(-29).ToUniversalTime();
        return [.. _entries.Values.GroupBy(e => e.Provider).OrderBy(g => g.Key).Select(g => new ProviderUsage(g.Key,
            g.Min(e => e.At).ToLocalTime(), Total(g.Where(e => e.At >= today)), Total(g.Where(e => e.At >= week)), Total(g.Where(e => e.At >= month)), Total(g),
            [.. g.GroupBy(e => e.Model).Select(m => new ModelUsage(m.Key, Total(m))).Where(m => m.Used != default).OrderByDescending(m => m.Used.Fresh)]))];

        static Tokens Total(IEnumerable<Entry> of) => of.Aggregate(default(Tokens), (sum, e) => sum + e.Used);
    }

    private void Load()
    {
        try
        {
            using var r = new BinaryReader(File.OpenRead(_log!));
            try
            {
                while (r.BaseStream.Position < r.BaseStream.Length)
                {
                    var e = new Entry(r.ReadUInt64(), (Provider)r.ReadByte(), new(r.ReadInt64(), DateTimeKind.Utc), r.ReadString(), new(r.ReadInt64(), r.ReadInt64(), r.ReadInt64()));
                    _entries[e.Key] = e;   // a later line about the same reply replaces the earlier one
                    _good = r.BaseStream.Position;
                }
            }
            catch (Exception e) when (e is EndOfStreamException or ArgumentException or FormatException) { }   // cut off while being written
            // Without the count itself, the marks would make everything before them go missing.
            foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, Mark>>(File.ReadAllText(_marks!)) ?? []) _known[k] = v;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private void Save()
    {
        try
        {
            if (_unsaved.Count > 0)
            {
                using var f = new FileStream(_log!, FileMode.OpenOrCreate, FileAccess.Write);
                f.SetLength(_good);
                f.Seek(0, SeekOrigin.End);
                using var w = new BinaryWriter(f);
                foreach (var e in _unsaved)
                {
                    w.Write(e.Key); w.Write((byte)e.Provider); w.Write(e.At.Ticks); w.Write(e.Model);
                    w.Write(e.Used.Input); w.Write(e.Used.Output); w.Write(e.Used.Cached);
                }
                w.Flush();
                f.Flush(true);
                _good = f.Position;
                _unsaved.Clear();
            }
            if (_marksChanged)
            {
                // Written after the count, so a crash in between only means reading a little twice.
                var marks = _readers.ToDictionary(r => r.Key, r => new Mark(r.Value.Tail.Offset, r.Value.Codex.Model, r.Value.Codex.Exact));
                File.WriteAllText(_marks + ".new", JsonSerializer.Serialize(marks));
                File.Move(_marks + ".new", _marks!, true);
                _marksChanged = false;
            }
            Problem = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Problem = "Couldn't save the lifetime count."; }
    }
}
