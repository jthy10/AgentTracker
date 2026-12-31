namespace AgentTracker;

/// <summary>The icon near the clock: it keeps the app reachable while its window is hidden, and shows notifications.</summary>
public sealed unsafe partial class MainWindow
{
    private const uint Add = 0, Change = 1, Remove = 2;
    private uint _taskbarMade;
    private bool _icon;
    private nint _iconPicture;

    private Native.NotifyIcon Icon(uint flags) => new() { Size = sizeof(Native.NotifyIcon), Window = _window, Id = 1, Flags = flags };

    private void ShowIcon()
    {
        if (_iconPicture == 0) _iconPicture = Native.LoadImageW(Native.GetModuleHandleW(0), 32512, 1, Native.GetSystemMetrics(49), Native.GetSystemMetrics(50), 0);
        var i = Icon(1 | 2 | 4);
        (i.Message, i.Icon) = (WmTray, _iconPicture);
        Put("Agent Tracker", i.Tip, 128);
        _icon = Native.Shell_NotifyIconW(Add, &i) != 0 || Native.Shell_NotifyIconW(Change, &i) != 0;
    }

    private void RemoveIcon() { var i = Icon(0); Native.Shell_NotifyIconW(Remove, &i); }

    /// <summary>Shows a Windows notification. A click on it opens the window.</summary>
    private void Notify(string title, string text)
    {
        if (!_icon) return;
        var i = Icon(0x10);
        Put(title, i.InfoTitle, 64);
        Put(text, i.Info, 256);
        i.InfoFlags = 0x80;   // not while the person doesn't want to be disturbed
        Native.Shell_NotifyIconW(Change, &i);
    }

    private static void Put(string text, char* to, int room)
    {
        text = text.Length < room ? text : text[..(room - 2)] + "…";
        text.CopyTo(new Span<char>(to, room));
    }

    private void Hide(bool tell = true)
    {
        ShowTip(null);
        SavePlace();
        _hidden = true;
        Native.ShowWindow(_window, 0);
        // Nothing moves out of sight, so nothing needs to wake up for it.
        Native.KillTimer(_window, LightTimer); Native.KillTimer(_window, FadeTimer);
        _breathing = _fading = false;
        if (!tell || _settings.TrayTold) return;
        _settings.TrayTold = true;
        Notify("Agent Tracker is still running", "It keeps going here so chats can continue by themselves. Right-click the icon to close it.");
    }

    private void Reappear()
    {
        if (_closingSoon) return;
        if (_hidden) { _hidden = false; Native.ShowWindow(_window, 5); }
        if (Native.IsIconic(_window) != 0) Native.ShowWindow(_window, 9);
        Native.SetForegroundWindow(_window);
        Redraw();
        Native.InvalidateRect(_window, null, 0);
    }

    private void IconMenu()
    {
        Spot at;
        Native.GetCursorPos(&at);
        var menu = Native.CreatePopupMenu();
        Native.AppendMenuW(menu, 0, 1, "Open");
        Native.AppendMenuW(menu, 0, 2, "Exit");
        Native.SetForegroundWindow(_window);   // otherwise the menu stays open after a click elsewhere
        int picked = Native.TrackPopupMenuEx(menu, 0x100 | 0x2, at.X, at.Y, _window, 0);
        Native.DestroyMenu(menu);
        if (picked == 1) Reappear(); else if (picked == 2) Exit();
    }
}
