using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace AgentTracker;

// Windows' accessibility interfaces, in the exact order Windows defines them.
[GeneratedComInterface, Guid("d6dd68d1-86fd-4332-8666-9abedea2d24c")]
internal partial interface IProvider
{
    int Options();
    nint Pattern(int id);
    ComVariant Property(int id);
    nint Host();
}

[GeneratedComInterface, Guid("f7063da8-8359-439c-9297-bbc5299a7d87")]
internal partial interface IFragment
{
    IFragment? Navigate(int direction);
    nint RuntimeId();
    Area Bounds();
    nint Roots();
    void SetFocus();
    IFragmentRoot Root();
}

[GeneratedComInterface, Guid("620ce2a5-ab8f-40a9-86cb-de3c75599b58")]
internal partial interface IFragmentRoot
{
    IFragment? FromPoint(double x, double y);
    IFragment? Focused();
}

[GeneratedComInterface, Guid("54fcb24b-e18e-47a2-b4d3-eccbe77599a2")] internal partial interface IInvoke { void Invoke(); }
[GeneratedComInterface, Guid("56d00bd0-c4f4-433c-a836-1a52a57e0892")] internal partial interface IToggle { void Toggle(); int State(); }
[GeneratedComInterface, Guid("2acad808-b2d4-452d-a407-91ff1ad167b2")] internal partial interface IChoice { void Select(); void Add(); void Remove(); int Selected(); nint Container(); }
[GeneratedComInterface, Guid("2360c714-4bf1-4b26-ba65-9b21316127eb")] internal partial interface IReveal { void ScrollIntoView(); }

[StructLayout(LayoutKind.Sequential)] internal struct Area { public double Left, Top, Width, Height; }

/// <summary>
/// Tells screen readers and other assistive programs what is in the window, since everything in it is drawn by hand.
/// Nothing here is loaded or run until such a program asks.
/// </summary>
internal static unsafe partial class Accessible
{
    private static readonly StrategyBasedComWrappers Com = new();
    private static MainWindow.Root? _root;

    public static nint Answer(MainWindow w, nint h, nint wp, nint lp) => UiaReturnRawElementProvider(h, wp, lp, Pointer(_root ??= new(w), typeof(IProvider).GUID) is var p && p != 0 ? p : 0);

    public static void FocusMoved(MainWindow w)
    {
        if (_root is null || UiaClientsAreListening() == 0 || _root.Focused() is not { } on) return;
        var p = Pointer(on, typeof(IProvider).GUID);
        UiaRaiseAutomationEvent(p, 20005);
        Marshal.Release(p);
    }

    /// <summary>A counted reference to one interface of an object, for Windows to release.</summary>
    public static nint Pointer(object o, Guid which)
    {
        var any = Com.GetOrCreateComInterfaceForObject(o, CreateComInterfaceFlags.None);
        Marshal.QueryInterface(any, in which, out var p);
        Marshal.Release(any);
        return p;
    }

    public static nint HostOf(nint window) { UiaHostProviderFromHwnd(window, out var p); return p; }

    public static nint Numbers(params int[] of)
    {
        var a = SafeArrayCreateVector(3, 0, (uint)of.Length);
        for (int i = 0; i < of.Length; i++) { int n = of[i]; SafeArrayPutElement(a, &i, &n); }
        return a;
    }

    private const string Uia = "uiautomationcore.dll", Ole = "oleaut32.dll";
    [LibraryImport(Uia)] private static partial nint UiaReturnRawElementProvider(nint h, nint w, nint l, nint provider);
    [LibraryImport(Uia)] private static partial int UiaHostProviderFromHwnd(nint h, out nint provider);
    [LibraryImport(Uia)] private static partial int UiaRaiseAutomationEvent(nint provider, int id);
    [LibraryImport(Uia)] private static partial int UiaClientsAreListening();
    [LibraryImport(Ole)] private static partial nint SafeArrayCreateVector(ushort type, int lower, uint count);
    [LibraryImport(Ole)] private static partial int SafeArrayPutElement(nint array, int* index, void* value);
}

public sealed unsafe partial class MainWindow
{
    // What a screen reader steps through: every control and every text that isn't part of one, from top to bottom.
    private List<(string Id, Hit? Hit, Item Item, bool Scrolls)> Parts()
    {
        var all = new List<(string, Hit?, Item, bool)>();
        foreach (var scrolls in new[] { false, true })
        {
            var some = _view.Hits.Where(h => h.Scrolls == scrolls).Select(h => (Id: h.Id, Hit: (Hit?)h, Item: default(Item), Scrolls: scrolls)).ToList();
            var texts = new Dictionary<string, int>();
            foreach (var t in (scrolls ? _view.Scroll : _view.Fixed).Where(i => i is { Shape: Shape.Text, InHit: false }))
            {
                var n = texts[t.Text!] = texts.GetValueOrDefault(t.Text!) + 1;
                some.Add(($"text{scrolls}{n}{t.Text}", null, t, scrolls));
            }
            all.AddRange(some.OrderBy(s => s.Hit?.Area.Top ?? s.Item.Y).ThenBy(s => s.Hit?.Area.Left ?? s.Item.X));
        }
        return all;
    }

