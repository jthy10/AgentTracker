using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace AgentTracker;

public abstract class Vm : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new(name));
    }

    /// <summary>Updates a bound list in place, so only rows that are really new appear and animate.</summary>
    protected internal static void Sync<TVm, TData>(ObservableCollection<TVm> list, IReadOnlyList<TData> data,
        Func<TVm, TData, bool> same, Func<TData, TVm> make, Action<TVm, TData> update)
    {
        for (int i = 0; i < data.Count; i++)
        {
            int at = -1;
            for (int j = i; j < list.Count; j++) if (same(list[j], data[i])) { at = j; break; }
            if (at < 0) list.Insert(i, make(data[i]));
            else if (at != i) list.Move(at, i);
            update(list[i], data[i]);
        }
        while (list.Count > data.Count) list.RemoveAt(list.Count - 1);
    }

    protected static string Short(TimeSpan t) =>
        t.TotalSeconds < 60 ? $"{(int)t.TotalSeconds}s"
        : t.TotalHours < 1 ? $"{t.Minutes}m {t.Seconds:00}s"
        : $"{(int)t.TotalHours}h {t.Minutes:00}m";

    protected static string Count(long n) => n switch
    {
        < 1000 => n.ToString(),
        < 999_500 => $"{n / 1000.0:0}K",
        < 10_000_000 => (n / 1e6).ToString("0.0", CultureInfo.CurrentCulture) + "M",
        < 1_000_000_000 => $"{n / 1e6:0}M",
        _ => (n / 1e9).ToString("0.0", CultureInfo.CurrentCulture) + "B"
    };

    protected static string Rough(TimeSpan t) =>
        t.TotalSeconds < 60 ? "< 1 min"
        : t.TotalMinutes < 60 ? $"~{Math.Ceiling(t.TotalMinutes)} min"
        : $"~{(int)t.TotalHours}h {t.Minutes:00}m";
}

public sealed class StepVm(string text) : Vm
{
    public string Text { get; } = text;
    private StepStatus _status; private string _time = "", _tokens = ""; private double _fill;
    public StepStatus Status { get => _status; set => Set(ref _status, value); }
    public string Time { get => _time; set => Set(ref _time, value); }
    public string Tokens { get => _tokens; set => Set(ref _tokens, value); }
    public double Fill { get => _fill; set => Set(ref _fill, value); }

    public void Update(StepView v)
    {
        Status = v.Status;
        Fill = v.Fill;
        Time = v.Worked is { } w ? Short(w) : "";
        Tokens = v.Used.Fresh > 0 ? Count(v.Used.Fresh) : "";
    }
}

public sealed class PromptVm(string id) : Vm
{
    public string Id { get; } = id;
    private string _text = "", _percent = "", _eta = "", _worked = "", _activity = "", _stateText = "", _tokens = "", _detail = "", _brief = "";
    private RunState _state; private bool _isOpen, _hasSteps; private bool? _userOpen;

