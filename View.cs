namespace AgentTracker;

public enum Role : byte { Button, Switch, Choice }

/// <summary>A part of the picture that can be clicked, reached with Tab and read by a screen reader.</summary>
public sealed record Hit(string Id, Role Role, Box Area, string Name, Action Act, bool On = false, bool Enabled = true, string? Tip = null, bool Scrolls = false, int TipDelay = 500);

/// <summary>Everything the window says apart from the chats and numbers themselves.</summary>
public sealed class Notes
{
    public string Summary = "Reading your chats…", Resume = "", Session = "", UpdateLabel = "Check for updates", Update = "", CodexAccount = "", Account = "";
    public string? Limit;   // replaces the usual line under the limits until the next reading
    public string? Usage;
    public bool UpdateReady, UpdateBusy, ClaudeAsks, CodexAsks, ClaudeBusy, CodexBusy, Refreshing;
    public DateTime? LimitFailed;   // the age of the limits on show when the person asked for new ones and they couldn't be read
}

/// <summary>What the person can do in the window.</summary>
public interface IActions
{
    void ToggleUsage(); void Refresh(); void ToggleSettings(); void TogglePin(); void Minimize(); void Close();
    void PickTab(Provider p); void SignIn(Provider p); void LogOut(Provider p); void ConfirmLogOut(Provider p); void CancelLogOut();
    void SetResume(bool on); void SetSession(bool on); void SetSeparate(bool on); void Update(); void Redraw();
}

/// <summary>Lays out the whole window as a list of things to draw. Sizes are for 100% scaling and scaled on the way.</summary>
public sealed class View(IActions act, AppSettings settings, Notes notes)
{
    public Snapshot? Chats;
    public LimitsView ClaudeLimits = new(LimitState.Checking, null, []);
    public IReadOnlyList<ProviderUsage>? Used;
    public bool Settings, Usage, Pinned, Resume, Session;
    /// <summary>What the mouse is on, and what the keyboard is on while it is in use.</summary>
    public string? Hot, Focus;
    /// <summary>Unfolds every chat, for screenshots.</summary>
    public bool ShowAll;

    public readonly List<Item> Fixed = [], Scroll = [];
    public readonly List<Hit> Hits = [];
    public Box Viewport;
    public int ContentHeight, FirstChat;
    public bool HasBar { get; private set; }
    /// <summary>A light is breathing or a card is fading in.</summary>
    public bool Breathing { get; private set; }
    public bool Fading { get; private set; }
    public bool Animate = true;

    private readonly Dictionary<string, bool> _open = [];   // prompts the person folded or unfolded
    private readonly HashSet<string> _earlier = [];
    private readonly Dictionary<string, long> _appeared = [];

    private Canvas _c = null!;
    private List<Item> _to = null!;
    private bool _scrolls, _inHit;

    private int P(double v) => _c.P(v);
    private bool Shows(Provider p) => !settings.Separate || settings.Tab == p;

    public void Build(Canvas canvas, int width, int height)
    {
        _c = canvas;
        Fill(width, height);
        // The scroll bar takes some room, but only when there is something to scroll.
        if (ContentHeight > Viewport.Height != HasBar) { HasBar = !HasBar; Fill(width, height); }
    }

    private void Fill(int w, int h)
    {
        Fixed.Clear(); Scroll.Clear(); Hits.Clear();
        Breathing = Fading = false;
        (_to, _scrolls) = (Fixed, false);
        Header(w);
        int y = P(52);
        if (settings.Separate && !Settings) y = Tabs(y, w);
        if (!Settings && !Usage) y = Top(y, w);
        int foot = Footer(w, h);
        Viewport = new(0, y, w, Math.Max(y, foot - P(6)));
        (_to, _scrolls) = (Scroll, true);
        int right = w - (HasBar ? P(8) : 0);
        ContentHeight = Settings ? SettingsPanel(right) : Usage ? UsagePanel(right) : ChatList(right);
    }

    // ---- small parts ----

    private void Text(string text, int x, int y, int w, Face f, uint color, uint format = Canvas.OneLine | Canvas.Ellipsis, int h = 0)
    {
        if (text.Length > 0 && w > 0) _to.Add(new(Shape.Text, x, y, w, h > 0 ? h : _c.Height(f), color, 0, text, f, format, _inHit));
    }

    /// <summary>A wrapped text; returns where it ends.</summary>
    private int Wrapped(string text, int x, int y, int w, Face f, uint color)
    {
        var h = _c.Height(text, f, w);
        Text(text, x, y, w, f, color, Canvas.Wrap, h);
        return y + h;
    }

