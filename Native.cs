using System.Runtime.InteropServices;

[assembly: System.Runtime.CompilerServices.DisableRuntimeMarshalling]

namespace AgentTracker;

[StructLayout(LayoutKind.Sequential)]
public struct Box(int left, int top, int right, int bottom)
{
    public int Left = left, Top = top, Right = right, Bottom = bottom;
    public readonly int Width => Right - Left;
    public readonly int Height => Bottom - Top;
    public readonly bool Has(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
    public readonly Box Move(int dx, int dy) => new(Left + dx, Top + dy, Right + dx, Bottom + dy);
    public readonly Box Cut(Box o) => new(Math.Max(Left, o.Left), Math.Max(Top, o.Top), Math.Min(Right, o.Right), Math.Min(Bottom, o.Bottom));
    public readonly bool Empty => Right <= Left || Bottom <= Top;
}

[StructLayout(LayoutKind.Sequential)] public struct Spot { public int X, Y; }

/// <summary>The parts of Windows this app calls directly.</summary>
internal static unsafe partial class Native
{
    public const int QueryLimited = 0x1000;

    [StructLayout(LayoutKind.Sequential)] public struct Msg { public nint Window; public uint Id; public nint W, L; public uint Time; public Spot At; }
    [StructLayout(LayoutKind.Sequential)]
    public struct WindowClass { public uint Size, Style; public delegate* unmanaged<nint, uint, nint, nint, nint> Proc; public int ClassExtra, WindowExtra; public nint Instance, Icon, Cursor, Background; public char* Menu, Name; public nint SmallIcon; }
    [StructLayout(LayoutKind.Sequential)] public struct Paint { public nint Dc; public int Erase; public Box Area; public int Restore, Update; public fixed byte Reserved[32]; }
    [StructLayout(LayoutKind.Sequential)] public struct Placement { public int Length, Flags, Show; public Spot Min, Max; public Box Normal; }
    [StructLayout(LayoutKind.Sequential)] public struct MonitorInfo { public int Size; public Box Whole, Work; public int Flags; }
    [StructLayout(LayoutKind.Sequential)] public struct MinMax { public Spot Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack; }
    [StructLayout(LayoutKind.Sequential)] public struct Track { public int Size, Flags; public nint Window; public int Hover; }
    [StructLayout(LayoutKind.Sequential)] public struct Bitmap { public int Size, Width, Height; public short Planes, Bits; public int Compression, ImageSize, X, Y, Used, Important, Colors; }
    [StructLayout(LayoutKind.Sequential)] public struct Tool { public int Size, Flags; public nint Window; public nint Id; public Box Area; public nint Instance; public char* Text; public nint Param, Reserved; }
    [StructLayout(LayoutKind.Sequential)] public struct Throttle { public int Version, Control, State; }

    [StructLayout(LayoutKind.Sequential)]
    public struct NotifyIcon
    {
        public int Size; public nint Window; public uint Id, Flags, Message; public nint Icon; public fixed char Tip[128];
        public uint State, StateMask; public fixed char Info[256]; public uint Version; public fixed char InfoTitle[64]; public uint InfoFlags; public Guid Item; public nint BalloonIcon;
    }

    private const string User = "user32.dll", Gdi = "gdi32.dll", Kernel = "kernel32.dll", Dwm = "dwmapi.dll", Shell = "shell32.dll";

    [LibraryImport(Shell)] public static partial int Shell_NotifyIconW(uint what, NotifyIcon* i);
    [LibraryImport(User, StringMarshalling = StringMarshalling.Utf16)] public static partial uint RegisterWindowMessageW(string name);
    [LibraryImport(User)] public static partial nint CreatePopupMenu();
    [LibraryImport(User, StringMarshalling = StringMarshalling.Utf16)] public static partial int AppendMenuW(nint menu, uint flags, nint id, string? text);
    [LibraryImport(User)] public static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint h, nint area);
    [LibraryImport(User)] public static partial int DestroyMenu(nint menu);
    [LibraryImport(User)] public static partial int GetCursorPos(Spot* p);

