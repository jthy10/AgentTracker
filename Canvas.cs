namespace AgentTracker;

public enum Face : byte { Small, SmallBold, Body, BodyBold, Prompt, Figure, Title, Total, Icon9, Icon12, Icon14 }
public enum Shape : byte { Text, Round, Dot, Ring, Check, Outline, Light }

/// <summary>One thing to draw. Two pictures are compared item by item, so only what differs is drawn again.</summary>
public readonly record struct Item(Shape Shape, int X, int Y, int W, int H, uint Color, float Extra = 0, string? Text = null, Face Face = 0, uint Format = 0, bool InHit = false)
{
    public Box Area => new(X, Y, X + W, Y + H);
}

/// <summary>Fonts, text measuring and painting. Shapes are drawn by hand into a bitmap that only lives while it is being painted.</summary>
public sealed unsafe class Canvas : IDisposable
{
    public const uint Bg = 0x14171C, Card = 0x1D2128, Hover = 0x272C35, Line = 0x343A46, Text = 0xECEEF2, Muted = 0xA0A8B6, Faint = 0x697283,
        Working = 0x6CB0FF, Done = 0x5FBF8F, NeedsYou = 0xF2B65C;

    public const uint Wrap = 0x10, OneLine = 0x20, Right = 0x2, Center = 0x1, Ellipsis = 0x8000;
    /// <summary>Gives every digit the same width, so a running clock doesn't wobble.</summary>
    public const uint Even = 0x10000000;
    private const uint NoPrefix = 0x800, Measure = 0x400, WholeLines = 0x2000;

    private readonly nint _dc = Native.CreateCompatibleDC(0);
    private readonly nint[] _fonts = new nint[11];
    private readonly int[] _heights = new int[11];

    public float Scale { get; }
    public int P(double dip) => (int)Math.Round(dip * Scale);

    public Canvas(float scale) => Scale = scale;

    private nint Font(Face f)
    {
        ref var font = ref _fonts[(int)f];
        if (font != 0) return font;
        var (size, weight) = f switch
        {
            Face.Small => (12, 400), Face.SmallBold => (12, 600), Face.Body => (13, 400), Face.BodyBold => (13, 600), Face.Prompt => (14, 400),
            Face.Figure => (15, 600), Face.Title => (17, 600), Face.Total => (22, 600), Face.Icon9 => (9, 400), Face.Icon12 => (12, 400), _ => (14, 400)
        };
        string[] names = f >= Face.Icon9 ? ["Segoe Fluent Icons", "Segoe MDL2 Assets"]
            : [(f is Face.Title or Face.Total ? "Segoe UI Variable Display" : "Segoe UI Variable Text") + (weight == 600 ? " Semibold" : ""), weight == 600 ? "Segoe UI Semibold" : "Segoe UI"];
        var got = stackalloc char[64];
        foreach (var name in names)
        {
            if (font != 0) Native.DeleteObject(font);
            font = Native.CreateFontW(-P(size), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, f >= Face.Icon9 ? 4u : 5u, 0, name);
            Native.SelectObject(_dc, font);
            Native.GetTextFaceW(_dc, 64, got);
            if (new string(got) == name) break;   // otherwise Windows picked a stand-in
        }
        return font;
    }

    public int Height(Face f)
    {
        ref var h = ref _heights[(int)f];
        if (h == 0) h = Size("Ag", f).Y;
        return h;
    }

    public int Width(string text, Face f) => text.Length == 0 ? 0 : Size(text, f).X;

    /// <summary>The width of a text whose digits all take the same room.</summary>
    public int EvenWidth(string text, Face f)
    {
        int w = 0;
        foreach (var c in text) w += Advance(c, f);
        return w;
    }

    private readonly Dictionary<(char, Face), int> _advances = [];
    private int Advance(char c, Face f) => char.IsAsciiDigit(c) ? Glyph('0', f) : Glyph(c, f);
    private int Glyph(char c, Face f)
    {
        if (!_advances.TryGetValue((c, f), out var w)) _advances[(c, f)] = w = Size(c.ToString(), f).X;
        return w;
    }

    // Most texts stay the same from one second to the next, so their sizes are remembered.
    private readonly Dictionary<(string, Face, int), Spot> _sizes = [];

    private Spot Size(string text, Face f)
    {
        if (_sizes.TryGetValue((text, f, 0), out var known)) return known;
        Native.SelectObject(_dc, Font(f));
        Spot s;
        fixed (char* p = text) Native.GetTextExtentPoint32W(_dc, p, text.Length, &s);
        Remember(text, f, 0, s);
        return s;
    }