    private void Round(int x, int y, int w, int h, float radius, uint color) => _to.Add(new(Shape.Round, x, y, w, h, color, radius));

    private void Hit(string id, Role role, Box area, string name, Action does, bool on = false, bool enabled = true, string? tip = null, uint? back = null, int delay = 500, bool plain = false)
    {
        Hits.Add(new(id, role, area, name, does, on, enabled, tip, _scrolls, delay));
        var color = Hot == id && enabled ? Canvas.Hover : back;
        int one = P(1);
        if (color is { } c && !plain) Round(area.Left + one, area.Top + one, area.Width - 2 * one, area.Height - 2 * one, 5, enabled ? c : Canvas.Mix(Canvas.Bg, c, 0.5f));
        if (Focus == id && !plain) _to.Add(new(Shape.Outline, area.Left, area.Top, area.Width, area.Height, Canvas.Working, 6));
    }

    /// <summary>A check box or radio button with its label; returns its right edge.</summary>
    private int Switch(string id, Role role, int x, int y, string label, bool on, Action does, string? tip = null)
    {
        int w = P(9 + 14 + 8 + 9) + _c.Width(label, Face.Small), h = P(10) + _c.Height(Face.Small);
        Hit(id, role, new(x, y, x + w, y + h), label, does, on, tip: tip);
        _inHit = true;
        int icon = _c.Height(Face.Icon14);
        Text(on ? "\uE73A" : "\uE739", x + P(9), y + (h - icon) / 2, P(16), Face.Icon14, on ? Canvas.Working : Canvas.Muted, Canvas.OneLine);
        Text(label, x + P(31), y + P(5), w, Face.Small, Canvas.Muted, Canvas.OneLine);
        _inHit = false;
        return x + w;
    }

    private int SwitchHeight => P(10) + _c.Height(Face.Small);

    /// <summary>A filled button; returns its right edge.</summary>
    private int Button(string id, int x, int y, string label, Action does, bool enabled = true, string? tip = null, int least = 0, bool strong = false)
    {
        var f = strong ? Face.SmallBold : Face.Small;
        int w = Math.Max(P(least), P(26) + _c.Width(label, f)), h = SwitchHeight;
        Hit(id, Role.Button, new(x, y, x + w, y + h), label, does, false, enabled, tip, strong ? Canvas.Working : Canvas.Hover);
        var color = strong && Hot != id ? Canvas.Bg : Canvas.Text;
        _inHit = true;
        // Wide buttons keep their label at the left.
        Text(label, x + P(13), y + P(5), w - P(26) + P(2), f, enabled ? color : Canvas.Mix(Canvas.Hover, color, 0.5f), Canvas.OneLine);
        _inHit = false;
        return x + w;
    }

    // ---- the parts that stay in place ----

    private void Header(int w)
    {
        int x = w - P(10), top = P(10);
        Caption("close", "\uE8BB", "Close", act.Close);
        Caption("minimize", "\uE921", "Minimize", act.Minimize);
        Caption("pin", Pinned ? "\uE841" : "\uE718", "Keep on top", act.TogglePin, Pinned, "Keep on top of other windows");
        Caption("settings", "\uE713", "Settings", act.ToggleSettings, Settings);
        Caption("refresh", "\uE72C", notes.Refreshing ? "Refreshing" : "Refresh", act.Refresh, tip: "Refresh chats, limits and token counts", lit: notes.Refreshing);
        Caption("usage", "\uE9D9", "Token usage", act.ToggleUsage, Usage);
        Hits.Reverse();   // Tab goes from left to right
        int h = _c.Height(Face.Title);
        Text(notes.Summary, P(18), (P(52) - h) / 2, x - P(18), Face.Title, Canvas.Text);

        void Caption(string id, string icon, string name, Action does, bool? on = null, string? tip = null, bool lit = false)
        {
            x -= P(32);
            Hit(id, on is null ? Role.Button : Role.Switch, new(x, top, x + P(32), top + P(32)), name, does, on == true, tip: tip ?? name);
            _inHit = true;
            int ih = _c.Height(Face.Icon12);
            Text(icon, x, top + (P(32) - ih) / 2, P(32), Face.Icon12, on == true || lit ? Canvas.Working : Canvas.Muted, Canvas.OneLine | Canvas.Center);
            _inHit = false;
        }
    }

