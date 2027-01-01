using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AgentTracker;

/// <summary>The window itself, straight on Windows: messages, mouse, keyboard, scrolling and painting.</summary>
public sealed unsafe partial class MainWindow
{
    private const uint WmApp = 0x8000, WmBringForward = 0x8001, WmTray = 0x8002;
    private const nint LightTimer = 1, FadeTimer = 2;

    private static MainWindow? _self;
    private readonly string _name;
    private nint _window, _tips;
    private Canvas _canvas = new(1);
    private int _scroll, _dragFrom = -1, _dragScroll;
    private bool _tracking, _breathing, _fading, _closed, _hidden, _quit, _closingSoon;
    private string? _pressed, _tipFor;
    private int _uiThread;

    // ---- work handed to the window's own thread ----

    private readonly ConcurrentQueue<Action> _work = new();
    private void Post(Action a) { _work.Enqueue(a); if (_window != 0) Native.PostMessageW(_window, WmApp, 0, 0); }

    private sealed class Pump(MainWindow w) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => w.Post(() => d(state));
        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();
        public override SynchronizationContext CreateCopy() => this;
    }

    // ---- life ----

    public static void ShowOther(string name)
    {
        Native.AllowSetForegroundWindow(-1);
        for (int i = 0; i < 20; i++, Thread.Sleep(100))
            if (Native.FindWindowW(name, null) is var h && h != 0) { Native.PostMessageW(h, WmBringForward, 0, 0); return; }
            else if (EventWaitHandle.TryOpenExisting(@"Local\AgentTracker.Show", out var old)) { using (old) old.Set(); return; }   // a version before 1.6
    }

    public void Run()
    {
        _self = this;
        _uiThread = Environment.CurrentManagedThreadId;
        SynchronizationContext.SetSynchronizationContext(new Pump(this));
        int animate = 1;
        Native.SystemParametersInfoW(0x1042, 0, &animate, 0);   // the Windows setting for animations
        _view.Animate = animate != 0 && _shot is null;
        if (_shot != null) { Shoot(); return; }

        var instance = Native.GetModuleHandleW(0);
        fixed (char* name = _name)
        {
            var c = new Native.WindowClass { Size = (uint)sizeof(Native.WindowClass), Proc = &Proc, Instance = instance, Name = name };
            c.Icon = Native.LoadImageW(instance, 32512, 1, Native.GetSystemMetrics(11), Native.GetSystemMetrics(12), 0);
            c.SmallIcon = Native.LoadImageW(instance, 32512, 1, Native.GetSystemMetrics(49), Native.GetSystemMetrics(50), 0);
            Native.RegisterClassExW(&c);
        }
        var place = Place();
        _window = Native.CreateWindowExW(0, _name, "Agent Tracker", 0x00CF0000, place.Left, place.Top, place.Width, place.Height, 0, 0, instance, 0);
        SetScale(Native.GetDpiForWindow(_window));
        int dark = 1;
        Native.DwmSetWindowAttribute(_window, 20, &dark, 4);
        var margins = new Box(0, 0, 0, 1);   // keeps the shadow and the round corners of a normal window
        Native.DwmExtendFrameIntoClientArea(_window, &margins);
        Native.SetWindowPos(_window, _view.Pinned ? -1 : 0, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0020 | (_view.Pinned ? 0u : 0x0004));
        _taskbarMade = Native.RegisterWindowMessageW("TaskbarCreated");
        ShowIcon();
        Start();
        Redraw();
        Native.ShowWindow(_window, 5);

        Native.Msg m;
        while (Native.GetMessageW(&m, 0, 0, 0) > 0) { Native.TranslateMessage(&m); Native.DispatchMessageW(&m); }
        _follower?.Join(3000);   // it saves the token count on its way out
    }

    private void SetScale(uint dpi)
    {
        _canvas.Dispose();
        _canvas = new(dpi / 96f);
    }

    /// <summary>Where the window was last time, or else the top right corner.</summary>
    private Box Place()
    {
        float s = Native.GetDpiForSystem() / 96f;
        Box area;
        Native.SystemParametersInfoW(0x30, 0, &area, 0);
        int w = (int)(430 * s), h = Math.Min((int)(760 * s), area.Height - (int)(40 * s)), x = area.Right - w - (int)(20 * s), y = area.Top + (int)(20 * s);
        try
        {
            if (!_demo && JsonSerializer.Deserialize(File.ReadAllText(PlaceFile), Json.Default.WindowSaved) is { } p)
            {
                _view.Pinned = p.Pinned;
                (w, h) = ((int)Math.Round(p.Width * s), (int)Math.Round(p.Height * s));
                // Ignore a saved spot on a monitor that is no longer connected.
                var spot = new Spot { X = (int)((p.Left + 60) * s), Y = (int)((p.Top + 20) * s) };
                if (Native.MonitorFromPoint(spot, 0) != 0) (x, y) = ((int)Math.Round(p.Left * s), (int)Math.Round(p.Top * s));
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new(x, y, x + w, y + h);
    }

    private void SavePlace()
    {
        if (_demo) return;
        var p = new Native.Placement { Length = sizeof(Native.Placement) };
        if (Native.GetWindowPlacement(_window, &p) == 0) return;
        Box r;
        // Placement counts from the corner of the work area, so it is only used while the window isn't in its normal state.
        if (Native.IsIconic(_window) != 0 || Native.IsZoomed(_window) != 0)
        {
            var i = new Native.MonitorInfo { Size = sizeof(Native.MonitorInfo) };
            Native.GetMonitorInfoW(Native.MonitorFromWindow(_window, 1), &i);
            r = p.Normal.Move(i.Work.Left - i.Whole.Left, i.Work.Top - i.Whole.Top);
        }
        else Native.GetWindowRect(_window, &r);
        double s = Native.GetDpiForSystem() / 96.0;
        try { Files.Save(PlaceFile, JsonSerializer.Serialize(new(r.Left / s, r.Top / s, r.Width / s, r.Height / s, _view.Pinned), Json.Default.WindowSaved)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Close() => Native.PostMessageW(_window, 0x10, 0, 0);

    /// <summary>Closes for good, also when closing would otherwise only hide the window.</summary>
    private void Exit() { _quit = true; Close(); }
    public void Minimize() => Native.ShowWindow(_window, 6);
    public void TogglePin()
    {
        _view.Pinned = !_view.Pinned;
        Native.SetWindowPos(_window, _view.Pinned ? -1 : -2, 0, 0, 0, 0, 0x0013);
        Redraw();
    }

    private static void SaveEnergy()
    {
        // Asks Windows to run this thread on the efficient cores at a low clock speed.
        var t = new Native.Throttle { Version = 1, Control = 1, State = 1 };
        Native.SetThreadInformation(Native.GetCurrentThread(), 3, &t, sizeof(Native.Throttle));
    }

    // ---- drawing ----

    private List<Item> _oldFixed = [], _oldScroll = [];
    private Box _oldViewport;
    private int _oldContent;

    /// <summary>Lays the window out again and marks only what looks different for painting.</summary>
    public void Redraw()
    {
        if (_window == 0 || _closed || _hidden || Native.IsIconic(_window) != 0) return;
        Box client;
        Native.GetClientRect(_window, &client);
        if (client.Empty) return;
        (_oldFixed, _oldScroll) = ([.. _view.Fixed], [.. _view.Scroll]);
        (_oldViewport, _oldContent) = (_view.Viewport, _view.ContentHeight);
        _view.Build(_canvas, client.Width, client.Height);
        var was = _scroll;
        _scroll = Math.Clamp(_scroll, 0, MaxScroll);

        var v = _view.Viewport;
        if (!Same(v, _oldViewport) || was != _scroll || _oldContent != _view.ContentHeight || _view.Scroll.Count != _oldScroll.Count)
        { var r = new Box(0, Math.Min(v.Top, _oldViewport.Top), client.Width, Math.Max(v.Bottom, _oldViewport.Bottom)); Native.InvalidateRect(_window, &r, 0); }
        else Changed(_oldScroll, _view.Scroll, -_scroll, v);
        Changed(_oldFixed, _view.Fixed, 0, client);

        // The timers only run while something moves.
        if (_view.Breathing != _breathing) { _breathing = _view.Breathing; if (_breathing) Native.SetTimer(_window, LightTimer, 125, 0); else Native.KillTimer(_window, LightTimer); }
        if (_view.Fading != _fading) { _fading = _view.Fading; if (_fading) Native.SetTimer(_window, FadeTimer, 16, 0); else Native.KillTimer(_window, FadeTimer); }

        static bool Same(Box a, Box b) => a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;
    }

    private void Changed(List<Item> old, List<Item> now, int dy, Box within)
    {
        for (int i = 0; i < Math.Max(old.Count, now.Count); i++)
        {
            if (i < old.Count && i < now.Count && old[i] == now[i]) continue;
            if (i < old.Count) Mark(old[i]);
            if (i < now.Count) Mark(now[i]);
        }
        void Mark(in Item i) { var r = i.Area.Move(0, dy).Cut(within); if (!r.Empty) Native.InvalidateRect(_window, &r, 0); }
    }

    /// <summary>The light goes from full to 30% and back in 1.8 seconds.</summary>
    private float Light => _shot != null ? 0.55f : 0.65f + 0.35f * MathF.Cos(Environment.TickCount64 % 1800 / 1800f * MathF.Tau);

    private void Breathe()
    {
        int cloaked = 0;
        Native.DwmGetWindowAttribute(_window, 14, &cloaked, 4);
        if (_hidden || cloaked != 0 || Native.IsIconic(_window) != 0) return;   // on another desktop, or minimized
        foreach (var i in _view.Scroll)
            if (i.Shape == Shape.Light) { var r = i.Area.Move(0, -_scroll).Cut(_view.Viewport); if (!r.Empty) Native.InvalidateRect(_window, &r, 0); }
    }

    private void Compose(Box part, int scroll)
    {
        _canvas.Draw(_view.Scroll, _view.Viewport, scroll - _view.Viewport.Top, Light);
        if (_view.HasBar) _canvas.Draw([Thumb], _view.Viewport, 0, 1);
        _canvas.Draw(_view.Fixed, part, 0, 1);
        _canvas.Seal();
    }

    private void Paint()
    {
        Native.Paint p;
        var to = Native.BeginPaint(_window, &p);
        if (!p.Area.Empty)
        {
            var bitmap = _canvas.Begin(p.Area, out var dc);
            Compose(p.Area, _scroll);
            Native.BitBlt(to, p.Area.Left, p.Area.Top, p.Area.Width, p.Area.Height, dc, 0, 0, 0x00CC0020);
            _canvas.End(bitmap);
        }
        Native.EndPaint(_window, &p);
    }

    /// <summary>Renders the window into a picture file, for the readme and for checking the looks.</summary>
    private void Shoot()
    {
        if (_demo) Start();
        else
        {
            var usage = new UsageLedger(Folder, false);
            _view.Used = usage.Refresh(Timeout.InfiniteTimeSpan, default);
            _view.ClaudeLimits = Task.Run(() => _limits.Refresh(default)).Result;
            if (_view.Settings) _notes.CodexAccount = Task.Run(() => CodexCli.SignedIn(default)).Result switch { true => "Signed in", false => "Not signed in", _ => "" };
            Seen(new Tracker(_resume) { Days = _settings.Days }.Poll());
        }
        int w = 430, h = 1100;
        _view.Build(_canvas, w, h);
        if (_view.ShowAll) { h += _view.ContentHeight - _view.Viewport.Height; _view.Build(_canvas, w, h); }
        var all = new Box(0, 0, w, h);
        var bitmap = _canvas.Begin(all, out _);
        Compose(all, 0);
        using (var f = new BinaryWriter(File.Create(_shot!)))
        {
            var pixels = MemoryMarshal.AsBytes(_canvas.Pixels);
            f.Write((ushort)0x4D42); f.Write(54 + pixels.Length); f.Write(0); f.Write(54);
            var info = new Native.Bitmap { Size = 40, Width = w, Height = -h, Planes = 1, Bits = 32 };
            f.Write(new ReadOnlySpan<byte>(&info, 40));
            f.Write(pixels);
        }
        _canvas.End(bitmap);
    }

    // ---- scrolling ----

    private int MaxScroll => Math.Max(0, _view.ContentHeight - _view.Viewport.Height);

    private Item Thumb
    {
        get
        {
            var v = _view.Viewport;
            int height = Math.Max(_canvas.P(24), (int)((long)v.Height * v.Height / Math.Max(1, _view.ContentHeight)));
            int y = v.Top + (MaxScroll == 0 ? 0 : (int)((long)(v.Height - height) * _scroll / MaxScroll));
            return new(Shape.Round, v.Right - _canvas.P(8) + _canvas.P(1), y + _canvas.P(2), _canvas.P(6), height - _canvas.P(4), Canvas.Line, 3);
        }
    }

    private void ToTop() => ScrollTo(0);
    private void ScrollTo(int y)
    {
        y = Math.Clamp(y, 0, MaxScroll);
        if (y == _scroll) return;
        _scroll = y;
        var v = _view.Viewport;
        if (_window != 0) Native.InvalidateRect(_window, &v, 0);
    }

    // ---- mouse and keyboard ----

    private Box OnScreen(Hit h) => h.Scrolls ? h.Area.Move(0, _view.Viewport.Top - _scroll).Cut(_view.Viewport) : h.Area;
    private Hit? At(int x, int y) => _view.Hits.Find(h => OnScreen(h).Has(x, y));

    private void Moved(int x, int y)
    {
        if (_dragFrom >= 0)
        {
            int track = _view.Viewport.Height - (Thumb.H + _canvas.P(4));
            if (track > 0) ScrollTo(_dragScroll + (int)((long)(y - _dragFrom) * MaxScroll / track));
            return;
        }
        if (!_tracking)
        {
            var t = new Native.Track { Size = sizeof(Native.Track), Flags = 2, Window = _window };
            _tracking = Native.TrackMouseEvent(&t) != 0;
        }
        var hit = At(x, y);
        if (hit?.Id != _view.Hot) { _view.Hot = hit?.Id; Redraw(); }
        ShowTip(hit);
    }

    private void Pressed(int x, int y)
    {
        if (_view.Focus != null) { _view.Focus = null; Redraw(); }
        if (_view.HasBar && x >= _view.Viewport.Right - _canvas.P(8) && y >= _view.Viewport.Top && y < _view.Viewport.Bottom)
        {
            var t = Thumb;
            if (y < t.Y) ScrollTo(_scroll - _view.Viewport.Height);
            else if (y > t.Y + t.H) ScrollTo(_scroll + _view.Viewport.Height);
            else { (_dragFrom, _dragScroll) = (y, _scroll); Native.SetCapture(_window); }
            return;
        }
        _pressed = At(x, y)?.Id;
        if (_pressed != null) Native.SetCapture(_window);
    }

    private void Released(int x, int y)
    {
        var id = _pressed;
        Native.ReleaseCapture();
        if (id != null && At(x, y) is { Enabled: true } h && h.Id == id) h.Act();
    }

    private bool Key(int key)
    {
        bool shift = Native.GetKeyState(0x10) < 0;
        int page = _view.Viewport.Height - _canvas.P(40), line = _canvas.P(48);
        switch (key)
        {
            case 0x09: MoveFocus(shift ? -1 : 1); return true;
            case 0x0D or 0x20 when _view.Focus != null: _view.Hits.Find(h => h.Id == _view.Focus && h.Enabled)?.Act(); return true;
            case 0x1B when _view.Settings: ToggleSettings(); return true;
            case 0x1B when _view.Usage: ToggleUsage(); return true;
            case 0x21: ScrollTo(_scroll - page); return true;
            case 0x22: ScrollTo(_scroll + page); return true;
            case 0x23: ScrollTo(MaxScroll); return true;
            case 0x24: ScrollTo(0); return true;
            case 0x26: ScrollTo(_scroll - line); return true;
            case 0x28: ScrollTo(_scroll + line); return true;
            default: return false;
        }
    }

    private void MoveFocus(int by)
    {
        var able = _view.Hits.Where(h => h.Enabled).ToList();
        if (able.Count == 0) return;
        int at = able.FindIndex(h => h.Id == _view.Focus);
        FocusOn(able[at < 0 ? (by > 0 ? 0 : able.Count - 1) : (at + by + able.Count) % able.Count]);
    }

    private void FocusOn(Hit h)
    {
        _view.Focus = h.Id;
        Reveal(h.Area, h.Scrolls);
        Redraw();
        Accessible.FocusMoved(this);
    }

    private void Reveal(Box area, bool scrolls)
    {
        if (!scrolls) return;
        if (area.Top < _scroll) ScrollTo(area.Top - _canvas.P(8));
        else if (area.Bottom > _scroll + _view.Viewport.Height) ScrollTo(Math.Min(area.Top, area.Bottom + _canvas.P(8) - _view.Viewport.Height));
    }

    // ---- tooltips ----

    private void ShowTip(Hit? hit)
    {
        var tip = hit?.Tip;
        if ((tip is null ? null : hit!.Id) == _tipFor) return;
        var tool = new Native.Tool { Size = sizeof(Native.Tool), Flags = 0x10, Window = _window, Id = 1 };   // it watches the mouse by itself
        if (_tipFor != null) Native.SendMessageW(_tips, 0x433, 0, (nint)(&tool));
        _tipFor = tip is null ? null : hit!.Id;
        if (tip is null) return;
        if (_tips == 0) _tips = Native.CreateWindowExW(8, "tooltips_class32", null, 0x80000003, 0, 0, 0, 0, _window, 0, 0, 0);
        Native.SendMessageW(_tips, 0x418, 0, _canvas.P(360));   // wraps long texts
        Native.SendMessageW(_tips, 0x403, 3, hit!.TipDelay);
        Native.SendMessageW(_tips, 0x403, 2, 15000);
        tool.Area = OnScreen(hit);
        fixed (char* p = tip) { tool.Text = p; Native.SendMessageW(_tips, 0x432, 0, (nint)(&tool)); }
    }

    // ---- messages ----

    [UnmanagedCallersOnly]
    private static nint Proc(nint h, uint id, nint w, nint l) => _self!.Handle(h, id, w, l) is { } r ? r : Native.DefWindowProcW(h, id, w, l);

    private nint? Handle(nint h, uint id, nint w, nint l)
    {
        int x = (short)(l & 0xFFFF), y = (short)(l >> 16 & 0xFFFF);
        switch (id)
        {
            case WmApp:
                while (_work.TryDequeue(out var work)) work();
                return 0;
            case WmBringForward:
                Reappear();
                return 0;
            case WmTray:
                if ((int)l is 0x202 or 0x405) Reappear();   // a click on the icon or on a notification
                else if ((int)l == 0x205) IconMenu();
                return 0;
            case 0x0F: Paint(); return 0;
            case 0x14: return 1;                                    // everything is painted at once, so there is nothing to erase
            case 0x05: if (w != 1 && _window != 0) Redraw(); return 0;   // sized, or back from being minimized
            case 0x113:
                if (w == LightTimer) Breathe(); else Redraw();
                return 0;
            case 0x24:
            {
                var m = (Native.MinMax*)l;
                float s = _window == 0 ? Native.GetDpiForSystem() / 96f : _canvas.Scale;
                m->MinTrack = new() { X = (int)(380 * s), Y = (int)(420 * s) };
                return 0;
            }
            case 0x83 when w != 0:                                  // no frame of its own; a maximized window sticks out past the screen, though
                if (Native.IsZoomed(h) != 0)
                {
                    var r = (Box*)l;
                    uint dpi = Native.GetDpiForWindow(h);
                    int edge = Native.GetSystemMetricsForDpi(32, dpi) + Native.GetSystemMetricsForDpi(92, dpi);
                    *r = new(r->Left + edge, r->Top + edge, r->Right - edge, r->Bottom - edge);
                }
                return 0;
            case 0x84: return Zone(x, y);
            case 0x86: return Native.DefWindowProcW(h, id, w, -1);  // otherwise Windows draws its old title bar
            case 0x2E0:
            {
                SetScale((uint)(w & 0xFFFF));
                var r = (Box*)l;
                Native.SetWindowPos(h, 0, r->Left, r->Top, r->Width, r->Height, 0x0014);
                Native.InvalidateRect(h, null, 0);
                Redraw();
                return 0;
            }
            case 0x200: Moved(x, y); return 0;
            case 0x2A3:
                _tracking = false;
                ShowTip(null);
                if (_view.Hot != null) { _view.Hot = null; Redraw(); }
                return 0;
            case 0x201: case 0x203: Pressed(x, y); return 0;
            case 0x202: Released(x, y); return 0;
            case 0x215: (_dragFrom, _pressed) = (-1, null); return 0;
            case 0x20A:
                ScrollTo(_scroll - (short)(w >> 16 & 0xFFFF) * _canvas.P(48) / 120);
                Spot at;
                at.X = x; at.Y = y;
                Native.ScreenToClient(h, &at);
                Moved(at.X, at.Y);
                return 0;
            case 0x20 when (l & 0xFFFF) == 1:
                Native.SetCursor(Native.LoadCursorW(0, _view.Hot != null && _view.Hits.Exists(i => i.Id == _view.Hot && i.Enabled) ? 32649 : 32512));
                return 1;
            case 0x100: return (int)w is 0x0D or 0x20 && (l & 1 << 30) != 0 || Key((int)w) ? 0 : null;   // a key held down presses a button only once
            case 0x3D when (int)l == -25: return Accessible.Answer(this, h, w, l);
            case 0x1A:
            {
                int animate = 1;
                Native.SystemParametersInfoW(0x1042, 0, &animate, 0);
                _view.Animate = animate != 0;
                Redraw();
                return 0;
            }
            case 0x16 when w != 0: SavePlace(); _stop.Cancel(); _wake.Set(); _follower?.Join(3000); return 0;   // Windows is shutting down
            case 0x10:
                if (!_quit && _settings.Tray && (_view.Resume || _view.Session && !_view.ClaudeLimits.NoSession) && _icon) { Hide(); return 0; }
                if (_launching)
                {
                    // Closing now would cut off a chat that is just being started.
                    if (!_closingSoon) { _closingSoon = true; Hide(false); CloseSoon(); }
                    return 0;
                }
                _stop.Cancel();
                _wake.Set();
                SavePlace();
                _closed = true;
                RemoveIcon();
                Native.DestroyWindow(h);
                return 0;
            case 0x02: Native.PostQuitMessage(0); return 0;
            default:
                if (id == _taskbarMade && id != 0) ShowIcon();   // Explorer was restarted
                return null;
        }
    }

    /// <summary>Which part of a window this point is, so Windows can move and resize it as usual.</summary>
    private nint Zone(int sx, int sy)
    {
        var p = new Spot { X = sx, Y = sy };
        Native.ScreenToClient(_window, &p);
        Box c;
        Native.GetClientRect(_window, &c);
        int edge = Native.IsZoomed(_window) != 0 ? 0 : _canvas.P(6);
        bool left = p.X < edge, right = p.X >= c.Right - edge, top = p.Y < edge, bottom = p.Y >= c.Bottom - edge;
        if (top) return left ? 13 : right ? 14 : 12;
        if (bottom) return left ? 16 : right ? 17 : 15;
        if (left) return 10;
        if (right) return 11;
        return p.Y < _canvas.P(52) && At(p.X, p.Y) is null ? 2 : 1;
    }
}
