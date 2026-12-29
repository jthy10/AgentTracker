using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentTracker;

public sealed record Update(Version Version, string Url, string Sha256);

/// <summary>Finds newer releases on GitHub and, when the person asks, puts the new program in place of this one.</summary>
public sealed class Updater
{
    private const string Latest = "https://api.github.com/repos/jthy10/AgentTracker/releases/latest";
    private const string Downloads = "https://github.com/jthy10/AgentTracker/releases/download/";
    public const string Page = "https://github.com/jthy10/AgentTracker/releases/latest";

    private static readonly HttpClient Http = MakeClient();
    private static HttpClient MakeClient()
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("AgentTracker");   // GitHub refuses requests without one
        return c;
    }

    public static Version Current { get; } = Three(typeof(Updater).Assembly.GetName().Version!);
    private static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>The latest release if it is newer than this program, otherwise null. Throws when GitHub can't be read.</summary>
    public static async Task<Update?> Check(CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        return Newer(await Http.GetStringAsync(Latest, limit.Token), Current);
    }

    public static Update? Newer(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        if (!Version.TryParse(doc.RootElement.GetProperty("tag_name").GetString()?.TrimStart('v'), out var v) || Three(v) <= current) return null;
        foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
        {
            if (a.GetProperty("name").GetString() != "AgentTracker.exe") continue;
            var url = a.GetProperty("browser_download_url").GetString() ?? "";
            var digest = a.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
            if (url.StartsWith(Downloads, StringComparison.Ordinal) && digest.StartsWith("sha256:", StringComparison.Ordinal))
                return new(Three(v), url, digest[7..]);
        }
        return null;   // released, but the download isn't there yet
    }

    /// <summary>Downloads the release, checks it is complete and unaltered, and swaps it in. The old file stays until the next start.</summary>
    public static async Task Install(Update u, string exe, IProgress<int> percent, CancellationToken stop)
    {
        var fresh = exe + ".download";
        try
        {
            using (var r = await Http.GetAsync(u.Url, HttpCompletionOption.ResponseHeadersRead, stop))
            {
                r.EnsureSuccessStatusCode();
                await using var from = await r.Content.ReadAsStreamAsync(stop);
                await using var to = File.Create(fresh);
                var buffer = new byte[1 << 17];
                long done = 0, total = r.Content.Headers.ContentLength ?? 0;
                while (true)
                {
                    using var stalled = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    stalled.CancelAfter(TimeSpan.FromSeconds(30));
                    var n = await from.ReadAsync(buffer, stalled.Token);
                    if (n == 0) break;
                    await to.WriteAsync(buffer.AsMemory(0, n), stop);
                    done += n;
                    if (total > 0) percent.Report((int)(done * 100 / total));
                }
            }
            await using (var f = File.OpenRead(fresh))
                if (!Convert.ToHexString(await SHA256.HashDataAsync(f, stop)).Equals(u.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The download didn't match the release.");

            // Windows lets a running program be renamed, though not overwritten.
            File.Move(exe, Old(exe), true);
            try { File.Move(fresh, exe); }
            catch { File.Move(Old(exe), exe); throw; }
        }
        finally { try { File.Delete(fresh); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    private static string Old(string exe) => exe + ".old";

    public static void Restart(string exe) =>
        Process.Start(new ProcessStartInfo(exe, ["--updated", Environment.ProcessId.ToString()]) { UseShellExecute = false })?.Dispose();

    /// <summary>Runs first in the new program: waits for the old one to close, then removes its file.</summary>
    public static void Finish(string exe, int? oldId)
    {
        if (oldId is { } id)
            try { using var p = Process.GetProcessById(id); p.WaitForExit(20000); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
        for (int i = 0; i < 10 && File.Exists(Old(exe)); i++)
            try { File.Delete(Old(exe)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (oldId is null) return; Thread.Sleep(200); }
    }
}