    private int Tabs(int y, int w)
    {
        int left = P(18), each = (w - 2 * left) / 2, h = P(15) + _c.Height(Face.Body);
        One(Provider.Claude, left); One(Provider.Codex, left + each);
        return y + h + P(12);

        void One(Provider p, int x)
        {
            int busy = Chats?.Chats.Count(c => c.Provider == p && c.State == RunState.Working) ?? 0, asks = Chats?.Chats.Count(c => c.Provider == p && c.State == RunState.NeedsYou) ?? 0;
            var label = p + (busy > 0 ? $"  {busy} working" : asks > 0 ? $"  {asks} waiting" : "");
            var id = "tab" + p;
            bool on = settings.Tab == p;
            Hit(id, Role.Choice, new(x, y, x + each, y + h), label, () => act.PickTab(p), on, plain: true);
            if (Hot == id || Focus == id) Round(x, y, each, h - P(2), 6, Canvas.Hover);
            Round(x, y + h - P(2), each, P(2), 0, on ? Canvas.Working : Canvas.Line);
            _inHit = true;
            Text(label, x, y + P(6), each, on ? Face.BodyBold : Face.Body, on ? Canvas.Text : Canvas.Muted, Canvas.OneLine | Canvas.Center);
            _inHit = false;
        }
    }

    private int Top(int y, int w)
    {
        int left = P(18), inner = w - 2 * left;
        // Codex notes its limits in its chats, so they are only as fresh as its last reply.
        List<LimitView> codex = Shows(Provider.Codex) && Chats?.CodexLimits is { } c ? [.. c.Windows.Where(l => l.ResetsAt > DateTime.UtcNow)] : [];
        bool both = !settings.Separate && codex.Count > 0;
        if (Shows(Provider.Claude)) y = Bars(ClaudeLimits.Windows, both ? "Claude " : "", y, w);
        y = Bars(codex, both ? "Codex " : "", y, w);
        var codexNote = codex.Count > 0 && DateTime.UtcNow - Chats!.CodexLimits!.AsOf > TimeSpan.FromMinutes(15)
            ? $"Codex limits as of its last reply, {Chats.CodexLimits.AsOf!.Value.ToLocalTime():g}"
            : codex.Count == 0 && settings.Separate && settings.Tab == Provider.Codex ? "Codex shows its limits after its next reply." : "";
        if (codexNote != "") y = Wrapped(codexNote, left, y, inner, Face.Small, Canvas.Muted) + P(6);

        if (Shows(Provider.Claude) && LimitNote is { Length: > 0 } note)
        {
            int room = inner, h = _c.Height(Face.Small);
            if (ClaudeLimits.State == LimitState.SignInNeeded)
            {
                int b = P(26) + _c.Width("Sign in", Face.Small);
                Button("signin", left + inner - b, y, "Sign in", () => act.SignIn(Provider.Claude));
                room -= b + P(12);
                h = SwitchHeight;
            }
            int text = _c.Height(note, Face.Small, room);
            h = Math.Max(h, text);
            Wrapped(note, left, y + (h - text) / 2, room, Face.Small, Canvas.Muted);
            y += h + P(6);
        }

        var (today, ever) = Totals();
        int line = _c.Height(Face.Small), bh = P(10) + line * (ever == "" ? 1 : 2);
        Hit("tokens", Role.Button, new(left - P(9), y, left + inner + P(9), y + bh), $"Token usage. {today}. {ever}", act.ToggleUsage, tip: "All chats on this PC, subagents included. Click for the details.");
        _inHit = true;
        Text(today, left, y + P(5), inner, Face.Small, Canvas.Muted);
        Text(ever, left, y + P(5) + line, inner, Face.Small, Canvas.Muted);
        _inHit = false;
        y += bh;

        if (Shows(Provider.Claude))
        {
            y += P(4);
            Switch("resume", Role.Switch, left - P(9), y, "Continue Claude chats when limits reset", Resume, () => act.SetResume(!Resume),
                "Chats cut off by a usage limit continue in the background about three minutes after it resets. Keep this app open.");
            y += SwitchHeight;
            if (!ClaudeLimits.NoSession)
            {
                int end = Switch("session", Role.Switch, left - P(9), y, "Start a new 5-hour Claude session after each reset", Session, () => act.SetSession(!Session),
                    "Sends one tiny message (about 1,000 tokens) whenever no session is running, so the next reset comes sooner. Keep this app open.");
                Text(notes.Session, end + P(2), y + P(5), left + inner - end - P(2), Face.Small, Canvas.Muted);
                y += SwitchHeight;
            }
            if (notes.Resume != "") y = Wrapped(notes.Resume, left, y + P(2), inner, Face.Small, Canvas.NeedsYou);
        }
        return y + P(12);
    }

