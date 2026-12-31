using System.Diagnostics;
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

    public static Version Current { get; } = Three(typeof(Updater).Assembly.GetName().Version!);
    private static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>The latest release if it is newer than this program, otherwise null. Throws when GitHub can't be read.</summary>
    public static async Task<Update?> Check(CancellationToken stop)
    {
        return Newer(await Task.Run(() =>
        {
            using var r = new Web(Latest, TimeSpan.FromSeconds(20));
            using var all = new MemoryStream();
            r.CopyTo(all, null, stop);
            return System.Text.Encoding.UTF8.GetString(all.GetBuffer(), 0, (int)all.Length);
        }, stop), Current);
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
            await Task.Run(() =>
            {
                using var r = new Web(u.Url, TimeSpan.FromSeconds(30));
                using var to = File.Create(fresh);
                r.CopyTo(to, percent, stop);
            }, stop);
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

    /// <summary>Runs first in the new program: waits for the old one to close.</summary>
    public static void Finish(int? oldId)
    {
        if (oldId is { } id)
            try { using var p = Process.GetProcessById(id); p.WaitForExit(20000); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
    }

    /// <summary>Removes the program from before the update. Only called once the new one has run for a while, so a broken release leaves a way back.</summary>
    public static void CleanUp(string exe)
    {
        try { File.Delete(Old(exe)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
