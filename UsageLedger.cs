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
    // There is one of these for every reply ever made, so it is kept small: the model is a number in the list of models.
    private readonly record struct Entry(DateTime At, uint Input, uint Output, uint Cached, ushort Model)
    {
        public Tokens Used => new(Input, Output, Cached);
    }
    private sealed record Reader(Provider Provider, JsonlTail Tail, CodexCalls Codex);

    private readonly string? _log, _marks;
    private readonly bool _save;
    private readonly Dictionary<ulong, Entry> _entries = [];
    private readonly Dictionary<string, Reader> _readers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Mark> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(Provider Provider, string Name)> _models = [];
    private readonly HashSet<ulong> _unsaved = [];
    private readonly Queue<(string Path, Reader Reader)> _waiting = [];
    private DateTime _nextSave;
    private List<ProviderUsage>? _sum;
    private DateTime _summed;
    private long _good;   // length of the part of the log that is known to be whole
    private bool _marksChanged;
    private bool _loaded = true;   // false while a count exists that couldn't be read, and so must not be written over

    /// <summary>What went wrong with saving, or null.</summary>
    public string? Problem { get; private set; }

    /// <param name="folder">Where to keep the count, or null to keep it in memory only.</param>
    /// <param name="save">False to read an existing count without changing it.</param>
    public UsageLedger(string? folder, bool save = true)
    {
        if (folder is null) return;
        (_log, _marks, _save) = (Path.Combine(folder, "usage.log"), Path.Combine(folder, "usage.json"), save);
        _loaded = Load();
    }

    /// <summary>
    /// Reads what is new in every chat on this PC. The first time that is everything, so it stops after a while and
    /// returns null; the next call goes on from there. Throws while the saved count can't be read.
    /// </summary>
    public IReadOnlyList<ProviderUsage>? Refresh(TimeSpan most, CancellationToken stop)
    {
        if (!_loaded && !(_loaded = Load())) throw new IOException(Problem);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (_waiting.Count == 0) Look();
        while (_waiting.TryPeek(out var next))
        {
            stop.ThrowIfCancellationRequested();
            var (r, before) = (next.Reader, next.Reader.Tail.Offset);
            const long part = 16 * 1024 * 1024;
            bool more = false;
            try
            {
                if (r.Provider == Provider.Claude) r.Tail.Poll(Calls.ClaudeWanted, o => { var c = Calls.Claude(o); if (!Calls.MadeUp(o)) Health.Reply(c != null); Add(r.Provider, c); }, null, part);
                else r.Tail.Poll(CodexCalls.Wanted, o => { var c = r.Codex.Read(o); if (Calls.Str(o, "type") == "token_usage_record") Health.Reply(c != null); Add(r.Provider, c); }, () => r.Codex.Exact = false, part);
                more = r.Tail.More;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ZstdSharp.ZstdException) { }
            if (r.Tail.Offset != before) _marksChanged = true;
            if (!more) _waiting.Dequeue();
            if (_waiting.Count > 0 && most != Timeout.InfiniteTimeSpan && clock.Elapsed > most) return null;
        }
        // Saved once a minute. If the program ends before that, the same records are simply read again next time.
        if (DateTime.UtcNow >= _nextSave) { Save(); _nextSave = DateTime.UtcNow.AddMinutes(1); }
        if (_sum is null || _summed != DateTime.Today) { _sum = Sum(); _summed = DateTime.Today; }
        return _sum;
    }

    /// <summary>Lists the chats that may hold something new.</summary>
    private void Look()
    {
        var here = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var claude = new DirectoryInfo(Path.Combine(Calls.ClaudeRoot, "projects"));
        if (claude.Exists)
            foreach (var f in claude.EnumerateFiles("*.jsonl", SearchOption.AllDirectories))
                // The folder listing already tells the length, though it can lag behind for a file in use.
                See(f.FullName, Provider.Claude, DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(1) ? f.Length : -1);
        foreach (var f in Calls.CodexFiles(".jsonl").Concat(Calls.CodexFiles(".jsonl.zst"))) See(f, Provider.Codex, -1);
        foreach (var gone in _readers.Keys.Where(p => !here.Contains(p)).ToList()) { _readers.Remove(gone); _marksChanged = true; }

        void See(string path, Provider provider, long length)
        {
            here.Add(path);
            if (!_readers.TryGetValue(path, out var r))
            {
                _known.Remove(path, out var m);
                m ??= new(0);
                _readers[path] = r = new(provider, new(path, m.Offset), new() { Model = m.Model, Exact = m.Exact });
            }
            if (length != r.Tail.Offset) _waiting.Enqueue((path, r));
        }
    }

    private static uint Small(long n) => (uint)Math.Clamp(n, 0, uint.MaxValue);

    private ushort Model(Provider provider, string name)
    {
        var at = _models.IndexOf((provider, name));
        if (at < 0) { at = _models.Count; _models.Add((provider, name)); }
        return checked((ushort)at);
    }

    private void Add(Provider provider, Call? found)
    {
        if (found is not { } c) return;
        var key = Calls.Key(provider, c.Id);
        var e = new Entry(c.At, Small(c.Used.Input), Small(c.Used.Output), Small(c.Used.Cached), 0);
        if (_entries.TryGetValue(key, out var old))
        {
            // A reply spans several records, and the later ones can hold a higher count. A copy can carry a later time.
            e = new(c.At < old.At ? c.At : old.At, Math.Max(old.Input, e.Input), Math.Max(old.Output, e.Output), Math.Max(old.Cached, e.Cached), old.Model);
            if (e == old) return;
        }
        else e = e with { Model = Model(provider, c.Model) };
        _entries[key] = e;
        if (_save) _unsaved.Add(key);
        _sum = null;
    }

    private List<ProviderUsage> Sum()
    {
        DateTime today = DateTime.Today.ToUniversalTime(), week = DateTime.Today.AddDays(-6).ToUniversalTime(), month = DateTime.Today.AddDays(-29).ToUniversalTime();
        var models = new Tokens[_models.Count];
        var periods = new (bool Any, DateTime Since, Tokens Today, Tokens Week, Tokens Month, Tokens All)[2];
        foreach (var e in _entries.Values)
        {
            ref var p = ref periods[(int)_models[e.Model].Provider];
            var used = e.Used;
            if (!p.Any || e.At < p.Since) (p.Any, p.Since) = (true, e.At);
            if (e.At >= today) p.Today += used;
            if (e.At >= week) p.Week += used;
            if (e.At >= month) p.Month += used;
            p.All += used;
            models[e.Model] += used;
        }
        return [.. Enumerable.Range(0, periods.Length).Where(i => periods[i].Any).Select(i => new ProviderUsage((Provider)i, periods[i].Since.ToLocalTime(),
            periods[i].Today, periods[i].Week, periods[i].Month, periods[i].All,
            [.. models.Select((used, m) => (_models[m].Provider, Usage: new ModelUsage(_models[m].Name, used)))
                .Where(m => m.Provider == (Provider)i && m.Usage.Used != default).Select(m => m.Usage).OrderByDescending(m => m.Used.Fresh)]))];
    }

    /// <summary>Gives back the room the tables grew beyond what they hold.</summary>
    public void Trim() { _entries.TrimExcess(); _known.TrimExcess(); _unsaved.TrimExcess(); _waiting.TrimExcess(); }

    /// <summary>Reads the saved count. False when there is one that can't be read right now, for example because a backup has it open.</summary>
    private bool Load()
    {
        _entries.Clear(); _known.Clear(); _models.Clear(); _good = 0;
        try
        {
            using var r = new BinaryReader(new FileStream(_log!, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024));
            try
            {
                while (r.BaseStream.Position < r.BaseStream.Length)
                {
                    var (key, provider, at, model) = (r.ReadUInt64(), (Provider)r.ReadByte(), new DateTime(r.ReadInt64(), DateTimeKind.Utc), r.ReadString());
                    if (!Enum.IsDefined(provider)) break;
                    _entries[key] = new(at, Small(r.ReadInt64()), Small(r.ReadInt64()), Small(r.ReadInt64()), Model(provider, model));   // a later line about the same reply replaces the earlier one
                    _good = r.BaseStream.Position;
                }
            }
            catch (Exception e) when (e is EndOfStreamException or ArgumentException or FormatException) { }   // cut off while being written
            Problem = null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }   // the first time
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Problem = "Couldn't read the lifetime count. Trying again.";
            Log.Error("Reading usage.log", e);
            return false;
        }
        try
        {
            // Without the count itself, the marks would make everything before them go missing. Without the marks, every chat is just read again.
            foreach (var (k, v) in JsonSerializer.Deserialize(File.ReadAllText(_marks!), Json.Default.DictionaryStringMark) ?? []) _known[k] = v;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return true;
    }

    /// <summary>Writes down what isn't saved yet.</summary>
    public void Save()
    {
        if (!_save || !_loaded) return;
        try
        {
            if (_unsaved.Count > 0)
            {
                // A few bytes past the good part are a line that was cut off. More than that is a damaged log, so it is kept aside.
                if (File.Exists(_log) && new FileInfo(_log!).Length - _good > 4096)
                {
                    File.Copy(_log!, $"{_log}.damaged-{DateTime.Now:yyyyMMdd-HHmmss}", true);
                    Log.Say("Part of usage.log was damaged; a copy was kept");
                }
                using var f = new FileStream(_log!, FileMode.OpenOrCreate, FileAccess.Write);
                if (f.Length < _good) { _good = 0; _unsaved.UnionWith(_entries.Keys); }   // it was deleted or cut meanwhile: write it all again
                f.SetLength(_good);
                f.Seek(0, SeekOrigin.End);
                using var w = new BinaryWriter(f);
                foreach (var key in _unsaved)
                {
                    var e = _entries[key];
                    var (provider, model) = _models[e.Model];
                    w.Write(key); w.Write((byte)provider); w.Write(e.At.Ticks); w.Write(model);
                    w.Write((long)e.Input); w.Write((long)e.Output); w.Write((long)e.Cached);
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
                Files.Save(_marks!, JsonSerializer.Serialize(marks, Json.Default.DictionaryStringMark));
                _marksChanged = false;
            }
            Problem = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Problem = "Couldn't save the lifetime count."; }
    }
}
