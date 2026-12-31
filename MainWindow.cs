using System.Text.Json;

namespace AgentTracker;

/// <summary>What the window does: follows the chats, limits and updates, and carries out what the person clicks.</summary>
public sealed partial class MainWindow : IActions
{
    private static readonly string Folder = AppContext.BaseDirectory;
    private static readonly string PlaceFile = Path.Combine(Folder, "window.json");

    private readonly AppSettings _settings;
    private readonly Notes _notes = new();
    private readonly View _view;
    private readonly Dictionary<string, RunState> _before = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly string? _shot;
    private readonly bool _demo;
    private readonly Limits _limits = new();
    private readonly AutoResume _resume = new(Path.Combine(Folder, "resume.json"));
    private readonly SessionStarter _starter = new(Path.Combine(Folder, "session.json"));
    private Update? _update;
    private bool _launching;
    private volatile IReadOnlyList<LimitStop> _stops = [];
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _follower;
    // Set while the person waits for a refresh, and completed by whoever did that part of it.
    private TaskCompletionSource? _chatsAsked, _limitsAsked;
    private readonly SemaphoreSlim _askLimits = new(0);

    public MainWindow(string? shot, string[] options, string name = "AgentTracker")
    {
        (_shot, _demo, _name) = (shot, options.Contains("--demo"), name);
        _settings = new(_demo ? null : Path.Combine(Folder, "settings.json"));
        if (_demo) (_settings.Separate, _settings.Tab) = (options.Contains("--separate"), options.Contains("--codex") ? Provider.Codex : Provider.Claude);
        _view = new(this, _settings, _notes)
        {
            Settings = options.Contains("--settings"), Usage = options.Contains("--usage"), ShowAll = options.Contains("--earlier"),
            Resume = _resume.Enabled, Session = _starter.Enabled
        };
    }

    /// <summary>Starts everything that runs beside the window.</summary>
    private void Start()
    {
        if (_demo)
        {
            (_view.ClaudeLimits, _view.Used, _notes.CodexAccount) = (Demo.Limits, Demo.Used, _view.Settings ? "Signed in" : "");
            Seen(Demo.Chats);
            return;
        }
        _follower = new Thread(Follow) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Chats" };
        _follower.Start();
        _ = FollowLimits();
        _ = FollowUpdates();
    }

