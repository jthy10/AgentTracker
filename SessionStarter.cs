using System.Text.Json;

namespace AgentTracker;

public enum StarterMove { Wait, CheckLimits, Start }

/// <summary>
/// Keeps a 5-hour session running: when none is, it sends one tiny message through the official claude program,
/// so the next reset is already on its way before the person starts working.
/// </summary>
public sealed class SessionStarter
{
    // Reset times are rounded, so a session can end a little under five hours after the message that started it.
    private static readonly TimeSpan AfterStart = TimeSpan.FromHours(4);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TimeToShow = TimeSpan.FromMinutes(3);

    private readonly string _file;
    private readonly Func<CancellationToken, Task<string?>> _send;
    private SessionSaved _s = new(false, default, true);
    private DateTime _checked;

    /// <param name="send">Sends the message; returns what went wrong, or null.</param>
    public SessionStarter(string file, Func<CancellationToken, Task<string?>>? send = null)
    {
        _file = file;
        _send = send ?? Send;
        try { _s = JsonSerializer.Deserialize(File.ReadAllText(file), Json.Default.SessionSaved) ?? _s; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    /// <summary>What went wrong last, in words for the person.</summary>
    public string? Problem { get; private set; }

    public bool Enabled
    {
        get => _s.Enabled;
        set { _s = _s with { Enabled = value }; Problem = null; if (!Save()) Problem = "Couldn't save this setting."; }
    }

    private static LimitView? Session(LimitsView v) => v.Windows.FirstOrDefault(w => w.Label == Limits.SessionLabel);

    // A session with some use but no readable reset time counts as running: better to miss a start than to repeat it.
    private static bool Running(LimitsView v, DateTime now) => Session(v) is { } s && (s.ResetsAt is { } at ? at > now : s.Percent > 0);

    private static bool OtherLimitReached(LimitsView v) => v.Windows.Any(w => w.Label != Limits.SessionLabel && w.Percent >= 98 && w.AppliesTo("claude-haiku"));

    /// <summary>What to do now, given the latest limits reading.</summary>
    public StarterMove Next(LimitsView v, DateTime now)
    {
        if (!_s.Enabled || v.State != LimitState.Ok || v.Windows.Count == 0 && v.AsOf is null) return StarterMove.Wait;
        if (v.NoSession) { Problem = null; return StarterMove.Wait; }
        if (Running(v, now)) { if (_s.Ok) Problem = null; return StarterMove.Wait; }
        var since = now - _s.LastTry;
        if (since < (_s.Ok ? AfterStart : AfterFailure))
        {
            if (_s.Ok && since > TimeToShow && v.AsOf > _s.LastTry + TimeToShow)
                Problem = "Sent a message to start a session, but Claude doesn't show one yet.";
            return StarterMove.Wait;
        }
        // An old reading can't tell whether something else has started a session since.
        if (v.AsOf is not { } at || now - at > Fresh)
        {
            if (now - _checked < Fresh) return StarterMove.Wait;
            _checked = now;
            return StarterMove.CheckLimits;
        }
        // Without the weekly limit in the reading there is no telling whether the message would be paid from credits.
        return v.Windows.All(w => w.Label == Limits.SessionLabel) || OtherLimitReached(v) ? StarterMove.Wait : StarterMove.Start;
    }

    public async Task Start(CancellationToken stop)
    {
        // Written down before sending, so a crash or restart can't lead to message after message.
        _s = _s with { LastTry = DateTime.UtcNow, Ok = true };
        if (!Save()) { _s = _s with { Ok = false }; Problem = "Couldn't save, so no session was started."; return; }
        var error = await _send(stop);
        Problem = error is null ? null : $"Couldn't start a session: {error}";
        if (error is null) return;
        _s = _s with { Ok = false };
        Save();
    }

    /// <summary>A few words beside the switch.</summary>
    public string Describe(LimitsView v, DateTime now) =>
        !_s.Enabled || v.State != LimitState.Ok || v.NoSession ? ""
        : OtherLimitReached(v) ? "weekly limit full"
        : Session(v)?.ResetsAt is { } at && at > now ? "next at " + at.ToLocalTime().ToString("t") : "";

    private bool Save()
    {
        try { Files.Save(_file, JsonSerializer.Serialize(_s, Json.Default.SessionSaved)); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<string?> Send(CancellationToken stop)
    {
        if (ClaudeCli.Find() is not { } exe) return "Claude Code wasn't found.";
        // Claude Code would bill the key instead of using the plan.
        if (ClaudeCli.BilledBy() is { } key) return $"{key} is set, so the message would be billed to an API account.";
        try
        {
            // The smallest message there is: cheapest model, no tools, no project files, nothing saved. About 1,000 tokens.
            var (code, output) = await ClaudeCli.Run(exe, Path.GetTempPath(), stop, "-p", "Reply with OK.", "--model", "haiku",
                "--system-prompt", "Reply with OK.", "--tools", "", "--safe-mode", "--no-session-persistence", "--strict-mcp-config");
            return code == 0 ? null : output.Trim().Split('\n')[0].Trim();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        { return e.Message; }
    }
}
