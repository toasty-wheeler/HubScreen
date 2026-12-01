using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace HubScreen;

/// <summary>Colours shared with MagicMouseNative / DS4-Native (iOS-style greys, Windows accent).</summary>
public sealed record Palette(Color Bg, Color Card, Color Text, Color Subtext, Color Line, Color Hover,
                             Color SwitchOff, Color Segment, Color SegmentOn, Color Shadow);

public static class Theme
{
    static Color C(int a, int r, int g, int b) => Color.FromArgb(a, r, g, b);

    public static readonly Palette Light = new(
        C(255, 242, 242, 247), C(215, 255, 255, 255), C(255, 28, 28, 30), C(255, 110, 110, 115),
        C(255, 229, 229, 234), C(255, 236, 236, 241), C(255, 214, 214, 219), C(255, 229, 229, 234),
        C(255, 255, 255, 255), C(40, 0, 0, 0));

    public static readonly Palette Dark = new(
        C(255, 28, 28, 30), C(200, 44, 44, 46), C(255, 242, 242, 247), C(255, 152, 152, 157),
        C(255, 58, 58, 60), C(255, 58, 58, 60), C(255, 72, 72, 74), C(255, 58, 58, 60),
        C(255, 99, 99, 102), C(90, 0, 0, 0));

    public static readonly Color Green = C(255, 52, 199, 89), Yellow = C(255, 255, 204, 0),
        Orange = C(255, 255, 149, 0), Red = C(255, 255, 59, 48), White = Color.White;

    /// <summary>Per-port colours used in the power card and chart.</summary>
    public static readonly Color[] Ports = [C(255, 255, 159, 10), C(255, 48, 209, 158), C(255, 191, 90, 242)];

    public static Color Accent = C(255, 10, 132, 255);
    public static Color SwitchOn = Green;
    public static bool IsDark = true;
    public static Palette P => IsDark ? Dark : Light;

    /// <summary>Switches and highlights take Windows' accent colour, like the other apps.</summary>
    public static void LoadAccent()
    {
        if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "AccentColor", null) is int abgr)
        {
            Accent = Color.FromArgb(255, abgr & 0xFF, (abgr >> 8) & 0xFF, (abgr >> 16) & 0xFF);
            SwitchOn = Accent;
        }
        else
        {
            Accent = C(255, 10, 132, 255);
            SwitchOn = Green;
        }
    }

    public static bool SystemDark() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                          "AppsUseLightTheme", 1) is int v && v == 0;

    public static Color Mix(Color a, Color b, float t)
    {
        int M(int x, int y) => (int)(x + (y - x) * t + 0.5f);
        return Color.FromArgb(M(a.A, b.A), M(a.R, b.R), M(a.G, b.G), M(a.B, b.B));
    }

    public static Color WithAlpha(Color c, int a) => Color.FromArgb(Compat.Clamp(a, 0, 255), c.R, c.G, c.B);

    /// <summary>Text on the accent colour: white, or near-black on a light accent.</summary>
    public static Color OnAccent()
    {
        float luma = 0.2126f * Accent.R + 0.7152f * Accent.G + 0.0722f * Accent.B;
        return luma > 165 ? C(255, 28, 28, 30) : White;
    }
}

public sealed class Fonts : IDisposable
{
    public readonly Font Title, Body, Caption, Section, Big, Huge, Icon, IconBig, Glyph, Tiny;

    public Fonts(float s)
    {
        Title = new Font("Segoe UI Semibold", 20 * s, GraphicsUnit.Pixel);
        Body = new Font("Segoe UI", 14 * s, GraphicsUnit.Pixel);
        Caption = new Font("Segoe UI", 12 * s, GraphicsUnit.Pixel);
        Section = new Font("Segoe UI Semibold", 12 * s, GraphicsUnit.Pixel);
        Big = new Font("Segoe UI Semibold", 17 * s, GraphicsUnit.Pixel);
        Huge = new Font("Segoe UI Semibold", 32 * s, GraphicsUnit.Pixel);
        Icon = new Font("Segoe MDL2 Assets", 15 * s, GraphicsUnit.Pixel);
        IconBig = new Font("Segoe MDL2 Assets", 28 * s, GraphicsUnit.Pixel);
        Glyph = new Font("Segoe MDL2 Assets", 10 * s, GraphicsUnit.Pixel);
        Tiny = new Font("Segoe UI Semibold", 10 * s, GraphicsUnit.Pixel);
    }

    public void Dispose()
    {
        foreach (var f in new[] { Title, Body, Caption, Section, Big, Huge, Icon, IconBig, Glyph, Tiny }) f.Dispose();
    }
}

/// <summary>Segoe MDL2 Assets glyphs.</summary>
public static class Glyphs
{
    public const string Settings = "", Add = "", Folder = "", Chevron = "",
        Check = "", Close = "", Usb = "", Bolt = "",
        Search = "\uE721", Key = "\uE8D7", Back = "\uE72B", Open = "\uE8A7",
        Pin = "", Pinned = "", Sun = "", Moon = "";
}

public static class Gfx
{
    static readonly Dictionary<(StringAlignment, StringAlignment), StringFormat> formats = [];

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillRound(Graphics g, RectangleF r, float radius, Color c)
    {
        if (c.A == 0 || r.Width <= 0 || r.Height <= 0) return;
        using var p = Round(r, radius);
        using var b = new SolidBrush(c);
        g.FillPath(b, p);
    }

    public static void StrokeRound(Graphics g, RectangleF r, float radius, Color c, float width, bool dashed = false)
    {
        using var p = Round(r, radius);
        using var pen = new Pen(c, width);
        if (dashed) pen.DashPattern = [4f, 3f];
        g.DrawPath(pen, p);
    }

    public static void Text(Graphics g, string s, Font f, Color c, RectangleF r,
                            StringAlignment h = StringAlignment.Near, StringAlignment v = StringAlignment.Center)
    {
        if (!formats.TryGetValue((h, v), out var fmt))
        {
            fmt = new StringFormat(StringFormatFlags.NoWrap) { Alignment = h, LineAlignment = v, Trimming = StringTrimming.EllipsisCharacter };
            formats[(h, v)] = fmt;
        }
        using var b = new SolidBrush(c);
        g.DrawString(s, f, b, r, fmt);
    }

    /// <summary>Soft glow: colour at the centre fading to transparent at the edge of the ellipse.</summary>
    public static void Glow(Graphics g, float cx, float cy, float rx, float ry, Color c)
    {
        if (c.A == 0 || rx < 1 || ry < 1) return;
        using var p = new GraphicsPath();
        p.AddEllipse(cx - rx, cy - ry, rx * 2, ry * 2);
        using var b = new PathGradientBrush(p) { CenterColor = c, SurroundColors = [Theme.WithAlpha(c, 0)] };
        g.FillPath(b, p);
    }
}
