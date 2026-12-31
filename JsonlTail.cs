using System.Text.Json;

namespace AgentTracker;

/// <summary>
/// Follows a growing .jsonl file, handing over only the records appended since the last call.
/// Read-only: the file is opened with full sharing and is never written to.
/// Codex compresses old chats to .jsonl.zst; those never grow and are read once, whole.
/// </summary>
public sealed class JsonlTail(string path, long offset = 0)
{
    /// <summary>The last call stopped before the end of the file.</summary>
    public bool More { get; private set; }

    public delegate bool Filter(ReadOnlySpan<byte> line);

    /// <summary>How much of the file has been read, so a later run can go on from there.</summary>
    public long Offset { get; private set; } = offset;
    private long _seen = -1;   // the length at the last look, which also counts a half-written last line

    // Every file is read through the same small buffer; only a longer line gets a bigger one, and only for as long as it takes.
    [ThreadStatic] private static byte[]? _shared;

    public static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);

    /// <param name="wanted">A cheap check on the raw line, so big irrelevant records are never parsed.</param>
    /// <param name="restarted">Called when the file shrank and is about to be read again from the top.</param>
    /// <param name="most">About how many bytes to read at most in one go; <see cref="More"/> tells whether some are left.</param>
    /// <returns>Whether there was anything new.</returns>
    public bool Poll(Filter wanted, Action<JsonElement> row, Action? restarted = null, long most = long.MaxValue)
    {
        More = false;
        // Asking for the length doesn't open the file, so a chat that hasn't moved costs next to nothing.
        var length = new FileInfo(path).Length;
        if (length == _seen || length == Offset) return false;

        using var fs = Open(path);
        length = fs.Length;
        if (length < Offset) { Offset = 0; restarted?.Invoke(); }

        if (path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase))
        {
            using var plain = new ZstdSharp.DecompressionStream(fs);
            Lines(plain, wanted, row, null, long.MaxValue);
            Offset = _seen = length;
            return true;
        }
        fs.Seek(Offset, SeekOrigin.Begin);
        // Only whole lines count as consumed; a half-written last line is read again next time.
        var from = Offset;
        More = !Lines(fs, wanted, row, used => Offset += used, most);
        _seen = More ? -1 : length;
        return Offset != from;
    }

    /// <summary>Handles every whole line and reports how many bytes each round used up. False when it stopped early.</summary>
    private static bool Lines(Stream from, Filter wanted, Action<JsonElement> row, Action<int>? consumed, long most)
    {
        var buf = _shared ??= new byte[64 * 1024];
        int filled = 0, looked = 0, n;
        while ((n = from.Read(buf, filled, buf.Length - filled)) > 0)
        {
            filled += n;
            int start = 0, nl;
            while ((nl = buf.AsSpan(looked, filled - looked).IndexOf((byte)'\n')) >= 0)
            {
                int end = looked + nl;
                if (wanted(buf.AsSpan(start, end - start)))
                    try
                    {
                        using var doc = JsonDocument.Parse(buf.AsMemory(start, end - start));
                        row(doc.RootElement);
                    }
                    catch (JsonException) { /* not a valid record */ }
                    // One record of an unexpected shape must not take the rest of the chat, or the whole app, with it.
                    catch (Exception e) when (e is not (IOException or UnauthorizedAccessException or OperationCanceledException)) { Health.Skip(e); }
                start = looked = end + 1;
            }
            consumed?.Invoke(start);
            if (start > 0 && (most -= start) <= 0) return false;
            filled -= start;
            Buffer.BlockCopy(buf, start, buf, 0, filled);
            looked = filled;
            if (filled == buf.Length) Array.Resize(ref buf, buf.Length * 2);
            else if (filled < _shared.Length / 2 && buf != _shared) { Buffer.BlockCopy(buf, 0, _shared, 0, filled); buf = _shared; }
        }
        return true;
    }
}
