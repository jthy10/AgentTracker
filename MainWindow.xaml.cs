using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace AgentTracker;

public partial class MainWindow : Window
{
    private sealed record Saved(double Left, double Top, double Width, double Height, bool Pinned);
    private static readonly string SettingsFile = Path.Combine(AppContext.BaseDirectory, "window.json");

    private readonly MainVm _vm;
    private readonly AppSettings _settings;
    private readonly Dictionary<string, RunState> _before = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly string? _shot;
    private readonly bool _shotEarlier, _demo;
    private readonly Limits _limits = new();
    private readonly AutoResume _resume = new(Path.Combine(AppContext.BaseDirectory, "resume.json"));
    private readonly SessionStarter _starter = new(Path.Combine(AppContext.BaseDirectory, "session.json"));
    private LimitsView _latest = new(LimitState.Checking, null, []);
    private Update? _update;
    private bool _launching;
    private readonly TaskCompletionSource _counted = new();
    private volatile IReadOnlyList<LimitStop> _stops = [];

    public MainWindow() : this(null, []) { }

    public MainWindow(string? shot, string[] options)
    {
        InitializeComponent();
        _shot = shot;
        (_shotEarlier, _demo) = (options.Contains("--earlier"), options.Contains("--demo"));
        _settings = new(_demo ? null : Path.Combine(AppContext.BaseDirectory, "settings.json"));
        DataContext = _vm = new() { Settings = _settings };
        foreach (var r in DayChoices.Children.OfType<RadioButton>()) r.IsChecked = (string)r.Tag == _settings.Days.ToString();
        if (_demo) (_settings.Separate, _settings.Tab) = (options.Contains("--separate"), options.Contains("--codex") ? Provider.Codex : Provider.Claude);
        (_settings.Separate ? TabbedChoice : TogetherChoice).IsChecked = true;
        (_settings.Tab == Provider.Codex ? CodexTabButton : ClaudeTabButton).IsChecked = true;
        _vm.Arrange();
        ShowPanel();
        Gear.IsChecked = options.Contains("--settings");
        UsageOpen.IsChecked = options.Contains("--usage");
        _vm.AutoResume = _resume.Enabled;
        _vm.KeepSession = _starter.Enabled;
        _vm.PropertyChanged += (_, e) =>
        {
            if (_demo) return;
            if (e.PropertyName == nameof(MainVm.AutoResume)) { _resume.Enabled = _vm.AutoResume; ShowProblems(); }
            if (e.PropertyName == nameof(MainVm.KeepSession)) { _starter.Enabled = _vm.KeepSession; ShowProblems(); }
        };
        _vm.Update(_latest);
        if (_shot is null) Restore();
        else { ShowActivated = false; ShowInTaskbar = false; WindowStartupLocation = WindowStartupLocation.Manual; Left = -4000; Height = 2600; }
        Loaded += async (_, _) =>
        {
            if (_demo) { _vm.Update(Demo.Limits); _vm.Update(Demo.Chats); _vm.Update(Demo.Used, null); if (_shot != null) await Shoot(); }
            else await Task.WhenAll(Follow(), FollowUsage(), FollowLimits(), FollowUpdates());
        };
        Closing += (_, _) => { _stop.Cancel(); if (_shot is null) Save(); };
    }