    /// <summary>How tall a text is when it is wrapped at this width.</summary>
    public int Height(string text, Face f, int width)
    {
        if (text.Length == 0) return Height(f);
        if (_sizes.TryGetValue((text, f, width), out var known)) return known.Y;
        Native.SelectObject(_dc, Font(f));
        var r = new Box(0, 0, width, 0);
        fixed (char* p = text) Native.DrawTextW(_dc, p, text.Length, &r, Wrap | NoPrefix | Measure);
        Remember(text, f, width, new() { Y = r.Height });
        return r.Height;
    }

    private void Remember(string text, Face f, int width, Spot size)
    {
        if (_sizes.Count >= 600) _sizes.Clear();
        _sizes[(text, f, width)] = size;
    }

    // ---- painting ----

    private uint* _bits;
    private int _w, _h, _ox, _oy;
    private Box _clip;

    /// <summary>Starts a picture of one part of the window.</summary>
    public nint Begin(Box part, out nint dc)
    {
        (_w, _h, _ox, _oy) = (part.Width, part.Height, part.Left, part.Top);
        var info = new Native.Bitmap { Size = 40, Width = _w, Height = -_h, Planes = 1, Bits = 32 };
        uint* bits;
        var bitmap = Native.CreateDIBSection(_dc, &info, 0, &bits, 0, 0);
        if (bitmap == 0) throw new OutOfMemoryException();
        _bits = bits;
        _before = Native.SelectObject(_dc, bitmap);
        Native.SetBkMode(_dc, 1);
        new Span<uint>(bits, _w * _h).Fill(Bg | 0xFF000000);
        dc = _dc;
        return bitmap;
    }
    private nint _before;

    /// <summary>Text drawing leaves holes in the alpha channel, which would show through at the window's edge.</summary>
    public void Seal()
    {
        Native.GdiFlush();
        foreach (ref var p in new Span<uint>(_bits, _w * _h)) p |= 0xFF000000;
    }

    public ReadOnlySpan<uint> Pixels => new(_bits, _w * _h);

    public void End(nint bitmap) { Native.SelectObject(_dc, _before); Native.DeleteObject(bitmap); _bits = null; }

    /// <param name="visible">The part of the window these items may touch.</param>
    /// <param name="light">How bright the breathing lights are right now.</param>
    public void Draw(List<Item> items, Box visible, int dy, float light)
    {
        _clip = visible.Move(-_ox, -_oy).Cut(new(0, 0, _w, _h));
        if (_clip.Empty) return;
        Native.GdiFlush();
        // Text never lies under a shape, so all the shapes can go first.
        foreach (var i in items) if (i.Shape != Shape.Text && Shown(i)) Draw(i, i.X - _ox, i.Y - dy - _oy, light);
        var region = Native.CreateRectRgn(_clip.Left, _clip.Top, _clip.Right, _clip.Bottom);
        Native.SelectClipRgn(_dc, region);
        foreach (var i in items)
        {
            if (i.Shape != Shape.Text || !Shown(i)) continue;
            Native.SelectObject(_dc, Font(i.Face));
            Native.SetTextColor(_dc, (i.Color & 0xFF) << 16 | i.Color & 0xFF00 | i.Color >> 16 & 0xFF);
            var r = new Box(i.X, i.Y, i.X + i.W, i.Y + i.H).Move(-_ox, -dy - _oy);
            if ((i.Format & Even) != 0 && EvenWidth(i.Text!, i.Face) is var even && even <= i.W + 1)
            {
                Native.SelectObject(_dc, Font(i.Face));
                int x = (i.Format & Right) != 0 ? r.Right - even : r.Left;
                foreach (var c in i.Text!)
                {
                    int room = Advance(c, i.Face);
                    char one = c;
                    Native.TextOutW(_dc, x + (room - Glyph(c, i.Face)) / 2, r.Top, &one, 1);
                    x += room;
                }
                continue;
            }
            fixed (char* p = i.Text) Native.DrawTextW(_dc, p, i.Text!.Length, &r, i.Format & ~Even | NoPrefix | ((i.Format & Wrap) != 0 ? WholeLines : 0));
        }
        Native.SelectClipRgn(_dc, 0);
        Native.DeleteObject(region);

        bool Shown(in Item i) => !i.Area.Move(-_ox, -dy - _oy).Cut(_clip).Empty;
    }

