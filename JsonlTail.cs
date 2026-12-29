using System.IO;
using System.Text.Json;

namespace AgentTracker;

/// <summary>
/// Follows a growing .jsonl file, handing over only the records appended since the last call.
/// Read-only: the file is opened with full sharing and is never written to.
/// Codex compresses old chats to .jsonl.zst; those never grow and are read once, whole.
/// </summary>
public sealed class JsonlTail(string path, long offset = 0)
{
    public delegate bool Filter(ReadOnlySpan<byte> line);

    /// <summary>How much of the file has been read, so a later run can go on from there.</summary>
    public long Offset { get; private set; } = offset;

    public static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);

    /// <param name="wanted">A cheap check on the raw line, so big irrelevant records are never parsed.</param>
    /// <param name="restarted">Called when the file shrank and is about to be read again from the top.</param>
    public void Poll(Filter wanted, Action<JsonElement> row, Action? restarted = null)
    {
        using var fs = Open(path);
        var length = fs.Length;
        if (length < Offset) { Offset = 0; restarted?.Invoke(); }
        if (length == Offset) return;

        if (path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase))
        {
            using var plain = new ZstdSharp.DecompressionStream(fs);
            foreach (var _ in Lines(plain, 1024 * 1024, wanted, row)) { }
            Offset = length;
            return;
        }
        fs.Seek(Offset, SeekOrigin.Begin);
        // Only whole lines count as consumed; a half-written last line is read again next time.
        foreach (var used in Lines(fs, (int)Math.Clamp(length - Offset, 64 * 1024, 4 * 1024 * 1024), wanted, row)) Offset += used;
    }

    /// <summary>Handles every whole line and yields how many bytes each round used up.</summary>
    private static IEnumerable<int> Lines(Stream from, int size, Filter wanted, Action<JsonElement> row)
    {
        var buf = new byte[size];
        int filled = 0, n;
        while ((n = from.Read(buf, filled, buf.Length - filled)) > 0)
        {
            filled += n;
            int start = 0, nl;
            while ((nl = buf.AsSpan(start, filled - start).IndexOf((byte)'\n')) >= 0)
            {
                if (wanted(buf.AsSpan(start, nl)))
                    try
                    {
                        using var doc = JsonDocument.Parse(buf.AsMemory(start, nl));
                        row(doc.RootElement);
                    }
                    catch (JsonException) { /* not a valid record */ }
                start += nl + 1;
            }
            yield return start;
            Buffer.BlockCopy(buf, start, buf, 0, filled - start);
            filled -= start;
            if (filled == buf.Length) Array.Resize(ref buf, buf.Length * 2);
        }
    }
}