    public string Text { get => _text; set => Set(ref _text, value); }
    public string Percent { get => _percent; set => Set(ref _percent, value); }
    public string Eta { get => _eta; set => Set(ref _eta, value); }
    public string Worked { get => _worked; set => Set(ref _worked, value); }
    public string Activity { get => _activity; set => Set(ref _activity, value); }
    public string StateText { get => _stateText; set => Set(ref _stateText, value); }
    public string Tokens { get => _tokens; set => Set(ref _tokens, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    /// <summary>The one line shown while the prompt is folded.</summary>
    public string Brief { get => _brief; set => Set(ref _brief, value); }
    public RunState State { get => _state; set => Set(ref _state, value); }
    public bool HasSteps { get => _hasSteps; set => Set(ref _hasSteps, value); }
    /// <summary>Running prompts open by themselves until the person chooses otherwise.</summary>
    public bool IsOpen { get => _isOpen; set { _userOpen = value; Set(ref _isOpen, value); } }
    public ObservableCollection<StepVm> Steps { get; } = [];

    public void Update(PromptView v, long context = 0)
    {
        Text = v.Text; State = v.State;
        HasSteps = v.Steps.Count > 0;
        Percent = v.Percent is { } p ? $"{(int)p}%" : "–";
        Eta = v.State switch
        {
            RunState.Working => v.Eta is { } e ? Rough(e) : "No plan yet",
            RunState.NeedsYou => "Waiting for you",
            RunState.Limited => v.Status ?? "Limit reached",
            RunState.Stopped => "Unfinished",
            _ => "Done"
        };
        StateText = v.State == RunState.Working ? "time left" : "status";
        Worked = Short(v.Worked);
        Activity = v.Activity ?? "";
        Tokens = Count(v.Used.Fresh);
        var start = v.Start.Date == DateTime.Today ? v.Start.ToString("t") : v.Start.ToString("ddd h:mm tt");
        Detail = $"Started {start}. {Count(v.Used.Input)} in, {Count(v.Used.Output)} out, {Count(v.Used.Cached)} cached"
            + (context > 0 ? $", {Count(context)} in context" : "");
        Brief = (v.State is RunState.Done || v.Percent is null ? "" : $"{Percent}, ") + $"{Worked} worked, {Tokens} tokens";
        Set(ref _isOpen, _userOpen ?? v.State is RunState.Working or RunState.NeedsYou or RunState.Limited, nameof(IsOpen));
        Sync(Steps, v.Steps, (a, b) => a.Text == b.Text, b => new StepVm(b.Text), (a, b) => a.Update(b));
    }
}

public sealed class ChatVm(string id) : Vm
{
    private string _provider = "";
    /// <summary>Who runs this chat, where the list mixes them.</summary>
    public string Provider { get => _provider; set => Set(ref _provider, value); }
    public string Id { get; } = id;
    private string _title = "", _model = "", _project = "", _section = "", _earlierLabel = ""; private bool _showEarlier;
    private RunState _state;
    public string Title { get => _title; set => Set(ref _title, value); }
    public string Project { get => _project; set => Set(ref _project, value); }
    public string Model { get => _model; set => Set(ref _model, value); }
    public string Section { get => _section; set => Set(ref _section, value); }
    public string EarlierLabel { get => _earlierLabel; set => Set(ref _earlierLabel, value); }
    public bool ShowEarlier { get => _showEarlier; set => Set(ref _showEarlier, value); }
    public RunState State { get => _state; set => Set(ref _state, value); }
    public ObservableCollection<PromptVm> Latest { get; } = [];
    public ObservableCollection<PromptVm> Earlier { get; } = [];

    public void Update(ChatView v)
    {
        Title = v.Title; Project = v.Project; Model = ModelName(v.Model); State = v.State;
        // When a new prompt arrives, the old one keeps its row and moves down.
        if (Latest.Count > 0 && Latest[0].Id != v.Prompts[0].Id) { Earlier.Insert(0, Latest[0]); Latest.Clear(); }
        Sync(Latest, [v.Prompts[0]], (a, b) => a.Id == b.Id, b => new PromptVm(b.Id), (a, b) => a.Update(b, v.Context));
        Sync(Earlier, [.. v.Prompts.Skip(1)], (a, b) => a.Id == b.Id, b => new PromptVm(b.Id), (a, b) => a.Update(b));
        EarlierLabel = Earlier.Count switch { 0 => "", 1 => "1 earlier prompt", var n => $"{n} earlier prompts" };
    }

    /// <summary>claude-opus-5-6 becomes Opus 5.6.</summary>
    public static string ModelName(string? id)
    {
        if (id is null) return "";
        if (id.StartsWith("gpt-")) return "GPT-" + string.Join(" ", id[4..].Split('-').Select(w => w.Length == 0 ? w : char.ToUpper(w[0]) + w[1..]));
        var m = Regex.Match(id, @"^claude-([a-z]+)-(\d+)(?:-(\d{1,2}))?(?!\d)");
        return !m.Success ? id : char.ToUpper(m.Groups[1].Value[0]) + m.Groups[1].Value[1..] + " " + m.Groups[2].Value
            + (m.Groups[3].Success ? "." + m.Groups[3].Value : "");
    }
}

public sealed class LimitVm(string label) : Vm
{
    public string Label { get; } = label;
    private string _percent = "", _resets = ""; private double _fill; private bool _high;
    public string Percent { get => _percent; set => Set(ref _percent, value); }
    public string Resets { get => _resets; set => Set(ref _resets, value); }
    public double Fill { get => _fill; set => Set(ref _fill, value); }
    public bool High { get => _high; set => Set(ref _high, value); }

    public void Update(LimitView v)
    {
        Percent = $"{v.Percent:0}%"; Fill = Math.Clamp(v.Percent / 100, 0, 1); High = v.Percent >= 80;
        Resets = v.ResetsAt is not { } at ? "" : "resets in " + ((at - DateTime.UtcNow) switch
        {
            { TotalDays: >= 1 } t => $"{t.Days}d {t.Hours}h",
            { TotalHours: >= 1 } t => $"{t.Hours}h {t.Minutes:00}m",
            var t => $"{Math.Max(1, (int)t.TotalMinutes)}m"
        });
    }
}

/// <summary>One line of the token table.</summary>
public sealed record UsageRow(string Name, string Input, string Output, string Cached, bool Strong = false);
public sealed record UsageCard(string Name, string Total, string Since, IReadOnlyList<UsageRow> Periods, IReadOnlyList<UsageRow> Models);

public sealed class MainVm : Vm
{
    private Snapshot? _chats; private LimitsView? _claudeLimits, _codexLimits; private IReadOnlyList<ProviderUsage>? _used;
    private string _lifetime = "", _claudeTab = "Claude", _codexTab = "Codex", _usageNote = ""; private bool _showClaude = true, _separate;
    private IReadOnlyList<UsageCard> _usageCards = [];
    public string Lifetime { get => _lifetime; set => Set(ref _lifetime, value); }
    public string ClaudeTab { get => _claudeTab; set => Set(ref _claudeTab, value); }
    public string CodexTab { get => _codexTab; set => Set(ref _codexTab, value); }
    public string UsageNote { get => _usageNote; set => Set(ref _usageNote, value); }
    /// <summary>Off on the Codex tab, which hides what only works with Claude Code.</summary>
    public bool ShowClaude { get => _showClaude; set => Set(ref _showClaude, value); }
    public bool Separate { get => _separate; set => Set(ref _separate, value); }
    public IReadOnlyList<UsageCard> UsageCards { get => _usageCards; set => Set(ref _usageCards, value); }

    private bool Shows(Provider p) => !Settings.Separate || Settings.Tab == p;

    /// <summary>Draws everything again after the person switched tabs or joined the lists.</summary>
    public void Arrange()
    {
        Separate = Settings.Separate;
        ShowClaude = Shows(Provider.Claude);
        ShowLimits();
        if (_chats != null) Update(_chats);
        ShowUsage();
    }

    public void Update(IReadOnlyList<ProviderUsage> used, string? problem) { _used = used; UsageNote = problem ?? ""; ShowUsage(); }

    private void ShowUsage()
    {
        if (_used is null) { Today = "Counting your tokens…"; Lifetime = ""; UsageNote = "Reading every chat on this PC. The first time can take a minute."; return; }
        var shown = _used.Where(u => Shows(u.Provider)).ToList();
        var today = shown.Aggregate(default(Tokens), (s, u) => s + u.Today);
        var ever = shown.Aggregate(default(Tokens), (s, u) => s + u.Lifetime);
        Today = $"Today {Count(today.Fresh)} tokens, plus {Count(today.Cached)} cached";
        Lifetime = $"Lifetime {Count(ever.Fresh)} tokens, plus {Count(ever.Cached)} cached";
        UsageCards = [.. shown.Select(u => new UsageCard(u.Provider.ToString(), Count(u.Lifetime.Fresh) + " tokens",
            $"since {u.Since:MMM d, yyyy}, plus {Count(u.Lifetime.Cached)} read from cache",
            [Row("Today", u.Today), Row("Last 7 days", u.Week), Row("Last 30 days", u.Month), Row("Lifetime", u.Lifetime, true)],
            [.. u.Models.Select(m => Row(m.Model == "" ? "Unknown model" : ChatVm.ModelName(m.Model), m.Used))]))];
        if (shown.Count == 0) UsageNote = "No token use found yet.";

        static UsageRow Row(string name, Tokens t, bool strong = false) => new(name, Count(t.Input), Count(t.Output), Count(t.Cached), strong);
    }

    private string _summary = "Reading your chats…", _empty = "", _today = "", _limitNote = "", _resumeNote = "", _sessionNote = ""; private bool _canSignIn, _autoResume, _keepSession;
    public string Summary { get => _summary; set => Set(ref _summary, value); }
    public string Empty { get => _empty; set => Set(ref _empty, value); }
    public string Today { get => _today; set => Set(ref _today, value); }
    public string LimitNote { get => _limitNote; set => Set(ref _limitNote, value); }
    public bool CanSignIn { get => _canSignIn; set => Set(ref _canSignIn, value); }
    public string ResumeNote { get => _resumeNote; set => Set(ref _resumeNote, value); }
    public bool AutoResume { get => _autoResume; set => Set(ref _autoResume, value); }
    public bool KeepSession { get => _keepSession; set => Set(ref _keepSession, value); }
    public string SessionNote { get => _sessionNote; set => Set(ref _sessionNote, value); }
    private string _updateLabel = "Check for updates", _updateNote = ""; private bool _updateReady;
    public string UpdateLabel { get => _updateLabel; set => Set(ref _updateLabel, value); }
    public string UpdateNote { get => _updateNote; set => Set(ref _updateNote, value); }
    public bool UpdateReady { get => _updateReady; set => Set(ref _updateReady, value); }
    private string _claudeAccount = "", _codexAccount = "";
    public string ClaudeAccount { get => _claudeAccount; set => Set(ref _claudeAccount, value); }
    public string CodexAccount { get => _codexAccount; set => Set(ref _codexAccount, value); }
    private string _accountNote = "", _logOutLabel = "Log out";
    public string AccountNote { get => _accountNote; set => Set(ref _accountNote, value); }
    private string _codexLogOutLabel = "Log out";
    public string CodexLogOutLabel { get => _codexLogOutLabel; set => Set(ref _codexLogOutLabel, value); }
    public string LogOutLabel { get => _logOutLabel; set => Set(ref _logOutLabel, value); }
    public required AppSettings Settings { get; init; }
    public string Version { get; } = $"Version {Updater.Current}";
    public ObservableCollection<LimitVm> Limits { get; } = [];
    public ObservableCollection<LimitVm> CodexLimits { get; } = [];
    private string _codexNote = "";
    public string CodexNote { get => _codexNote; set => Set(ref _codexNote, value); }
    public ObservableCollection<ChatVm> Chats { get; } = [];

    public void Update(LimitsView v) { _claudeLimits = v; ShowLimits(); }

    private void ShowLimits()
    {
        // Codex notes its limits in its chats, so they are only as fresh as its last reply.
        var codex = Shows(Provider.Codex) && _codexLimits is { } c ? [.. c.Windows.Where(w => w.ResetsAt > DateTime.UtcNow)] : new List<LimitView>();
        bool both = !Settings.Separate && codex.Count > 0;
        Show(CodexLimits, [.. codex.Select(w => both ? w with { Label = "Codex " + Lower(w.Label) } : w)]);
        CodexNote = codex.Count > 0 && DateTime.UtcNow - _codexLimits!.AsOf > TimeSpan.FromMinutes(15)
            ? $"Codex limits as of its last reply, {_codexLimits.AsOf!.Value.ToLocalTime():g}"
            : codex.Count == 0 && Settings.Separate && Settings.Tab == Provider.Codex ? "Codex shows its limits after its next reply." : "";

        if (_claudeLimits is not { } v) return;
        Show(Limits, !Shows(Provider.Claude) ? [] : [.. v.Windows.Select(w => both ? w with { Label = "Claude " + Lower(w.Label) } : w)]);

        static string Lower(string s) => char.ToLower(s[0]) + s[1..];
        static void Show(ObservableCollection<LimitVm> list, IReadOnlyList<LimitView> data) =>
            Sync(list, data, (a, b) => a.Label == b.Label, b => new LimitVm(b.Label), (a, b) => a.Update(b));

        CanSignIn = v.State == LimitState.SignInNeeded;
        ClaudeAccount = v.State switch { LimitState.Ok => "Signed in", LimitState.SignInNeeded => "Not signed in", _ => "" };
        bool stale = v.AsOf is { } at && DateTime.UtcNow - at > TimeSpan.FromMinutes(15);
        LimitNote = v switch
        {
            { State: LimitState.SignInNeeded } => "Sign in to Claude Code once to show your usage limits.",
            { Windows.Count: 0, State: LimitState.Checking } => "Checking your usage limits…",
            { Windows.Count: 0 } => "Usage limits aren't available right now.",
            _ when stale => $"Limits as of {v.AsOf!.Value.ToLocalTime():g}",
            _ => ""
        };
    }

    public void Update(Snapshot snapshot)
    {
        _chats = snapshot;
        _codexLimits = snapshot.CodexLimits;
        ShowLimits();
        var all = snapshot.Chats;
        List<ChatView> data = [.. all.Where(c => Shows(c.Provider))];
        bool mixed = !Settings.Separate && all.Any(c => c.Provider == Provider.Codex);
        Sync(Chats, data, (a, b) => a.Id == b.Id, b => new ChatVm(b.Id), (a, b) => { a.Update(b); a.Provider = mixed ? b.Provider.ToString() : ""; });
        ClaudeTab = Tab(Provider.Claude); CodexTab = Tab(Provider.Codex);
        string Tab(Provider p)
        {
            int busy = all.Count(c => c.Provider == p && c.State == RunState.Working), asks = all.Count(c => c.Provider == p && c.State == RunState.NeedsYou);
            return p + (busy > 0 ? $"  {busy} working" : asks > 0 ? $"  {asks} waiting" : "");
        }
        string last = "";
        foreach (var c in Chats)
        {
            var s = c.State switch { RunState.Working => "Working now", RunState.NeedsYou => "Needs you", RunState.Limited => "Stopped by a usage limit", _ => "Recent" };
            c.Section = s == last ? "" : s;
            last = s;
        }
        int working = all.Count(c => c.State == RunState.Working), needs = all.Count(c => c.State == RunState.NeedsYou),
            limited = all.Count(c => c.State == RunState.Limited);
        Summary = (working == 0 ? "Nothing running" : $"{working} working") + (needs == 0 ? "" : $", {needs} waiting for you") + (limited == 0 ? "" : $", {limited} at limit");
        Empty = data.Count == 0 ? $"No recent {(!Settings.Separate ? "Claude Code or Codex" : Settings.Tab == Provider.Codex ? "Codex" : "Claude Code")} chats. Start one and it shows up here." : "";
    }
}