    private Area ScreenArea(Box b, bool scrolls)
    {
        if (scrolls) b = b.Move(0, _view.Viewport.Top - _scroll).Cut(_view.Viewport);
        if (b.Empty) return default;
        var p = new Spot { X = b.Left, Y = b.Top };
        Native.ClientToScreen(_window, &p);
        return new() { Left = p.X, Top = p.Y, Width = b.Width, Height = b.Height };
    }

    [GeneratedComClass]
    internal sealed partial class Root(MainWindow w) : IProvider, IFragment, IFragmentRoot
    {
        private readonly Dictionary<string, Part> _parts = [];
        private int _next;
        public MainWindow Window => w;

        public Part Get(string id)
        {
            if (_parts.TryGetValue(id, out var p)) return p;
            // Texts with a running clock keep getting new names; forget the old ones now and then.
            if (_parts.Count > 1000) { var here = w.Parts().Select(x => x.Id).ToHashSet(); foreach (var k in _parts.Keys.Where(k => !here.Contains(k)).ToList()) _parts.Remove(k); }
            return _parts[id] = new(this, id, ++_next);
        }

        public int Options() => 0x22;   // answered here, always on the window's own thread
        public nint Pattern(int id) => 0;
        public ComVariant Property(int id) => default;   // the window's title and so on come from Windows
        public nint Host() => Accessible.HostOf(w._window);
        public IFragment? Navigate(int direction) => direction is 3 or 4 && w.Parts() is { Count: > 0 } all ? Get(direction == 3 ? all[0].Id : all[^1].Id) : null;
        public nint RuntimeId() => 0;
        public Area Bounds() => default;
        public nint Roots() => 0;
        public void SetFocus() { }
        IFragmentRoot IFragment.Root() => this;
        public IFragment? FromPoint(double x, double y)
        {
            foreach (var p in w.Parts())
                if (w.ScreenArea(p.Hit?.Area ?? p.Item.Area, p.Scrolls) is var a && x >= a.Left && x < a.Left + a.Width && y >= a.Top && y < a.Top + a.Height) return Get(p.Id);
            return this;
        }
        public IFragment? Focused() => w._view.Focus is { } f ? Get(f) : null;
    }

    [GeneratedComClass]
    internal sealed partial class Part(Root root, string id, int number) : IProvider, IFragment, IInvoke, IToggle, IChoice, IReveal
    {
        private MainWindow W => root.Window;
        private (string Id, Hit? Hit, Item Item, bool Scrolls)? Now => W.Parts() is var all && all.FindIndex(p => p.Id == id) is >= 0 and var i ? all[i] : null;

        public int Options() => 0x22;
        public nint Pattern(int which)
        {
            var wanted = (which, Now?.Hit?.Role) switch
            {
                (10000, Role.Button) => typeof(IInvoke).GUID, (10015, Role.Switch) => typeof(IToggle).GUID,
                (10010, Role.Choice) => typeof(IChoice).GUID, (10017, _) => typeof(IReveal).GUID, _ => default
            };
            return wanted == default ? 0 : Accessible.Pointer(this, wanted);
        }

        public ComVariant Property(int which)
        {
            if (Now is not { } p) return default;
            bool shown = W.ScreenArea(p.Hit?.Area ?? p.Item.Area, p.Scrolls).Width > 0;
            return which switch
            {
                30003 => ComVariant.Create(p.Hit?.Role switch { null => 50020, Role.Button => 50000, Role.Switch => 50002, _ => 50013 }),
                30005 => ComVariant.Create(p.Hit?.Name ?? p.Item.Text!),
                30013 when p.Hit?.Tip is { } tip => ComVariant.Create(tip),
                30008 => ComVariant.Create(W._view.Focus == id),
                30009 => ComVariant.Create(p.Hit is { Enabled: true }),
                30010 => ComVariant.Create(p.Hit?.Enabled ?? true),
                30016 or 30017 => ComVariant.Create(true),
                30022 => ComVariant.Create(!shown),
                _ => default
            };
        }
        public nint Host() => 0;

        public IFragment? Navigate(int direction)
        {
            if (direction == 0) return root;
            if (direction is not (1 or 2)) return null;
            var all = W.Parts();
            int at = all.FindIndex(p => p.Id == id) + (direction == 1 ? 1 : -1);
            return at >= 0 && at < all.Count ? root.Get(all[at].Id) : null;
        }
        public nint RuntimeId() => Accessible.Numbers(3, number);
        public Area Bounds() => Now is { } p ? W.ScreenArea(p.Hit?.Area ?? p.Item.Area, p.Scrolls) : default;
        public nint Roots() => 0;
        public void SetFocus() { if (Now?.Hit is { } h) W.FocusOn(h); }
        public IFragmentRoot Root() => root;

        // Carried out after the answer, because the action may take a while or close the window.
        private void Act() { if (Now?.Hit is { Enabled: true } h) W.Post(h.Act); }
        public void Invoke() => Act();
        public void Toggle() => Act();
        public int State() => Now?.Hit?.On == true ? 1 : 0;
        public void Select() => Act();
        public void Add() => Act();
        public void Remove() { }
        public int Selected() => Now?.Hit?.On == true ? 1 : 0;
        public nint Container() => 0;
        public void ScrollIntoView() { if (Now is { } p) W.Reveal(p.Hit?.Area ?? p.Item.Area, p.Scrolls); }
    }
}