    private string LimitNote => notes.Limit ?? ClaudeLimits switch
    {
        { State: LimitState.SignInNeeded } => "Sign in to Claude Code once to show your usage limits.",
        { Windows.Count: 0, State: LimitState.Checking } => "Checking your usage limits…",
        { Windows.Count: 0 } => "Usage limits aren't available right now.",
        { AsOf: { } at } when notes.LimitFailed == at => $"Couldn't refresh your Claude limits. These are from {at.ToLocalTime():g}.",
        { AsOf: { } at } when DateTime.UtcNow - at > TimeSpan.FromMinutes(20) => $"Limits as of {at.ToLocalTime():g}",
        _ => ""
    };

    private (string Today, string Ever) Totals()
    {
        if (Used is null) return ("Counting your tokens…", "");
        Tokens today = default, ever = default;
        foreach (var u in Used) if (Shows(u.Provider)) { today += u.Today; ever += u.Lifetime; }
        return ($"Today {Words.Count(today.Fresh)} tokens, plus {Words.Count(today.Cached)} cached", $"Lifetime {Words.Count(ever.Fresh)} tokens, plus {Words.Count(ever.Cached)} cached");
    }

    private int Bars(IReadOnlyList<LimitView> limits, string who, int y, int w)
    {
        if (limits.Count == 0) return y;
        int left = P(18), column = (w - 2 * left + P(16)) / limits.Count, bw = column - P(16), body = _c.Height(Face.Body), bar = y + body + P(5);
        for (int i = 0; i < limits.Count; i++)
        {
            var l = limits[i];
            int x = left + i * column;
            bool high = l.Percent >= 80;
            var pct = $"{l.Percent:0}%";
            int pw = _c.EvenWidth(pct, Face.BodyBold);
            Text(who == "" ? l.Label : who + char.ToLower(l.Label[0]) + l.Label[1..], x, y, bw - pw - P(4), Face.Body, Canvas.Text);
            Text(pct, x + bw - pw, y, pw + 1, Face.BodyBold, high ? Canvas.NeedsYou : Canvas.Text, Canvas.OneLine | Canvas.Even);
            Round(x, bar, bw, P(6), 2, Canvas.Line);
            Round(x, bar, (int)Math.Round(bw * Math.Clamp(l.Percent / 100, 0, 1)), P(6), 2, high ? Canvas.NeedsYou : Canvas.Muted);
            Text(Words.Resets(l.ResetsAt), x, bar + P(10), bw, Face.Small, Canvas.Muted);
        }
        return bar + P(10) + _c.Height(Face.Small) + P(8);
    }

    private int Footer(int w, int h)
    {
        int left = P(18), inner = w - 2 * left, note = notes.Update == "" ? 0 : P(5) + _c.Height(notes.Update, Face.Small, inner);
        int top = h - P(19) - SwitchHeight - note, y = top + P(9);
        Round(0, top, w, P(1), 0, Canvas.Line);
        Button("update", left, y, notes.UpdateLabel, act.Update, !notes.UpdateBusy, strong: notes.UpdateReady);
        var version = $"Version {Updater.Current}";
        int vw = _c.Width(version, Face.Small);
        Text(version, w - left - vw, y + P(5), vw + 1, Face.Small, Canvas.Muted, Canvas.OneLine);
        if (note > 0) Wrapped(notes.Update, left, y + SwitchHeight + P(5), inner, Face.Small, notes.UpdateReady ? Canvas.Working : Canvas.Muted);
        return top;
    }

    // ---- the chats ----

    private int ChatList(int right)
    {
        int y = 0;
        FirstChat = 0;
        if (Chats is null) return y;
        List<ChatView> shown = [.. Chats.Chats.Where(c => Shows(c.Provider))];
        if (shown.Count == 0)
        {
            var who = !settings.Separate ? "Claude Code or Codex" : settings.Tab == Provider.Codex ? "Codex" : "Claude Code";
            return Wrapped($"No recent {who} chats. Start one and it shows up here.", P(18), P(8), right - P(32), Face.Body, Canvas.Muted) + P(8);
        }
        bool mixed = !settings.Separate && Chats.Chats.Any(c => c.Provider == Provider.Codex);
        var last = "";
        var here = new HashSet<string>();
        foreach (var c in shown)
        {
            int from = Scroll.Count;
            here.Add(c.Id);
            var section = c.State switch { RunState.Working => "Working now", RunState.NeedsYou => "Needs you", RunState.Limited => "Stopped by a usage limit", _ => "Recent" };
            if (section != last)
            {
                Text(section, P(18), y + P(4), right - P(32), Face.BodyBold, Canvas.Muted);
                y += P(12) + _c.Height(Face.Body);
            }
            last = section;
            y = Chat(c, mixed, y, right) + P(8);
            Fade(c.Id, from);
        }
        foreach (var gone in _appeared.Keys.Where(k => !here.Contains(k)).ToList()) _appeared.Remove(gone);
        return y;
    }

