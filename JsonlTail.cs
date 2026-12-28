using System.IO;
using System.Text.Json;

namespace AgentTracker;

/// <summary>
/// Follows a growing .jsonl file, handing over only the records appended since the last call.
/// Read-only: the file is opened with full sharing and is never written to.
/// </summary>
public sealed class JsonlTail(string path)
{
    public delegate bool Filter(ReadOnlySpan<byte> line);
    private long _offset;

    /// <param name="wanted">A cheap check on the raw line, so big irrelevant records are never parsed.</param>
    /// <param name="restarted">Called when the file shrank and is about to be read again from the top.</param>
    public void Poll(Filter wanted, Action<JsonElement> row, Action? restarted = null)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        if (fs.Length < _offset) { _offset = 0; restarted?.Invoke(); }
        if (fs.Length == _offset) return;
        fs.Seek(_offset, SeekOrigin.Begin);

        var buf = new byte[(int)Math.Clamp(fs.Length - _offset, 64 * 1024, 4 * 1024 * 1024)];
        int filled = 0, n;
        while ((n = fs.Read(buf, filled, buf.Length - filled)) > 0)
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
            // Only whole lines count as consumed; a half-written last line is read again next time.
            _offset += start;
            Buffer.BlockCopy(buf, start, buf, 0, filled - start);
            filled -= start;
            if (filled == buf.Length) Array.Resize(ref buf, buf.Length * 2);
        }
    }
}