    private async Task Follow()
    {
        var tracker = new Tracker(_resume);
        try
        {
            while (true)
            {
                try
                {
                    tracker.Days = _settings.Days;
                    var seen = await Task.Run(tracker.Poll, _stop.Token);
                    _stops = seen.Stops;
                    _vm.Update(seen);
                    Alert(seen.Chats);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { _vm.Summary = "Can't read the chats right now, retrying"; }
                if (_shot != null) { await Shoot(); return; }
                await Task.Delay(1000, _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task FollowUsage()
    {
        try
        {
            var ledger = await Task.Run(() => new UsageLedger(AppContext.BaseDirectory, _shot is null), _stop.Token);
            while (true)
            {
                try { _vm.Update(await Task.Run(() => ledger.Refresh(_stop.Token), _stop.Token), ledger.Problem); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // a folder went away meanwhile; look again
                _counted.TrySetResult();
                await Task.Delay(5000, _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task FollowLimits()
    {
        try
        {
            while (true)
            {
                var limits = await Task.Run(() => _limits.Refresh(_stop.Token), _stop.Token);
                _vm.Update(_latest = limits);
                if (_shot is null)
                {
                    var move = _starter.Next(limits, DateTime.UtcNow);
                    if (move == StarterMove.Start) await Launching(() => _starter.Start(_stop.Token));
                    if (move != StarterMove.Wait) _limits.AskSoon();   // to see the limits as they are now
                }
                ShowProblems();
                if (_shot is null && _resume.Due(_stops, DateTime.UtcNow) is { } due)
                {
                    if (AutoResume.HasRoom(limits, due))
                    {
                        await Launching(() => _resume.Resume(due, _stop.Token));
                        await Task.Delay(15000, _stop.Token);   // one at a time, so several chats don't all start at once
                    }
                    else if (limits.State == LimitState.SignInNeeded) _vm.ResumeNote = "Sign in above so your chats can continue.";
                    else if (!(limits.AsOf > due.ResetsAt)) { _limits.AskSoon(); await Task.Delay(25000, _stop.Token); }
                }
                if (_resume.Problem != null) ShowProblems();
                await Task.Delay(5000, _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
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
            while (true)
            {
                if (_settings.CheckUpdates && UpdateButton.IsEnabled) await CheckForUpdate(false);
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
            _vm.UpdateReady = _update != null;
            _vm.UpdateLabel = _update is null ? "Check for updates" : $"Update to {_update.Version}";
            _vm.UpdateNote = _update != null ? "Update available" : asked ? "You have the latest version" : "";
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException or OperationCanceledException)
        { if (asked) _vm.UpdateNote = "Couldn't reach GitHub. Try again later."; }
    }

    private async void UpdateClick(object sender, RoutedEventArgs e)
    {
        if (_demo) return;
        UpdateButton.IsEnabled = false;
        try
        {
            if (_update is not { } update) { _vm.UpdateNote = "Checking…"; await CheckForUpdate(true); return; }
            var exe = Environment.ProcessPath!;
            _vm.UpdateNote = "Downloading…";
            await Updater.Install(update, exe, new Progress<int>(p => { if (!UpdateButton.IsEnabled) _vm.UpdateNote = $"Downloading… {p}%"; }), _stop.Token);
            while (_launching) await Task.Delay(200, _stop.Token);
            Save();   // the new window opens where this one is
            Updater.Restart(exe);
            Close();
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            if (_stop.IsCancellationRequested) return;
            await Task.Delay(100);   // lets the last progress report pass
            _vm.UpdateNote = $"Couldn't update: {x.Message} You can download it from {Updater.Page}";
        }
        finally { UpdateButton.IsEnabled = true; }
    }

    private void ShowProblems()
    {
        _vm.ResumeNote = string.Join("\n", new[] { _resume.Problem, _starter.Problem }.Where(p => p != null));
        _vm.SessionNote = _starter.Describe(_latest, DateTime.UtcNow);
    }

    private async void SignInClick(object sender, RoutedEventArgs e)
    {
        if (_demo) return;
        if (!await SignIn(Provider.Claude, Limits.OpenSignIn))
            _vm.LimitNote = _vm.AccountNote = "Couldn't open the sign-in. Run \"claude auth login\" in a terminal.";
        _limits.AskSoon();
    }

    private async void CodexSignInClick(object sender, RoutedEventArgs e)
    {
        if (_demo) return;
        if (!await SignIn(Provider.Codex, CodexCli.OpenSignIn))
            _vm.AccountNote = "Couldn't open the sign-in. Install Codex, or run \"codex login\" in a terminal.";
        await CheckCodexAccount();
    }

    private readonly HashSet<Provider> _signingIn = [];

    /// <summary>Opens the official sign-in and waits until its window closes. False when it couldn't be opened.</summary>
    private async Task<bool> SignIn(Provider who, Func<System.Diagnostics.Process?> open)
    {
        if (!_signingIn.Add(who)) { _vm.AccountNote = $"The {who} sign-in window is already open."; return true; }
        try
        {
            CancelLogOut();
            using var window = await Task.Run(open);
            if (window is null) return false;
            var note = _vm.AccountNote = $"Finish signing in to {who} in your browser. Close the sign-in window to cancel.";
            await window.WaitForExitAsync(_stop.Token);
            if (_vm.AccountNote == note) _vm.AccountNote = "";
            return true;
        }
        catch (OperationCanceledException) { return true; }
        finally { _signingIn.Remove(who); }
    }

    private async Task CheckCodexAccount()
    {
        var on = await Task.Run(() => CodexCli.SignedIn(_stop.Token));
        _vm.CodexAccount = on switch { true => "Signed in", false => "Not signed in", _ => "" };
    }

    /// <summary>Gets the person's attention when a chat stops working, if they asked for that.</summary>
    private void Alert(IReadOnlyList<ChatView> chats)
    {
        var stopped = chats.Any(c => c.State is RunState.Done or RunState.NeedsYou or RunState.Limited
            && _before.TryGetValue(c.Id, out var was) && was == RunState.Working);
        _before.Clear();
        foreach (var c in chats) _before[c.Id] = c.State;
        if (!stopped || _shot != null) return;
        if (_settings.Sound) System.Media.SystemSounds.Asterisk.Play();
        if (_settings.Flash && !IsActive) FlashWindow(new WindowInteropHelper(this).Handle, true);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool FlashWindow(IntPtr window, bool invert);

    private async void GearChanged(object sender, RoutedEventArgs e)
    {
        var open = Gear.IsChecked == true;
        if (open) UsageOpen.IsChecked = false;
        ShowPanel();
        if (open) Gear.SetResourceReference(ForegroundProperty, "Working"); else Gear.ClearValue(ForegroundProperty);
        CancelLogOut();
        _vm.AccountNote = "";
        if (!open) return;
        if (_demo) _vm.CodexAccount = "Signed in"; else await CheckCodexAccount();
    }

    private void UsageOpenChanged(object sender, RoutedEventArgs e)
    {
        var open = UsageOpen.IsChecked == true;
        if (open) { Gear.IsChecked = false; UsageOpen.SetResourceReference(ForegroundProperty, "Working"); } else UsageOpen.ClearValue(ForegroundProperty);
        ShowPanel();
    }

    private void ShowPanel()
    {
        static Visibility If(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
        bool settings = Gear.IsChecked == true, usage = UsageOpen.IsChecked == true;
        SettingsPanel.Visibility = If(settings);
        UsagePanel.Visibility = If(usage);
        Usage.Visibility = ChatScroll.Visibility = If(!settings && !usage);
        Tabs.Visibility = If(_settings.Separate && !settings);
    }

    private void OpenUsageClick(object sender, RoutedEventArgs e) => UsageOpen.IsChecked = true;

    private void ListsClick(object sender, RoutedEventArgs e) { _settings.Separate = sender == TabbedChoice; _vm.Arrange(); ShowPanel(); }
    private void TabClick(object sender, RoutedEventArgs e)
    {
        _settings.Tab = sender == CodexTabButton ? Provider.Codex : Provider.Claude;
        _vm.Arrange();
        ChatScroll.ScrollToTop(); UsagePanel.ScrollToTop();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (Gear.IsChecked == true || UsageOpen.IsChecked == true)) { Gear.IsChecked = UsageOpen.IsChecked = false; e.Handled = true; }
        base.OnPreviewKeyDown(e);
    }

    private void DaysClick(object sender, RoutedEventArgs e) => _settings.Days = int.Parse((string)((RadioButton)sender).Tag);

    private void CancelLogOut()
    {
        _vm.LogOutLabel = _vm.CodexLogOutLabel = "Log out";
        LogOutCancel.Visibility = CodexLogOutCancel.Visibility = Visibility.Collapsed;
    }
    private void LogOutCancelClick(object sender, RoutedEventArgs e) { CancelLogOut(); _vm.AccountNote = ""; }

    private async void LogOutClick(object sender, RoutedEventArgs e)
    {
        if (_demo) return;
        if (LogOutCancel.Visibility != Visibility.Visible)
        {
            CancelLogOut();   // only one question at a time
            LogOutCancel.Visibility = Visibility.Visible;
            _vm.LogOutLabel = "Yes, log out";
            _vm.AccountNote = "Log out of Claude Code on this PC? Chats running in a terminal or editor may stop until you sign in again.";
            return;
        }
        CancelLogOut();
        if (_launching) { _vm.AccountNote = "A chat is just being started. Try again in a moment."; return; }
        LogOutButton.IsEnabled = false;
        _vm.AccountNote = "Logging out…";
        try
        {
            var error = await Task.Run(() => _limits.SignOut(_stop.Token));
            _vm.AccountNote = error is null ? "Logged out of Claude Code." : $"Couldn't log out: {error}";
            if (error is null) _vm.Update(_latest = new(LimitState.SignInNeeded, null, []));
        }
        finally { LogOutButton.IsEnabled = true; }
    }

    private async void CodexLogOutClick(object sender, RoutedEventArgs e)
    {
        if (_demo) return;
        if (CodexLogOutCancel.Visibility != Visibility.Visible)
        {
            CancelLogOut();
            CodexLogOutCancel.Visibility = Visibility.Visible;
            _vm.CodexLogOutLabel = "Yes, log out";
            _vm.AccountNote = "Log out of Codex on this PC? Its app, editor extension and terminal share this sign-in, so running chats may stop.";
            return;
        }
        CancelLogOut();
        CodexLogOutButton.IsEnabled = false;
        _vm.AccountNote = "Logging out…";
        try
        {
            var error = await Task.Run(() => CodexCli.SignOut(_stop.Token));
            _vm.AccountNote = error is null ? "Logged out of Codex." : $"Couldn't log out: {error}";
            await CheckCodexAccount();
        }
        finally { CodexLogOutButton.IsEnabled = true; }
    }

    private async Task Shoot()
    {
        if (!_demo) await _counted.Task;
        for (int i = 0; i < 40 && Gear.IsChecked == true && _vm.CodexAccount == ""; i++) await Task.Delay(250);
        for (int i = 0; i < 40 && !_demo && _vm.LimitNote.StartsWith("Checking"); i++) await Task.Delay(250);
        if (_shotEarlier) foreach (var c in _vm.Chats.Where(c => c.Earlier.Count > 0)) c.ShowEarlier = true;
        await Task.Delay(1200);
        FrameworkElement target = _shotEarlier ? List : Root;   // the whole list, or just what the window shows
        var dpi = VisualTreeHelper.GetDpi(this);
        var bmp = new RenderTargetBitmap((int)(target.ActualWidth * dpi.DpiScaleX), (int)(target.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(target);
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(bmp) } };
        using (var f = File.Create(_shot!)) png.Save(f);
        Close();
    }

    private void ChatLoaded(object sender, RoutedEventArgs e)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var el = (FrameworkElement)sender;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var slide = new TranslateTransform();
        el.RenderTransform = slide;
        el.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250)));
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(250)) { EasingFunction = ease });
    }

    public void BringForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void Restore()
    {
        var area = SystemParameters.WorkArea;
        Height = Math.Min(Height, area.Height - 40);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = area.Right - Width - 20; Top = area.Top + 20;
        try
        {
            if (JsonSerializer.Deserialize<Saved>(File.ReadAllText(SettingsFile)) is not { } s) return;
            Width = s.Width; Height = s.Height;
            Pin.IsChecked = s.Pinned;
            // Ignore a saved spot on a monitor that is no longer connected.
            var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (screen.Contains(new Point(s.Left + 60, s.Top + 20))) { Left = s.Left; Top = s.Top; }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private void Save()
    {
        var b = RestoreBounds;
        if (b.IsEmpty) return;
        try { File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new Saved(b.Left, b.Top, b.Width, b.Height, Topmost))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void PinChanged(object sender, RoutedEventArgs e) { Topmost = Pin.IsChecked == true; ShowPin(); }
    private void ShowPin()
    {
        Pin.Content = Topmost ? "\uE841" : "\uE718";
        if (Topmost) Pin.SetResourceReference(ForegroundProperty, "Working"); else Pin.ClearValue(ForegroundProperty);
    }
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}