    /// <summary>A new card fades in and slides up a little, unless animations are off in Windows.</summary>
    private void Fade(string id, int from)
    {
        long now = Environment.TickCount64;
        if (!_appeared.TryGetValue(id, out var since)) _appeared[id] = since = Animate ? now : 0;
        float t = (now - since) / 250f;
        if (t >= 1) return;
        Fading = true;
        int down = P(10 * Math.Pow(1 - t, 3));
        for (int i = from; i < Scroll.Count; i++) Scroll[i] = Scroll[i] with { Y = Scroll[i].Y + down, Color = Canvas.Mix(Canvas.Bg, Scroll[i].Color, t) };
    }

    private int Chat(ChatView c, bool mixed, int y, int right)
    {
        int card = Scroll.Count, left = P(14), x = P(30), edge = right - P(14), end = edge - P(16), top = y, small = _c.Height(Face.Small);
        Round(left, y, edge - left, 0, 10, Canvas.Card);   // its height is filled in at the end
        y += P(10);

        var light = c.State switch { RunState.Working => Canvas.Working, RunState.NeedsYou or RunState.Limited => Canvas.NeedsYou, RunState.Done => Canvas.Done, _ => Canvas.Faint };
        bool breathes = c.State == RunState.Working && Animate;
        Breathing |= breathes;
        _to.Add(new(breathes ? Shape.Light : Shape.Dot, x, y + (small - P(8) + 1) / 2, P(8), P(8), light));

        // Who and where, at the right: provider, project and model in shades of their own.
        string who = mixed ? c.Provider + " " : "", model = Words.Model(c.Model), project = c.Project + (model == "" ? "" : "  ");
        int ww = _c.Width(who, Face.Small), mw = _c.Width(model, Face.Small), most = P(220);
        int pw = Math.Min(_c.Width(project, Face.Small), Math.Max(0, most - ww - mw)), at = end - ww - pw - mw;
        int titleRoom = at - P(12) - x - P(16);
        Text(who, at, y, ww + 1, Face.Small, Canvas.Text, Canvas.OneLine);
        Text(project, at + ww, y, pw + 1, Face.Small, Canvas.Muted);
        Text(model, at + ww + pw, y, mw + 1, Face.Small, Canvas.Faint, Canvas.OneLine);
        Text(c.Title, x + P(16), y, titleRoom, Face.SmallBold, Canvas.Muted);
        y += small + P(4);

        y = Prompt(c, c.Prompts[0], c.Context, y, x, end);
        int earlier = c.Prompts.Count - 1;
        if (earlier > 0)
        {
            var label = earlier == 1 ? "1 earlier prompt" : $"{earlier} earlier prompts";
            bool open = ShowAll || _earlier.Contains(c.Id);
            int h = P(10) + small, w = P(9 + 9 + 7 + 9) + _c.Width(label, Face.Small);
            Hit("earlier" + c.Id, Role.Switch, new(x - P(9), y, x - P(9) + w, y + h), label, () => { if (!_earlier.Remove(c.Id)) _earlier.Add(c.Id); act.Redraw(); }, open);
            _inHit = true;
            int ih = _c.Height(Face.Icon9);
            Text(open ? "\uE70D" : "\uE76C", x, y + (h - ih + 1) / 2, P(11), Face.Icon9, Canvas.Muted, Canvas.OneLine);
            Text(label, x + P(16), y + P(5), w, Face.Small, Canvas.Muted, Canvas.OneLine);
            _inHit = false;
            y += h + P(2);
            if (open)
            {
                Round(x, y + P(4), end - x, P(1), 0, Canvas.Line);
                y += P(11);
                foreach (var p in c.Prompts.Skip(1)) y = Prompt(c, p, 0, y, x, end);
            }
        }
        y += P(4);
        Scroll[card] = Scroll[card] with { H = y - top };
        return y;
    }

