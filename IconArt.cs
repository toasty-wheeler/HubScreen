using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace HubScreen;

/// <summary>
/// The app icon: the hub's white frame (notched top and bottom edges, recessed screen)
/// with "HubScreen" on its screen. Drawn in code so every size stays sharp; small sizes
/// drop the text for a lit screen. HUBSCREEN_EXPORT_ICONS=&lt;dir&gt; writes the .ico and PNGs.
/// </summary>
public static class IconArt
{
    /// <summary>Outline of the frame in a box of the device's proportions.</summary>
    static GraphicsPath Frame(RectangleF r)
    {
        float w = r.Width, h = r.Height;
        float lug = w * 0.215f, slope = w * 0.055f, notchTop = h * 0.10f, notchBot = h * 0.095f;
        float rad = Math.Max(0.5f, w * 0.035f);
        var p = new GraphicsPath();
        void Corner(float x, float y, float start) => p.AddArc(x, y, rad * 2, rad * 2, start, 90);

        // top edge, left to right, dipping between the two lugs
        Corner(r.X, r.Y, 180);
        p.AddLine(r.X + rad, r.Y, r.X + lug, r.Y);
        p.AddLine(r.X + lug, r.Y, r.X + lug + slope, r.Y + notchTop);
        p.AddLine(r.X + lug + slope, r.Y + notchTop, r.Right - lug - slope, r.Y + notchTop);
        p.AddLine(r.Right - lug - slope, r.Y + notchTop, r.Right - lug, r.Y);
        Corner(r.Right - rad * 2, r.Y, 270);
        // right side and bottom edge, right to left
        Corner(r.Right - rad * 2, r.Bottom - rad * 2, 0);
        p.AddLine(r.Right - rad, r.Bottom, r.Right - lug, r.Bottom);
        p.AddLine(r.Right - lug, r.Bottom, r.Right - lug - slope, r.Bottom - notchBot);
        p.AddLine(r.Right - lug - slope, r.Bottom - notchBot, r.X + lug + slope, r.Bottom - notchBot);
        p.AddLine(r.X + lug + slope, r.Bottom - notchBot, r.X + lug, r.Bottom);
        Corner(r.X, r.Bottom - rad * 2, 90);
        p.CloseFigure();
        return p;
    }

    static GraphicsPath Round(RectangleF r, float radius) => Gfx.Round(r, radius);

    public static void Draw(Graphics g, float size, bool shadow = true)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        bool tiny = size < 40;

        // the device is about 1.68:1
        float w = size * (tiny ? 0.98f : 0.92f), h = w / 1.68f;
        var dev = new RectangleF((size - w) / 2, (size - h) / 2 - (shadow && !tiny ? size * 0.02f : 0), w, h);

        if (shadow && !tiny)
        {
            using var sp = Frame(new RectangleF(dev.X, dev.Y + size * 0.035f, dev.Width, dev.Height));
            using var sb = new PathGradientBrush(sp)
            {
                CenterColor = Color.FromArgb(90, 0, 0, 0),
                SurroundColors = [Color.FromArgb(0, 0, 0, 0)],
                FocusScales = new PointF(0.85f, 0.7f),
            };
            g.FillPath(sb, sp);
        }

        using (var frame = Frame(dev))
        {
            using var fill = new LinearGradientBrush(dev, Color.FromArgb(250, 251, 253), Color.FromArgb(214, 220, 227), 90f);
            g.FillPath(fill, frame);
            using var edge = new Pen(Color.FromArgb(tiny ? 150 : 110, 120, 128, 138), Math.Max(1f, size / 256f));
            g.DrawPath(edge, frame);
        }