    private void Draw(in Item i, float x, float y, float light)
    {
        float r = i.W / 2f, u = Scale;
        switch (i.Shape)
        {
            case Shape.Round: Round(x, y, i.W, i.H, i.Extra * u, i.Color); break;
            case Shape.Dot: Round(x, y, i.W, i.H, r, i.Color); break;
            case Shape.Light: Round(x, y, i.W, i.H, r, Mix(Card, i.Color, light)); break;
            case Shape.Ring: Each(i, x, y, (px, py) => MathF.Abs(MathF.Sqrt((px - r) * (px - r) + (py - r) * (py - r)) - r + 0.75f * u) - 0.75f * u); break;
            case Shape.Outline: { float w = i.W, h = i.H, c = i.Extra * u; Each(i, x, y, (px, py) => MathF.Abs(Edge(px, py, w, h, c) + 0.5f * u) - 0.5f * u); break; }
            case Shape.Check:
                Each(i, x, y, (px, py) => MathF.Min(Stroke(px / u, py / u, 3.5f, 7.2f, 6, 9.7f), Stroke(px / u, py / u, 6, 9.7f, 10.5f, 4.8f)) * u - 0.8f * u);
                break;
        }
    }

    // Shapes are described by the distance to their edge, which gives smooth edges for free.
    private static float Edge(float px, float py, float w, float h, float r)
    {
        float qx = MathF.Abs(px - w / 2) - w / 2 + r, qy = MathF.Abs(py - h / 2) - h / 2 + r;
        float ox = MathF.Max(qx, 0), oy = MathF.Max(qy, 0);
        return MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(qx, qy), 0) - r;
    }

    private static float Stroke(float px, float py, float ax, float ay, float bx, float by)
    {
        float dx = bx - ax, dy = by - ay, t = Math.Clamp(((px - ax) * dx + (py - ay) * dy) / (dx * dx + dy * dy), 0, 1);
        float ex = px - ax - t * dx, ey = py - ay - t * dy;
        return MathF.Sqrt(ex * ex + ey * ey);
    }

    private void Each(in Item i, float x, float y, Func<float, float, float> distance)
    {
        for (int py = Math.Max(_clip.Top, (int)y); py < Math.Min(_clip.Bottom, (int)y + i.H); py++)
            for (int px = Math.Max(_clip.Left, (int)x); px < Math.Min(_clip.Right, (int)x + i.W); px++)
                Blend(px, py, i.Color, 0.5f - distance(px + 0.5f - x, py + 0.5f - y));
    }

    private void Round(float x, float y, float w, float h, float r, uint color)
    {
        if (w <= 0 || h <= 0) return;
        r = Math.Min(r, Math.Min(w, h) / 2);
        int left = Math.Max(_clip.Left, (int)MathF.Floor(x)), right = Math.Min(_clip.Right, (int)MathF.Ceiling(x + w));
        // Away from the corners a row is one plain stretch.
        int from = Math.Clamp((int)MathF.Ceiling(x + r + 1), left, Math.Max(left, right)), to = Math.Clamp((int)MathF.Floor(x + w - r - 1), from, Math.Max(from, right));
        for (int py = Math.Max(_clip.Top, (int)y); py < Math.Min(_clip.Bottom, (int)MathF.Ceiling(y + h)); py++)
        {
            for (int px = left; px < from; px++) Blend(px, py, color, 0.5f - Edge(px + 0.5f - x, py + 0.5f - y, w, h, r));
            for (int px = to; px < right; px++) Blend(px, py, color, 0.5f - Edge(px + 0.5f - x, py + 0.5f - y, w, h, r));
            if (to > from) new Span<uint>(_bits + (long)py * _w + from, to - from).Fill(color);
        }
    }

    private void Blend(int px, int py, uint color, float cover)
    {
        if (cover <= 0) return;
        ref var p = ref _bits[(long)py * _w + px];
        p = cover >= 1 ? color : Mix(p, color, cover);
    }

    public static uint Mix(uint a, uint b, float t)
    {
        uint One(int shift) => (uint)MathF.Round((a >> shift & 0xFF) + ((float)(b >> shift & 0xFF) - (a >> shift & 0xFF)) * t) << shift;
        return One(16) | One(8) | One(0);
    }

    public void Dispose()
    {
        Native.DeleteDC(_dc);
        foreach (var f in _fonts) if (f != 0) Native.DeleteObject(f);
    }
}