    private int Prompt(ChatView c, PromptView v, long context, int y, int x, int end)
    {
        var key = c.Id + "/" + v.Id;
        // Running prompts open by themselves until the person chooses otherwise.
        bool open = _open.TryGetValue(key, out var chosen) ? chosen : v.State is RunState.Working or RunState.NeedsYou or RunState.Limited;
        bool steps = v.Steps.Count > 0;
        int w = end - x, small = _c.Height(Face.Small), line = _c.Height(Face.Prompt), body = _c.Height(Face.Body);

        var percent = v.Percent is { } pc ? $"{(int)pc}%" : "–";
        var eta = v.State switch
        {
            RunState.Working => v.Eta is { } e ? Words.Rough(e) : "No plan yet",
            RunState.NeedsYou => "Waiting for you",
            RunState.Limited => v.Status ?? "Limit reached",
            RunState.Stopped => "Unfinished",
            _ => "Done"
        };
        string worked = Words.Short(v.Worked), tokens = Words.Count(v.Used.Fresh);

        y += P(2);
        int top = y, hit = _to.Count, hits = Hits.Count;
        // The button behind it is as tall as what is on it, which is only known afterwards.
        y += P(7);
        _inHit = true;
        int lines = Math.Clamp(_c.Height(v.Text, Face.Prompt, w) / line, 1, open ? 2 : 1);
        Text(v.Text, x, y, w, Face.Prompt, Canvas.Text, lines == 1 && !open ? Canvas.OneLine | Canvas.Ellipsis : Canvas.Wrap | Canvas.Ellipsis, lines * line);
        y += lines * line;
        if (steps && (open || v.State != RunState.Done))
        {
            y += P(10);
            // One segment per sub-task: full when done, filling while it runs.
            double each = (w + P(3)) / (double)v.Steps.Count;
            for (int i = 0; i < v.Steps.Count; i++)
            {
                int from = x + (int)Math.Round(i * each), sw = Math.Max(1, x + (int)Math.Round((i + 1) * each) - P(3) - from);
                Round(from, y, sw, P(6), 2, Canvas.Line);
                int fill = (int)Math.Round(sw * v.Steps[i].Fill);
                if (fill > 0) Round(from, y, fill, P(6), 2, v.Steps[i].Status == StepStatus.Active ? Canvas.Working : Canvas.Done);
            }
            y += P(6);
        }
        if (open)
        {
            y += P(8);
            int figure = _c.Height(Face.Figure), c2 = x + P(66), c3 = end - P(140), c4 = end - P(58);
            Figure(percent, "complete", x, c2 - x, Canvas.Text);
            Figure(eta, v.State == RunState.Working ? "time left" : "status", c2, c3 - c2,
                v.State switch { RunState.Done => Canvas.Done, RunState.NeedsYou or RunState.Limited => Canvas.NeedsYou, RunState.Stopped => Canvas.Muted, _ => Canvas.Text });
            Figure(worked, "worked", c3, c4 - c3, Canvas.Text);
            Figure(tokens, "tokens", c4, end - c4, Canvas.Text);
            y += figure + small;

            void Figure(string value, string label, int fx, int fw, uint color)
            {
                Text(value, fx, y, fw, Face.Figure, color, Canvas.OneLine | Canvas.Ellipsis | Canvas.Even);
                Text(label, fx, y + figure, fw, Face.Small, Canvas.Muted);
            }
        }
        else
        {
            y += P(3);
            int ew = _c.Width(eta + "  ", Face.Small);
            Text(eta, x, y, w, Face.Small, v.State switch { RunState.Done => Canvas.Done, RunState.NeedsYou or RunState.Limited => Canvas.NeedsYou, _ => Canvas.Muted });
            Text((v.State is RunState.Done || v.Percent is null ? "" : $"{percent}, ") + $"{worked} worked, {tokens} tokens", x + ew, y, w - ew, Face.Small, Canvas.Muted);
            y += small;
        }
        _inHit = false;
        y += P(7);
        Hit("prompt" + key, Role.Switch, new(x - P(9), top, end + P(9), y), $"{v.Text}. {eta}, {percent} complete, {worked} worked, {tokens} tokens",
            () => { _open[key] = !open; act.Redraw(); }, open, tip: v.Text, delay: 900);
        // Shapes are drawn in order, so the highlight has to come before what lies on it.
        var added = _to.GetRange(_to.Count - Behind(key), Behind(key));
        _to.RemoveRange(_to.Count - added.Count, added.Count);
        _to.InsertRange(hit, added);

        if (open)
        {
            y += P(4);
            foreach (var s in v.Steps) y = Step(s, y, x, end, body);
            if (v.Activity is { Length: > 0 } activity)
            {
                if (steps) y += P(4);
                Text(activity, x + (steps ? P(22) : 0), y, end - x - (steps ? P(22) : 0), Face.Small, Canvas.Muted);
                y += small + P(steps ? 2 : 4);
            }
            if (!steps) y = Wrapped("The agent hasn't listed any sub-tasks for this prompt.", x, y, w, Face.Small, Canvas.Muted);
            var start = v.Start.Date == DateTime.Today ? v.Start.ToString("t") : v.Start.ToString("ddd h:mm tt");
            y = Wrapped($"Started {start}. {Words.Count(v.Used.Input)} in, {Words.Count(v.Used.Output)} out, {Words.Count(v.Used.Cached)} cached"
                + (context > 0 ? $", {Words.Count(context)} in context" : ""), x, y + P(6), w, Face.Small, Canvas.Muted) + P(4);
        }
        return y + P(6);

        int Behind(string k) => (Hot == "prompt" + k ? 1 : 0) + (Focus == "prompt" + k ? 1 : 0);
    }

