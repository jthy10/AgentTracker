using System.Diagnostics;

namespace AgentTracker;

/// <summary>Finds and runs the official claude program.</summary>
public static class ClaudeCli
{
    public static async Task<(int Code, string Output)> Run(string exe, string folder, CancellationToken stop, params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args)
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = folder,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            p.StandardInput.Close();
            var errors = p.StandardError.ReadToEndAsync(limit.Token);
            var text = await p.StandardOutput.ReadToEndAsync(limit.Token);
            var problems = await errors;
            await p.WaitForExitAsync(limit.Token);
            return (p.ExitCode, p.ExitCode == 0 ? text : text + problems);
        }
        finally { try { if (!p.HasExited) p.Kill(true); } catch (AggregateException) { } }   // some of its helpers may refuse
    }

    /// <summary>Starts a program in a window of its own. Null when it is missing or can't be started.</summary>
    public static Process? OpenWindow(string? exe, string args)
    {
        if (exe is null) return null;
        try { return Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, WorkingDirectory = Path.GetTempPath() }); }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>
    /// The setting that would make Claude Code bill an API account instead of using the plan, or null. Nothing is started
    /// unattended while one is set.
    /// </summary>
    public static string? BilledBy() => new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX" }
        .FirstOrDefault(v => Environment.GetEnvironmentVariable(v) is { Length: > 0 } and not "0");

    public static string? Find()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var installed = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(home, ".local", "bin")).Select(d => Path.Combine(d.Trim('"'), "claude.exe")).FirstOrDefault(File.Exists);
        if (installed != null) return installed;

        // Otherwise use the newest copy that the Claude desktop app keeps for itself.
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true };
        return new[] { Path.Combine(roaming, "Claude", "claude-code") }
            .Concat(Directory.Exists(Path.Combine(local, "Claude-Data"))
                ? Directory.EnumerateDirectories(Path.Combine(local, "Claude-Data"), "*", new EnumerationOptions { IgnoreInaccessible = true }).Select(d => Path.Combine(d, "claude-code")) : [])
            .Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d, "claude.exe", opts))
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }
}
