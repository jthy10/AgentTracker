using System.Diagnostics;
using System.IO;

namespace AgentTracker;

/// <summary>Finds the official codex program and asks it about the sign-in. This app never reads the login itself.</summary>
public static class CodexCli
{
    public static string? Find()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var installed = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(d => new[] { "codex.exe", "codex.cmd" }.Select(f => Path.Combine(d.Trim('"'), f))).FirstOrDefault(File.Exists);
        if (installed != null) return installed;

        // Otherwise the newest copy that the Codex app or the editor extension keeps for itself.
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true };
        var extensions = new[] { ".vscode", ".vscode-insiders", ".cursor", ".windsurf" }.Select(e => Path.Combine(home, e, "extensions"))
            .Where(Directory.Exists).SelectMany(d => Directory.EnumerateDirectories(d, "openai.chatgpt-*")).Select(d => Path.Combine(d, "bin"));
        return extensions.Append(Path.Combine(local, "OpenAI", "Codex", "bin"))
            .Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d, "codex.exe", opts))
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    /// <summary>Whether Codex on this PC is signed in, or null when that can't be told.</summary>
    public static async Task<bool?> SignedIn(CancellationToken stop)
    {
        try
        {
            if (Find() is not { } exe) return null;
            var (code, output) = await ClaudeCli.Run(exe, Path.GetTempPath(), stop, "login", "status");
            return code == 0 ? true : output.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) ? false : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or OperationCanceledException) { return null; }
    }

    /// <summary>Signs Codex on this PC out through the official program. Returns what went wrong, or null.</summary>
    public static async Task<string?> SignOut(CancellationToken stop)
    {
        if (Find() is not { } exe) return "Codex wasn't found.";
        try
        {
            var (code, output) = await ClaudeCli.Run(exe, Path.GetTempPath(), stop, "logout");
            return code == 0 ? null : output.Trim().Split('\n')[^1].Trim();   // warnings come before the reason
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or OperationCanceledException) { return e.Message; }
    }

    /// <summary>Opens the official sign-in in its own window; the person completes it there. Null when it can't be opened.</summary>
    public static Process? OpenSignIn() => ClaudeCli.OpenWindow(Find(), "login");
}