    private int Step(StepView s, int y, int x, int end, int body)
    {
        y += P(4);
        int ring = y + P(2), d = P(14);
        bool active = s.Status == StepStatus.Active, done = s.Status == StepStatus.Done;
        if (done) { _to.Add(new(Shape.Dot, x, ring, d, d, Canvas.Done)); _to.Add(new(Shape.Check, x, ring, d, d, Canvas.Bg)); }
        else _to.Add(new(Shape.Ring, x, ring, d, d, active ? Canvas.Working : Canvas.Faint));
        if (active) _to.Add(new(Shape.Dot, x + P(4), ring + P(4), P(6), P(6), Canvas.Working));
        string time = s.Worked is { } w ? Words.Short(w) : "", tokens = s.Used.Fresh > 0 ? Words.Count(s.Used.Fresh) : "";
        int tw = _c.EvenWidth(time, Face.Small), right = end - P(44);
        Text(time, right - tw, y, tw + 1, Face.Small, Canvas.Muted, Canvas.OneLine | Canvas.Even);
        Text(tokens, right, y, P(44), Face.Small, Canvas.Muted, Canvas.OneLine | Canvas.Right | Canvas.Even);
        int bottom = Wrapped(s.Text, x + P(22), y, right - tw - P(10) - x - P(22), active ? Face.BodyBold : Face.Body, active ? Canvas.Text : Canvas.Muted);
        return Math.Max(bottom, y + body) + P(4);
    }

    // ---- token usage ----

    private int UsagePanel(int right)
    {
        int y = 0, x = P(18), end = right - P(14);
        Text("Token usage", x, y, end - x, Face.Figure, Canvas.Text);
        y += _c.Height(Face.Figure) + P(8);
        List<ProviderUsage> shown = [.. (Used ?? []).Where(u => Shows(u.Provider))];
        var note = notes.Usage ?? (Used is null ? "Reading every chat on this PC. The first time can take a minute." : shown.Count == 0 ? "No token use found yet." : "");
        if (note != "") y = Wrapped(note, x, y, end - x, Face.Small, Canvas.Muted) + P(8);
        foreach (var u in shown) y = Card(u, y) + P(8);
        return Wrapped("Counts the chats found on this PC, and keeps them after a chat is deleted. Cached input is context the model re-read, which is much larger and much cheaper.",
            x, y + P(4), end - x - P(4), Face.Small, Canvas.Muted) + P(8);

        int Card(ProviderUsage u, int y)
        {
            int at = Scroll.Count, top = y, left = P(30), edge = end - P(16), small = _c.Height(Face.Small);
            Round(P(14), y, end - P(14), 0, 10, Canvas.Card);
            y += P(12);
            Text(u.Provider.ToString(), left, y, edge - left, Face.SmallBold, Canvas.Muted);
            y += small + P(2);
            Text(Words.Count(u.Lifetime.Fresh) + " tokens", left, y, edge - left, Face.Total, Canvas.Text);
            y += _c.Height(Face.Total);
            y = Wrapped($"since {u.Since:MMM d, yyyy}, plus {Words.Count(u.Lifetime.Cached)} read from cache", left, y, edge - left, Face.Small, Canvas.Muted) + P(10);
            Row("", ["New input", "Output", "Cached"], Face.Small, Canvas.Muted);
            y += small + P(2);
            Line("Today", u.Today); Line("Last 7 days", u.Week); Line("Last 30 days", u.Month); Line("Lifetime", u.Lifetime, true);
            y += P(12);
            Text("Lifetime by model", left, y, edge - left, Face.SmallBold, Canvas.Muted);
            y += small + P(2);
            foreach (var m in u.Models) Line(m.Model == "" ? "Unknown model" : Words.Model(m.Model), m.Used);
            y += P(12);
            Scroll[at] = Scroll[at] with { H = y - top };
            return y;

            void Line(string name, Tokens t, bool strong = false)
            {
                y += P(3);
                Row(name, [Words.Count(t.Input), Words.Count(t.Output), Words.Count(t.Cached)], strong ? Face.BodyBold : Face.Body, Canvas.Text);
                y += _c.Height(Face.Body) + P(3);
            }
            void Row(string name, string[] cells, Face f, uint color)
            {
                Text(name, left, y, edge - P(198) - left, f, color);
                for (int i = 0; i < 3; i++) Text(cells[i], edge - P(66) * (3 - i), y, P(66), i == 2 && f == Face.BodyBold ? Face.Body : f, i == 2 ? Canvas.Muted : color, Canvas.OneLine | Canvas.Right | Canvas.Even);
            }
        }
    }