    [LibraryImport(Kernel, SetLastError = true)] public static partial nint OpenProcess(int access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [LibraryImport(Kernel)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetProcessTimes(nint p, out long created, out long ended, out long kernel, out long user);
    [LibraryImport(Kernel)] public static partial int CloseHandle(nint h);
    [LibraryImport(Kernel)] public static partial nint GetModuleHandleW(nint name);
    [LibraryImport(Kernel)] public static partial nint GetCurrentThread();
    [LibraryImport(Kernel)] public static partial int SetThreadInformation(nint thread, int what, Throttle* info, int size);

    [LibraryImport(User)] public static partial ushort RegisterClassExW(WindowClass* c);
    [LibraryImport(User, StringMarshalling = StringMarshalling.Utf16)] public static partial nint CreateWindowExW(uint extra, string type, string? title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [LibraryImport(User)] public static partial nint DefWindowProcW(nint h, uint id, nint w, nint l);
    [LibraryImport(User)] public static partial int GetMessageW(Msg* m, nint h, uint from, uint to);
    [LibraryImport(User)] public static partial int TranslateMessage(Msg* m);
    [LibraryImport(User)] public static partial nint DispatchMessageW(Msg* m);
    [LibraryImport(User)] public static partial int PostMessageW(nint h, uint id, nint w, nint l);
    [LibraryImport(User)] public static partial nint SendMessageW(nint h, uint id, nint w, nint l);
    [LibraryImport(User)] public static partial void PostQuitMessage(int code);
    [LibraryImport(User)] public static partial int DestroyWindow(nint h);
    [LibraryImport(User)] public static partial int ShowWindow(nint h, int how);
    [LibraryImport(User)] public static partial int SetWindowPos(nint h, nint after, int x, int y, int w, int height, uint flags);
    [LibraryImport(User)] public static partial int SetForegroundWindow(nint h);
    [LibraryImport(User)] public static partial nint GetForegroundWindow();
    [LibraryImport(User)] public static partial int AllowSetForegroundWindow(int pid);
    [LibraryImport(User, StringMarshalling = StringMarshalling.Utf16)] public static partial nint FindWindowW(string type, string? title);
    [LibraryImport(User)] public static partial int IsIconic(nint h);
    [LibraryImport(User)] public static partial int IsZoomed(nint h);
    [LibraryImport(User)] public static partial int GetClientRect(nint h, Box* r);
    [LibraryImport(User)] public static partial int GetWindowRect(nint h, Box* r);
    [LibraryImport(User)] public static partial int ScreenToClient(nint h, Spot* p);
    [LibraryImport(User)] public static partial int ClientToScreen(nint h, Spot* p);
    [LibraryImport(User)] public static partial int InvalidateRect(nint h, Box* r, int erase);
    [LibraryImport(User)] public static partial nint BeginPaint(nint h, Paint* p);
    [LibraryImport(User)] public static partial int EndPaint(nint h, Paint* p);
    [LibraryImport(User)] public static partial nint SetTimer(nint h, nint id, uint ms, nint proc);
    [LibraryImport(User)] public static partial int KillTimer(nint h, nint id);
    [LibraryImport(User)] public static partial nint SetCapture(nint h);
    [LibraryImport(User)] public static partial int ReleaseCapture();
    [LibraryImport(User)] public static partial nint SetCursor(nint c);
    [LibraryImport(User)] public static partial nint LoadCursorW(nint instance, nint id);
    [LibraryImport(User)] public static partial nint LoadImageW(nint instance, nint id, uint type, int w, int h, uint flags);
    [LibraryImport(User)] public static partial int TrackMouseEvent(Track* t);
    [LibraryImport(User)] public static partial short GetKeyState(int key);
    [LibraryImport(User)] public static partial int GetSystemMetrics(int what);
    [LibraryImport(User)] public static partial int GetSystemMetricsForDpi(int what, uint dpi);
    [LibraryImport(User)] public static partial uint GetDpiForWindow(nint h);
    [LibraryImport(User)] public static partial uint GetDpiForSystem();
    [LibraryImport(User)] public static partial int SystemParametersInfoW(uint what, uint n, void* p, uint flags);
    [LibraryImport(User)] public static partial int GetWindowPlacement(nint h, Placement* p);
    [LibraryImport(User)] public static partial nint MonitorFromPoint(Spot p, uint flags);
    [LibraryImport(User)] public static partial nint MonitorFromWindow(nint h, uint flags);
    [LibraryImport(User)] public static partial int GetMonitorInfoW(nint m, MonitorInfo* i);
    [LibraryImport(User)] public static partial int FlashWindow(nint h, int invert);
    [LibraryImport(User)] public static partial int MessageBeep(uint type);
    [LibraryImport(User)] public static partial int DrawTextW(nint dc, char* text, int length, Box* r, uint format);

    [LibraryImport(Gdi)] public static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport(Gdi)] public static partial int DeleteDC(nint dc);
    [LibraryImport(Gdi)] public static partial nint CreateDIBSection(nint dc, Bitmap* info, uint usage, uint** bits, nint section, uint offset);
    [LibraryImport(Gdi)] public static partial nint SelectObject(nint dc, nint o);
    [LibraryImport(Gdi)] public static partial int DeleteObject(nint o);
    [LibraryImport(Gdi)] public static partial int BitBlt(nint to, int x, int y, int w, int h, nint from, int fx, int fy, uint how);
    [LibraryImport(Gdi)] public static partial int GdiFlush();
    [LibraryImport(Gdi)] public static partial int SetBkMode(nint dc, int mode);
    [LibraryImport(Gdi)] public static partial uint SetTextColor(nint dc, uint color);
    [LibraryImport(Gdi)] public static partial nint CreateRectRgn(int l, int t, int r, int b);
    [LibraryImport(Gdi)] public static partial int SelectClipRgn(nint dc, nint region);
    [LibraryImport(Gdi, StringMarshalling = StringMarshalling.Utf16)] public static partial nint CreateFontW(int h, int w, int esc, int ori, int weight, uint italic, uint underline, uint strike, uint charset, uint outp, uint clip, uint quality, uint pitch, string face);
    [LibraryImport(Gdi)] public static partial int GetTextFaceW(nint dc, int n, char* name);
    [LibraryImport(Gdi)] public static partial int TextOutW(nint dc, int x, int y, char* text, int n);
    [LibraryImport(Gdi)] public static partial int GetTextExtentPoint32W(nint dc, char* text, int n, Spot* size);

    [LibraryImport(Dwm)] public static partial int DwmExtendFrameIntoClientArea(nint h, Box* margins);
    [LibraryImport(Dwm)] public static partial int DwmSetWindowAttribute(nint h, int what, int* value, int size);
    [LibraryImport(Dwm)] public static partial int DwmGetWindowAttribute(nint h, int what, int* value, int size);
}
