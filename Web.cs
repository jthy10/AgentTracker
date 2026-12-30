using System.Runtime.InteropServices;

namespace AgentTracker;

/// <summary>One download over https through Windows' own WinHTTP, which is far smaller than .NET's web client.</summary>
public sealed unsafe partial class Web : IDisposable
{
    private readonly nint _session, _connection, _request;
    private readonly long _length;

    /// <param name="patience">How long each step may take.</param>
    public Web(string url, TimeSpan patience)
    {
        var u = new Uri(url);
        try
        {
            const uint automaticProxy = 4, secure = 0x00800000, asNumber = 0x20000000, status = 19, length = 5;
            _session = Check(WinHttpOpen("AgentTracker", automaticProxy, null, null, 0));   // GitHub refuses requests without a name
            int ms = (int)patience.TotalMilliseconds;
            Check(WinHttpSetTimeouts(_session, ms, ms, ms, ms));
            _connection = Check(WinHttpConnect(_session, u.Host, (ushort)u.Port, 0));
            _request = Check(WinHttpOpenRequest(_connection, "GET", u.PathAndQuery, null, null, 0, secure));
            Check(WinHttpSendRequest(_request, null, 0, null, 0, 0, 0));
            Check(WinHttpReceiveResponse(_request, 0));
            uint code = 0, size = 4;
            Check(WinHttpQueryHeaders(_request, status | asNumber, null, &code, &size, null));
            if (code != 200) throw new IOException($"GitHub answered with error {code}.");
            var digits = stackalloc char[32];
            size = 64;
            if (WinHttpQueryHeaders(_request, length, null, digits, &size, null) != 0) long.TryParse(new ReadOnlySpan<char>(digits, (int)size / 2), out _length);
        }
        catch { Dispose(); throw; }
    }

    public void CopyTo(Stream to, IProgress<int>? percent, CancellationToken stop)
    {
        var buffer = new byte[64 * 1024];
        long done = 0;
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            uint n;
            fixed (byte* p = buffer) Check(WinHttpReadData(_request, p, (uint)buffer.Length, &n));
            if (n == 0) break;
            to.Write(buffer, 0, (int)n);
            done += n;
            if (_length > 0) percent?.Report((int)(done * 100 / _length));
        }
        if (_length > 0 && done != _length) throw new IOException("The download was cut off.");
    }

    public void Dispose()
    {
        foreach (var h in new[] { _request, _connection, _session }) if (h != 0) WinHttpCloseHandle(h);
    }

    private static nint Check(nint handle) => handle != 0 ? handle : throw new IOException($"The connection failed (error {Marshal.GetLastPInvokeError()}).");
    private static void Check(int ok) => Check((nint)ok);

    private const string Dll = "winhttp.dll";
    [LibraryImport(Dll, SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial nint WinHttpOpen(string agent, uint access, string? proxy, string? bypass, uint flags);
    [LibraryImport(Dll, SetLastError = true)] private static partial int WinHttpSetTimeouts(nint h, int resolve, int connect, int send, int receive);
    [LibraryImport(Dll, SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial nint WinHttpConnect(nint session, string host, ushort port, uint reserved);
    [LibraryImport(Dll, SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial nint WinHttpOpenRequest(nint connection, string verb, string path, string? version, string? referrer, nint accept, uint flags);
    [LibraryImport(Dll, SetLastError = true)] private static partial int WinHttpSendRequest(nint request, char* headers, uint length, void* body, uint bodyLength, uint total, nint context);
    [LibraryImport(Dll, SetLastError = true)] private static partial int WinHttpReceiveResponse(nint request, nint reserved);
    [LibraryImport(Dll, SetLastError = true)] private static partial int WinHttpQueryHeaders(nint request, uint what, char* name, void* buffer, uint* size, uint* index);
    [LibraryImport(Dll, SetLastError = true)] private static partial int WinHttpReadData(nint request, byte* buffer, uint size, uint* read);
    [LibraryImport(Dll)] private static partial int WinHttpCloseHandle(nint h);
}
