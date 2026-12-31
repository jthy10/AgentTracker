using System.Text.Json;
using Microsoft.Win32;

namespace AgentTracker;

/// <summary>The person's choices from the settings panel. Every change is saved right away.</summary>
public sealed class AppSettings
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "AgentTracker";
    public static readonly int[] DayChoices = [1, 2, 7];

    private readonly string? _file;
    private SettingsSaved _s = new();
    private bool _startup;

    /// <param name="file">Where to keep the choices, or null to keep nothing (demo).</param>
    public AppSettings(string? file)
    {
        _file = file;
        if (file is null) return;
        try { _s = JsonSerializer.Deserialize(File.ReadAllText(file), Json.Default.SettingsSaved) ?? _s; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        if (!DayChoices.Contains(_s.Days)) _s = _s with { Days = 2 };
        try { using var k = Registry.CurrentUser.OpenSubKey(RunKey); _startup = string.Equals(k?.GetValue(RunName) as string, Command, StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private static string Command => $"\"{Environment.ProcessPath}\"";

    public bool Flash { get => _s.Flash; set => Change(_s with { Flash = value }); }
    public bool Sound { get => _s.Sound; set => Change(_s with { Sound = value }); }
    public bool Notify { get => _s.Notify; set => Change(_s with { Notify = value }); }
    /// <summary>Closing the window only hides it while something is set to happen by itself.</summary>
    public bool Tray { get => _s.Tray; set => Change(_s with { Tray = value }); }
    /// <summary>The person has been told where the window went.</summary>
    public bool TrayTold { get => _s.TrayTold; set => Change(_s with { TrayTold = value }); }
    public bool CheckUpdates { get => _s.CheckUpdates; set => Change(_s with { CheckUpdates = value }); }
    public int Days { get => _s.Days; set => Change(_s with { Days = value }); }
    /// <summary>Claude and Codex each get a tab, instead of one shared list.</summary>
    public bool Separate { get => _s.Separate; set => Change(_s with { Separate = value }); }
    /// <summary>The tab that was open last.</summary>
    public Provider Tab { get => _s.Tab; set => Change(_s with { Tab = value }); }
    public string Problem { get; private set; } = "";

    /// <summary>Whether Windows opens this program at sign-in. Windows keeps this one, not the settings file.</summary>
    public bool Startup
    {
        get => _startup;
        set
        {
            if (_file is null) return;
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey(RunKey);
                if (value) k.SetValue(RunName, Command); else k.DeleteValue(RunName, false);
                Problem = "";
                _startup = value;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { Problem = "Windows didn't allow changing what opens at sign-in."; }
        }
    }

    private void Change(SettingsSaved s)
    {
        if (s == _s) return;
        _s = s;
        if (_file is null) return;
        try { Files.Save(_file, JsonSerializer.Serialize(s, Json.Default.SettingsSaved)); Problem = ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Problem = "Couldn't save this setting."; }
    }
}
