using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace AgentTracker;

/// <summary>The person's choices from the settings panel. Every change is saved right away.</summary>
public sealed class AppSettings : Vm
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "AgentTracker";
    public static readonly int[] DayChoices = [1, 2, 7];

    private sealed record Saved(bool Flash = false, bool Sound = false, bool CheckUpdates = true, int Days = 2, bool Separate = false, Provider Tab = Provider.Claude);

    private readonly string? _file;
    private Saved _s = new();
    private bool _startup;
    private string _problem = "";

    /// <param name="file">Where to keep the choices, or null to keep nothing (demo).</param>
    public AppSettings(string? file)
    {
        _file = file;
        if (file is null) return;
        try { _s = JsonSerializer.Deserialize<Saved>(File.ReadAllText(file)) ?? _s; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        if (!DayChoices.Contains(_s.Days)) _s = _s with { Days = 2 };
        try { using var k = Registry.CurrentUser.OpenSubKey(RunKey); _startup = string.Equals(k?.GetValue(RunName) as string, Command, StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private static string Command => $"\"{Environment.ProcessPath}\"";

    public bool Flash { get => _s.Flash; set => Change(_s with { Flash = value }); }
    public bool Sound { get => _s.Sound; set => Change(_s with { Sound = value }); }
    public bool CheckUpdates { get => _s.CheckUpdates; set => Change(_s with { CheckUpdates = value }); }
    public int Days { get => _s.Days; set => Change(_s with { Days = value }); }
    /// <summary>Claude and Codex each get a tab, instead of one shared list.</summary>
    public bool Separate { get => _s.Separate; set => Change(_s with { Separate = value }); }
    /// <summary>The tab that was open last.</summary>
    public Provider Tab { get => _s.Tab; set => Change(_s with { Tab = value }); }
    public string Problem { get => _problem; private set => Set(ref _problem, value); }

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
                Set(ref _startup, value);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { Problem = "Windows didn't allow changing what opens at sign-in."; }
        }
    }

    private void Change(Saved s)
    {
        if (s == _s) return;
        _s = s;
        if (_file is null) return;
        try { File.WriteAllText(_file, JsonSerializer.Serialize(s)); Problem = ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Problem = "Couldn't save this setting."; }
    }
}
