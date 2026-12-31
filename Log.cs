using System.Text.RegularExpressions;

namespace AgentTracker;

/// <summary>Writes this app's own small files whole or not at all, so a power cut can't leave half of one.</summary>
internal static class Files
{
    public static void Save(string path, string text)
    {
        File.WriteAllText(path + ".new", text);
        File.Move(path + ".new", path, true);
    }
}

/// <summary>
/// Notes errors in errors.log next to the program, for bug reports. Paths are left out and nothing from a chat is ever
/// written, the same error is noted once an hour at most, and the file stays small.
/// </summary>
public static partial class Log
{
    private const int Most = 64 * 1024;
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, DateTime> Said = [];
    private static string? _file;

    /// <summary>Until this is called nothing is written.</summary>
    public static void Open(string folder) => _file = Path.Combine(folder, "errors.log");

    public static void Error(string where, Exception e) => Say($"{where}: {e.GetType().Name}: {Clean(e.Message)}{(e.StackTrace is { } at ? "\n" + Clean(at) : "")}");

    public static void Say(string what)
    {
        lock (Gate)
        {
            if (_file is null || Said.TryGetValue(what, out var last) && DateTime.UtcNow - last < TimeSpan.FromHours(1)) return;
            if (Said.Count > 200) Said.Clear();
            Said[what] = DateTime.UtcNow;
            try
            {
                var old = File.Exists(_file) ? File.ReadAllText(_file) : "";
                if (old.Length > Most) old = old[^(Most / 2)..];
                Files.Save(_file, $"{old}{DateTime.Now:yyyy-MM-dd HH:mm:ss} {Updater.Current} {what}\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Takes out paths, which can hold a person's or a project's name.</summary>
    public static string Clean(string text) => AnyPath().Replace(QuotedPath().Replace(text, "(path)"), "(path)");

    [GeneratedRegex("""(['"])(?:[A-Za-z]:|\\)[\\/].*?\1""")] private static partial Regex QuotedPath();
    [GeneratedRegex("""(?:\b[A-Za-z]:[\\/]|\\\\)[^:'"\r\n]*""")] private static partial Regex AnyPath();
}

/// <summary>
/// Notices when Claude Code or Codex seem to have changed their files, which would otherwise only show as numbers that are too low.
/// </summary>
public static class Health
{
    private static int _skipped, _counted, _uncounted;

    public static int Skipped => _skipped;
    public static int Counted => _counted;
    public static int Uncounted => _uncounted;

    public static void Skip(Exception e)
    {
        Interlocked.Increment(ref _skipped);
        Log.Error("Skipped a chat record", e);
    }

    /// <summary>Notes a record that should say how many tokens a reply used, and whether it did.</summary>
    public static void Reply(bool counted)
    {
        if (counted) Interlocked.Increment(ref _counted);
        else if (Interlocked.Increment(ref _uncounted) == 20) Log.Say("20 replies without a readable token count");
    }

    /// <summary>What the person should know, or null.</summary>
    public static string? Warning => Judge(_skipped, _counted, _uncounted);

    public static string? Judge(int skipped, int counted, int uncounted) =>
        uncounted >= 20 && uncounted > counted ? "Most replies have no token count this version can read, so these totals may be too low. Check for an update."
        : skipped > 0 ? "Some chat records couldn't be read and were skipped, so these totals may be a little low. Details are in errors.log."
        : null;
}