    /// <summary>Reads the chats and counts tokens, all on one quiet thread.</summary>
    private void Follow()
    {
        var tracker = new Tracker(_resume);
        UsageLedger? ledger = null;
        Snapshot? shown = null;
        IReadOnlyList<ProviderUsage>? counted = null;
        string? problem = null;
        DateTime nextCount = default, lastChange = DateTime.UtcNow;
        bool settled = false;
        TaskCompletionSource? asked = null;
        long cleaned = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                if (Interlocked.Exchange(ref _chatsAsked, null) is { } now)
                {
                    asked = now;
                    tracker.LookAgain();
                    nextCount = default;
                }
                try
                {
                    tracker.Days = _settings.Days;
                    var seen = tracker.Poll();
                    if (tracker.Busy) { _limits.Busy = true; lastChange = DateTime.UtcNow; }
                    if (seen != shown)
                    {
                        shown = seen;
                        lastChange = DateTime.UtcNow;
                        _stops = seen.Stops;
                        _resume.Remember(seen.Stops, tracker.Unread, DateTime.UtcNow);
                        Post(() => { Seen(seen); Alert(seen.Chats); });
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { CantRead(); }
                catch (Exception e) when (e is not OperationCanceledException) { Log.Error("Reading the chats", e); CantRead(); }

                void CantRead() { shown = null; Post(() => { _notes.Summary = "Can't read chats, retrying"; Redraw(); }); }

                bool quiet = DateTime.UtcNow - lastChange > TimeSpan.FromSeconds(30);
                try
                {
                    ledger ??= new(Folder);
                    if (DateTime.UtcNow >= nextCount)
                    {
                        // The very first count reads every chat there is, in slices so the list above stays current.
                        if (ledger.Refresh(TimeSpan.FromMilliseconds(700), _stop.Token) is not { } used) continue;
                        nextCount = DateTime.UtcNow.AddSeconds(quiet ? 60 : 10);
                        counted = Tell(used, counted);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { nextCount = DateTime.UtcNow.AddSeconds(5); Tell(counted, counted); }   // a folder went away meanwhile, or the count can't be read; look again
                catch (Exception e) when (e is not OperationCanceledException) { nextCount = DateTime.UtcNow.AddMinutes(1); Log.Error("Counting tokens", e); }

                IReadOnlyList<ProviderUsage>? Tell(IReadOnlyList<ProviderUsage>? used, IReadOnlyList<ProviderUsage>? before)
                {
                    var said = ledger?.Problem ?? Health.Warning;
                    if (used == before && said == problem) return used;
                    problem = said;
                    Post(() => { (_view.Used, _notes.Usage) = (used, said); Redraw(); });
                    return used;
                }

                asked?.TrySetResult();
                asked = null;

                if (!settled)
                {
                    // The first read is by far the biggest. Hand its memory back, and from here on run at low power.
                    settled = true;
                    tracker.Trim();
                    ledger?.Trim();
                    GC.Collect(2, GCCollectionMode.Aggressive, true, true);
                    SaveEnergy();
                }
                // Left alone, .NET lets tens of megabytes of garbage pile up before it cleans.
                if (GC.GetTotalAllocatedBytes() is var made && made - cleaned > 1_500_000) { GC.Collect(2, GCCollectionMode.Forced, true); cleaned = made; }
                _wake.WaitOne(quiet ? 2000 : 1000);
            }
        }
        catch (OperationCanceledException) { }
        ledger?.Save();
    }

    /// <summary>Reads the chats, token counts and limits now instead of at their next turn.</summary>
    public async void Refresh()
    {
        if (_demo || _notes.Refreshing) return;
        _notes.Refreshing = true;
        Redraw();
        TaskCompletionSource chats = new(TaskCreationOptions.RunContinuationsAsynchronously), limits = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _chatsAsked, chats);
        _wake.Set();
        _limitsAsked = limits;
        _limits.AskSoon();
        _askLimits.Release();
        await Task.WhenAll(chats.Task, limits.Task, _view.Settings ? CheckCodexAccount() : Task.CompletedTask);
        _notes.Refreshing = false;
        Redraw();
    }

    private void Seen(Snapshot seen)
    {
        _view.Chats = seen;
        int Of(RunState s) => seen.Chats.Count(c => c.State == s);
        int working = Of(RunState.Working), needs = Of(RunState.NeedsYou), limited = Of(RunState.Limited);
        _notes.Summary = (working == 0 ? "Nothing running" : $"{working} working") + (needs == 0 ? "" : $", {needs} waiting") + (limited == 0 ? "" : $", {limited} at limit");
        Redraw();
    }

    private string? _limitsProblem;

    /// <summary>Keeps the limits, resumes and session starts going, whatever goes wrong in one round.</summary>
    private async Task FollowLimits()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { await LimitsRound(); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                Log.Error("Checking limits", e);
                _limitsProblem = "Something went wrong while checking your limits. Trying again shortly.";
                ShowProblems();
                try { await Task.Delay(30000, _stop.Token); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task LimitsRound()
    {
        var asked = _limitsAsked;
        _limitsAsked = null;
        try
        {
            var limits = await Task.Run(() => _limits.Refresh(_stop.Token), _stop.Token);
            _view.ClaudeLimits = limits;
            if (asked != null || limits.State != LimitState.Unavailable) _notes.LimitFailed = limits.State == LimitState.Unavailable ? limits.AsOf : null;
            asked?.TrySetResult();
            _limitsProblem = null;
            if (limits.State != LimitState.SignInNeeded) _notes.Limit = null;
            if (_shot is null)
            {
                var move = _starter.Next(limits, DateTime.UtcNow);
                if (move == StarterMove.Start) await Launching(() => _starter.Start(_stop.Token));
                if (move != StarterMove.Wait) _limits.AskSoon();   // to see the limits as they are now
            }
            ShowProblems();
            if (_shot is null && _resume.Due(_stops, DateTime.UtcNow) is { } due)
            {
                var reset = _resume.ResetsAt(due);
                if (_resume.Ready(limits, due, DateTime.UtcNow))
                {
                    await Launching(() => _resume.Resume(due, _stop.Token));
                    await Task.Delay(15000, _stop.Token);   // one at a time, so several chats don't all start at once
                }
                else if (limits.State == LimitState.SignInNeeded) { _notes.Resume = "Sign in above so your chats can continue."; Redraw(); }
                else if (!(limits.AsOf > reset)) { _limits.AskSoon(); if (await _askLimits.WaitAsync(25000, _stop.Token)) return; }
            }
            if (_resume.Problem != null) ShowProblems();
            await _askLimits.WaitAsync(5000, _stop.Token);
        }
        finally { asked?.TrySetResult(); }   // the refresh button must not wait forever
    }

    /// <summary>Marks the moments when closing would cut off a chat that is just being started.</summary>
    private async Task Launching(Func<Task> start)
    {
        _launching = true;
        try { await Task.Run(start, _stop.Token); }
        finally { _launching = false; }
    }

    private async Task FollowUpdates()
    {
        if (_shot != null) return;
        try
        {
            _ = Task.Delay(30000, _stop.Token).ContinueWith(_ => { if (Environment.ProcessPath is { } exe) Updater.CleanUp(exe); }, TaskContinuationOptions.OnlyOnRanToCompletion);
            while (true)
            {
                if (_settings.CheckUpdates && !_notes.UpdateBusy) await CheckForUpdate(false);
                await Task.Delay(TimeSpan.FromHours(6), _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task CheckForUpdate(bool asked)
    {
        try
        {
            _update = await Updater.Check(_stop.Token);
            _notes.UpdateReady = _update != null;
            _notes.UpdateLabel = _update is null ? "Check for updates" : $"Update to {_update.Version}";
            _notes.Update = _update != null ? "Update available" : asked ? "You have the latest version" : "";
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or OperationCanceledException)
        { if (asked) _notes.Update = "Couldn't reach GitHub. Try again later."; }
        Redraw();
    }

    public async void Update()
    {
        if (_demo || _notes.UpdateBusy) return;
        _notes.UpdateBusy = true;
        try
        {
            if (_update is not { } update) { Say("Checking…"); await CheckForUpdate(true); return; }
            var exe = Environment.ProcessPath!;
            Say("Downloading…");
            await Updater.Install(update, exe, new Progress<int>(p => { if (_notes.UpdateBusy) Say($"Downloading… {p}%"); }), _stop.Token);
            while (_launching) await Task.Delay(200, _stop.Token);
            SavePlace();   // the new window opens where this one is
            Updater.Restart(exe);
            Exit();
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            if (_stop.IsCancellationRequested) return;
            await Task.Delay(100);   // lets the last progress report pass
            Say($"Couldn't update: {x.Message} You can download it from {Updater.Page}");
        }
        finally { _notes.UpdateBusy = false; Redraw(); }

        void Say(string text) { if (_notes.Update != text) { _notes.Update = text; Redraw(); } }
    }

    private void ShowProblems()
    {
        _notes.Resume = string.Join("\n", new[] { _limitsProblem, _resume.Problem, _starter.Problem }.Where(p => p != null));
        _notes.Session = _starter.Describe(_view.ClaudeLimits, DateTime.UtcNow);
        Redraw();
    }

    public void SetResume(bool on)
    {
        _view.Resume = on;
        if (!_demo) { _resume.Enabled = on; ShowProblems(); }
        Redraw();
    }

    public void SetSession(bool on)
    {
        _view.Session = on;
        if (!_demo) { _starter.Enabled = on; ShowProblems(); }
        Redraw();
    }

    public async void SignIn(Provider who)
    {
        if (_demo) return;
        if (who == Provider.Claude)
        {
            if (!await SignIn(who, Limits.OpenSignIn)) _notes.Limit = _notes.Account = "Couldn't open the sign-in. Run \"claude auth login\" in a terminal.";
            _limits.AskSoon();
        }
        else
        {
            if (!await SignIn(who, CodexCli.OpenSignIn)) _notes.Account = "Couldn't open the sign-in. Install Codex, or run \"codex login\" in a terminal.";
            await CheckCodexAccount();
        }
        Redraw();
    }

    private readonly HashSet<Provider> _signingIn = [];

    /// <summary>Opens the official sign-in and waits until its window closes. False when it couldn't be opened.</summary>
    private async Task<bool> SignIn(Provider who, Func<System.Diagnostics.Process?> open)
    {
        if (!_signingIn.Add(who)) { _notes.Account = $"The {who} sign-in window is already open."; return true; }
        try
        {
            CancelLogOut();
            using var window = await Task.Run(open);
            if (window is null) return false;
            var note = _notes.Account = $"Finish signing in to {who} in your browser. Close the sign-in window to cancel.";
            Redraw();
            await window.WaitForExitAsync(_stop.Token);
            if (_notes.Account == note) _notes.Account = "";
            return true;
        }
        catch (OperationCanceledException) { return true; }
        finally { _signingIn.Remove(who); }
    }

    private async Task CheckCodexAccount()
    {
        var on = await Task.Run(() => CodexCli.SignedIn(_stop.Token));
        _notes.CodexAccount = on switch { true => "Signed in", false => "Not signed in", _ => "" };
        Redraw();
    }

    /// <summary>Gets the person's attention when a chat stops working, if they asked for that.</summary>
    private void Alert(IReadOnlyList<ChatView> chats)
    {
        var stopped = chats.Where(c => c.State is RunState.Done or RunState.NeedsYou or RunState.Limited
            && _before.TryGetValue(c.Id, out var was) && was == RunState.Working).ToList();
        _before.Clear();
        foreach (var c in chats) _before[c.Id] = c.State;
        if (stopped.Count == 0 || _shot != null) return;
        if (_settings.Notify)
        {
            var c = stopped[0];
            Notify(c.Title, c.State switch { RunState.NeedsYou => "Needs you", RunState.Limited => "Hit a usage limit", _ => "Finished" }
                + (stopped.Count > 1 ? $". {stopped.Count - 1} more stopped too." : ""));
        }
        if (_settings.Sound) Native.MessageBeep(0x40);
        if (_settings.Flash && Native.GetForegroundWindow() != _window) Native.FlashWindow(_window, 1);
    }

    /// <summary>Closes once the chat that is being started no longer needs this app.</summary>
    private async void CloseSoon()
    {
        while (_launching) await Task.Delay(200);
        Exit();
    }

    public async void ToggleSettings()
    {
        _view.Settings = !_view.Settings;
        _view.Usage = false;
        ToTop();
        CancelLogOut();
        _notes.Account = "";
        Redraw();
        if (!_view.Settings) return;
        if (_demo) { _notes.CodexAccount = "Signed in"; Redraw(); } else await CheckCodexAccount();
    }

    public void ToggleUsage()
    {
        _view.Usage = !_view.Usage;
        _view.Settings = false;
        ToTop();
        Redraw();
    }

    public void SetSeparate(bool on) { _settings.Separate = on; Redraw(); }
    public void PickTab(Provider p) { _settings.Tab = p; ToTop(); Redraw(); }
    public void CancelLogOut()
    {
        if (_notes.ClaudeAsks || _notes.CodexAsks) _notes.Account = "";
        _notes.ClaudeAsks = _notes.CodexAsks = false;
        Redraw();
    }

    /// <summary>Asks first; <see cref="ConfirmLogOut"/> does it.</summary>
    public void LogOut(Provider who)
    {
        if (_demo) return;
        bool claude = who == Provider.Claude;
        CancelLogOut();   // only one question at a time
        if (claude) _notes.ClaudeAsks = true; else _notes.CodexAsks = true;
        _notes.Account = claude ? "Log out of Claude Code on this PC? Chats running in a terminal or editor may stop until you sign in again."
            : "Log out of Codex on this PC? Its app, editor extension and terminal share this sign-in, so running chats may stop.";
        Redraw();
        // Someone using the keyboard goes on from the question, on the safe answer.
        if (_view.Focus == "out" + who && _view.Hits.Find(h => h.Id == "cancel" + who) is { } cancel) FocusOn(cancel);
    }

    public async void ConfirmLogOut(Provider who)
    {
        bool claude = who == Provider.Claude;
        if (_demo || !(claude ? _notes.ClaudeAsks : _notes.CodexAsks)) return;
        CancelLogOut();
        if (claude && _launching) { _notes.Account = "A chat is just being started. Try again in a moment."; Redraw(); return; }
        if (claude) _notes.ClaudeBusy = true; else _notes.CodexBusy = true;
        _notes.Account = "Logging out…";
        Redraw();
        try
        {
            var error = await Task.Run(() => claude ? _limits.SignOut(_stop.Token) : CodexCli.SignOut(_stop.Token));
            _notes.Account = error is null ? claude ? "Logged out of Claude Code." : "Logged out of Codex." : $"Couldn't log out: {error}";
            if (!claude) await CheckCodexAccount();
            else if (error is null) _view.ClaudeLimits = new(LimitState.SignInNeeded, null, []);
        }
        finally { _notes.ClaudeBusy = _notes.CodexBusy = false; Redraw(); }
    }
}