        // recessed rim, then the screen
        float mx = w * 0.13f;
        var rim = new RectangleF(dev.X + mx - w * 0.016f, dev.Y + h * 0.15f, w - 2 * mx + w * 0.032f, h * 0.70f);
        var screen = RectangleF.Inflate(rim, -w * 0.016f, -w * 0.016f);
        if (tiny) { rim = RectangleF.Inflate(rim, w * 0.02f, w * 0.02f); screen = RectangleF.Inflate(rim, -1, -1); }
        using (var rp = Round(rim, w * 0.012f))
        using (var rb = new LinearGradientBrush(rim, Color.FromArgb(206, 212, 219), Color.FromArgb(240, 243, 246), 90f))
            g.FillPath(rb, rp);
        using (var scr = Round(screen, w * 0.008f))
        {
            using var sb = new LinearGradientBrush(screen, Color.FromArgb(24, 26, 32), Color.FromArgb(4, 5, 8), 90f);
            g.FillPath(sb, scr);

            var state = g.Save();
            g.SetClip(scr, CombineMode.Intersect);
            // soft blue light from the panel
            using (var glow = new GraphicsPath())
            {
                var gr = RectangleF.Inflate(screen, screen.Width * 0.1f, screen.Height * 0.25f);
                glow.AddEllipse(gr);
                using var gb = new PathGradientBrush(glow)
                {
                    CenterColor = Color.FromArgb(tiny ? 200 : 90, 40, 140, 255),
                    SurroundColors = [Color.FromArgb(0, 40, 140, 255)],
                };
                g.FillPath(gb, glow);
            }
            if (size >= 64) DrawName(g, screen, size);
            else
            {
                // a lit bar stands in for the name when there is no room for letters
                float bh = Math.Max(1.5f, screen.Height * 0.22f);
                using var b = new SolidBrush(Color.FromArgb(235, 245, 255));
                g.FillRectangle(b, screen.X + screen.Width * 0.18f, screen.Y + (screen.Height - bh) / 2, screen.Width * 0.64f, bh);
            }
            // glass sheen across the top
            if (size >= 64)
            {
                using var sheen = new LinearGradientBrush(screen, Color.FromArgb(28, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f);
                g.FillRectangle(sheen, screen.X, screen.Y, screen.Width, screen.Height * 0.45f);
            }
            g.Restore(state);
        }
    }

    static void DrawName(Graphics g, RectangleF screen, float size)
    {
        const string name = "HubScreen";
        using var fmt = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        // fit the name to 82% of the screen width
        float em = screen.Height * 0.5f;
        using (var probe = new Font("Segoe UI Semibold", em, GraphicsUnit.Pixel))
        {
            var sz = g.MeasureString(name, probe, PointF.Empty, fmt);
            em = Math.Min(em, em * screen.Width * 0.82f / sz.Width);
        }
        using var font = new Font("Segoe UI Semibold", em, GraphicsUnit.Pixel);
        var rc = new RectangleF(screen.X, screen.Y + em * 0.04f, screen.Width, screen.Height);
        if (size >= 96)
        {
            using var halo = new SolidBrush(Color.FromArgb(70, 60, 160, 255));
            float o = Math.Max(1, size / 200f);
            foreach (var (dx, dy) in new[] { (-o, 0f), (o, 0f), (0f, -o), (0f, o) })
                g.DrawString(name, font, halo, new RectangleF(rc.X + dx, rc.Y + dy, rc.Width, rc.Height), fmt);
        }
        using var tb = new LinearGradientBrush(screen, Color.White, Color.FromArgb(190, 225, 255), 90f);
        g.DrawString(name, font, tb, rc, fmt);
    }

    public static Bitmap Render(int size, bool shadow = true)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        Draw(g, size, shadow);
        return bmp;
    }

    /// <summary>Window and tray icon at the given pixel size.</summary>
    public static Icon MakeIcon(int size)
    {
        using var bmp = Render(size, shadow: false);
        var h = bmp.GetHicon();
        using var tmp = Icon.FromHandle(h);
        var icon = (Icon)tmp.Clone();
        DestroyIcon(h);
        return icon;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr h);

    /// <summary>Writes a multi-size .ico (PNG entries) plus large PNGs.</summary>
    public static void Export(string dir)
    {
        Directory.CreateDirectory(dir);
        int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
        var pngs = sizes.Select(s =>
        {
            using var bmp = Render(s, shadow: s >= 64);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }).ToList();
        using (var fs = File.Create(Path.Combine(dir, "HubScreen.ico")))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write((short)0); bw.Write((short)1); bw.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                bw.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                bw.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                bw.Write((byte)0); bw.Write((byte)0);
                bw.Write((short)1); bw.Write((short)32);
                bw.Write(pngs[i].Length); bw.Write(offset);
                offset += pngs[i].Length;
            }
            foreach (var p in pngs) bw.Write(p);
        }
        foreach (int s in new[] { 512, 1024 })
        {
            using var bmp = Render(s);
            bmp.Save(Path.Combine(dir, $"icon-{s}.png"), ImageFormat.Png);
        }
    }
}