    // ---- settings ----

    private int SettingsPanel(int right)
    {
        int y = 0, x = P(18), end = right - P(18), box = x - P(9);
        Text("Settings", x, y, end - x, Face.Figure, Canvas.Text);
        y += _c.Height(Face.Figure);
        Heading("Window");
        One("top", "Keep on top of other windows", Pinned, act.TogglePin);
        One("startup", "Open when I sign in to Windows", settings.Startup, () => { settings.Startup = !settings.Startup; act.Redraw(); });
        One("tray", "Keep going near the clock when closed", settings.Tray, () => { settings.Tray = !settings.Tray; act.Redraw(); },
            "Only while chats continue or sessions start by themselves; otherwise closing the window closes the app. To close it completely, right-click its icon near the clock.");
        Heading("Claude and Codex chats");
        Choice([("together", "In one list", !settings.Separate, () => act.SetSeparate(false)), ("tabs", "In separate tabs", settings.Separate, () => act.SetSeparate(true))]);
        Heading("When a chat finishes, needs you or hits a limit");
        One("notify", "Show a notification that names the chat", settings.Notify, () => { settings.Notify = !settings.Notify; act.Redraw(); });
        One("flash", "Flash the taskbar button", settings.Flash, () => { settings.Flash = !settings.Flash; act.Redraw(); });
        One("sound", "Play a sound", settings.Sound, () => { settings.Sound = !settings.Sound; act.Redraw(); });
        Heading("Show finished chats from the last");
        Choice([.. AppSettings.DayChoices.Select(d => ("days" + d, d == 1 ? "24 hours" : $"{d} days", settings.Days == d, (Action)(() => { settings.Days = d; act.Redraw(); })))]);
        Heading("Updates");
        One("check", "Check for updates automatically", settings.CheckUpdates, () => { settings.CheckUpdates = !settings.CheckUpdates; act.Redraw(); },
            "Looks at this app's GitHub releases when it opens and every six hours. Nothing is installed until you click.");
        if (settings.Problem != "") y = Wrapped(settings.Problem, x, y + P(6), end - x, Face.Small, Canvas.NeedsYou);
        Heading("Accounts");
        y += P(2);
        Account(Provider.Claude, ClaudeLimits.State switch { LimitState.Ok => "Signed in", LimitState.SignInNeeded => "Not signed in", _ => "" },
            ClaudeLimits.State != LimitState.SignInNeeded, notes.ClaudeAsks, notes.ClaudeBusy);
        y += P(8);
        Account(Provider.Codex, notes.CodexAccount, notes.CodexAccount == "Signed in", notes.CodexAsks, notes.CodexBusy);
        if (notes.Account != "") y = Wrapped(notes.Account, x, y + P(6), end - x, Face.Small, Canvas.Muted);
        return y + P(12);

        void Heading(string text)
        {
            y += P(14);
            Text(text, x, y, end - x, Face.BodyBold, Canvas.Text);
            y += _c.Height(Face.Body) + P(4);
        }
        void One(string id, string label, bool on, Action does, string? tip = null) { Switch(id, Role.Switch, box, y, label, on, does, tip); y += SwitchHeight; }
        void Choice((string Id, string Label, bool On, Action Does)[] of)
        {
            int at = box;
            foreach (var c in of) at = Switch(c.Id, Role.Choice, at, y, c.Label, c.On, c.Does);
            y += SwitchHeight;
        }
        void Account(Provider p, string state, bool canLogOut, bool asks, bool busy)
        {
            int at = Button("in" + p, x, y, $"Sign in to {p}", () => act.SignIn(p), least: 124,
                tip: $"Opens the official {p} sign-in in your browser. Also use this to switch accounts.") + P(8);
            // Cancel takes the place of the first button, so a double click can never confirm.
            if (asks) at = Button("yes" + p, Button("cancel" + p, at, y, "Cancel", act.CancelLogOut) + P(8), y, "Yes, log out", () => act.ConfirmLogOut(p), !busy) + P(8);
            else if (canLogOut) at = Button("out" + p, at, y, "Log out", () => act.LogOut(p), !busy) + P(8);
            Text(state, at + P(2), y + P(5), end - at, Face.Small, Canvas.Muted);
            y += SwitchHeight;
        }
    }
}
