using System.Text.Json.Serialization;

namespace AgentTracker;

/// <summary>Reading and writing for this app's own small files, generated when it is built instead of worked out while it runs.</summary>
[JsonSerializable(typeof(WindowSaved))]
[JsonSerializable(typeof(SettingsSaved))]
[JsonSerializable(typeof(ResumeSaved))]
[JsonSerializable(typeof(SessionSaved))]
[JsonSerializable(typeof(Dictionary<string, Mark>))]
internal sealed partial class Json : JsonSerializerContext;

internal sealed record WindowSaved(double Left, double Top, double Width, double Height, bool Pinned);
internal sealed record SettingsSaved(bool Flash = false, bool Sound = false, bool CheckUpdates = true, int Days = 2, bool Separate = false, Provider Tab = Provider.Claude,
    bool Notify = false, bool Tray = true, bool TrayTold = false);
internal sealed record Attempt(string SessionId, DateTime At, bool Ok, int Tries = 0, bool Unsure = false);
internal sealed record ResumeSaved(bool Enabled, Dictionary<string, Attempt> Attempts, Dictionary<string, DateTime>? Waits = null, List<string>? Pending = null);
internal sealed record SessionSaved(bool Enabled, DateTime LastTry, bool Ok);
/// <summary>How far a chat file was read, and what has to be remembered to go on from there.</summary>
internal sealed record Mark(long Offset, string Model = "", bool Exact = false);
