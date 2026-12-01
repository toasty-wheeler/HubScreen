using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace HubScreen;

/// <summary>An album entry: one still frame or an animation at the connected screen's size (320x170 unless the screen says otherwise).</summary>
public sealed class HubImage : IDisposable
{
    public required string Name { get; init; }
    /// <summary>The file it came from, so it can be redone at another screen size.</summary>
    public string? Source { get; init; }
    public bool Fill { get; init; }
    public Size Size => Frames.Count > 0 ? Frames[0].Size : new Size(ImageCodec.Width, ImageCodec.Height);
    public required List<Bitmap> Frames { get; init; }
    public int DelayMs { get; set; } = 100;

    public void Dispose() { foreach (var f in Frames) f.Dispose(); }
}

/// <summary>
/// Album flash layout used by the hub:
///   0..8191      table of 28-byte entries (max 292), terminated by the first entry without the magic
///   8192..       pixel data, RGB565 big-endian, frames back to back
/// Entry: magic u32 0xC0190001, width u16, height u16, frames u16, delay_ms u16,
///        offset u32, size u32, crc32(data) u32, crc32(entry bytes 0..23) u32.
/// </summary>
public static class ImageCodec
{
    public const int Width = 320, Height = 170;
    public const int FrameBytes = Width * Height * 2;
    public const int TableSize = 8192, EntrySize = 28, MaxEntries = 292;
    const uint Magic = 0xC0190001;

    public static readonly string[] Extensions = [".jpg", ".jpeg", ".png", ".bmp", ".gif"];

    /// <summary>Loads a picture or GIF and scales every frame to the screen size.</summary>
    public static HubImage Load(string path, bool fill, int maxFrames, int w = Width, int h = Height)
    {
        using var src = Image.FromFile(path);
        var frames = new List<Bitmap>();
        int delay = 100;
        var dims = src.FrameDimensionsList;
        int count = 1;
        if (dims.Length > 0 && dims.Contains(FrameDimension.Time.Guid))
            count = src.GetFrameCount(FrameDimension.Time);
        if (count > 1)
        {
            try
            {
                var prop = src.GetPropertyItem(0x5100); // frame delays, 1/100 s each
                if (prop?.Value is { Length: >= 4 } v)
                {
                    int d = BitConverter.ToInt32(v, 0) * 10;
                    delay = d > 0 ? d : 100;
                }
            }
            catch { }
            int take = maxFrames > 0 ? Math.Min(count, maxFrames) : count;
            for (int i = 0; i < take; i++)
            {
                src.SelectActiveFrame(FrameDimension.Time, i);
                frames.Add(Scale(src, fill, w, h));
            }
        }
        else
        {
            frames.Add(Scale(src, fill, w, h));
        }
        return new HubImage { Name = Path.GetFileName(path), Source = path, Fill = fill, Frames = frames, DelayMs = delay };
    }

    /// <summary>The same album entry at another screen size: reloaded from its file when it still exists, otherwise rescaled.</summary>
    public static HubImage Resize(HubImage img, int w, int h)
    {
        if (img.Source != null && File.Exists(img.Source))
        {
            try
            {
                var again = Load(img.Source, img.Fill, img.Frames.Count, w, h);
                again.DelayMs = img.DelayMs;
                return again;
            }
            catch { }
        }
        return new HubImage { Name = img.Name, Source = img.Source, Fill = img.Fill, DelayMs = img.DelayMs, Frames = img.Frames.Select(f => Scale(f, img.Fill, w, h)).ToList() };
    }

    static Bitmap Scale(Image src, bool fill, int Width, int Height)
    {
        var dst = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dst);
        g.Clear(Color.Black);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingMode = CompositingMode.SourceOver;
        double sa = (double)src.Width / src.Height, da = (double)Width / Height;
        using var attr = new ImageAttributes();
        attr.SetWrapMode(WrapMode.TileFlipXY); // avoids dark fringes at the edges
        if (fill)
        {
            RectangleF s;
            if (sa > da) { float w = (float)(src.Height * da); s = new RectangleF((src.Width - w) / 2, 0, w, src.Height); }
            else { float h = (float)(src.Width / da); s = new RectangleF(0, (src.Height - h) / 2, src.Width, h); }
            g.DrawImage(src, new Rectangle(0, 0, Width, Height), s.X, s.Y, s.Width, s.Height, GraphicsUnit.Pixel, attr);
        }
        else
        {
            Rectangle d;
            if (sa > da) { int h = (int)Math.Round(Width / sa); d = new Rectangle(0, (Height - h) / 2, Width, h); }
            else { int w = (int)Math.Round(Height * sa); d = new Rectangle((Width - w) / 2, 0, w, Height); }
            g.DrawImage(src, d, 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attr);
        }
        return dst;
    }

    public static int TotalFrames(IEnumerable<HubImage> images) => images.Sum(i => i.Frames.Count);

    /// <summary>Builds the bytes to write to flash (table + pixel data), trimmed to the used length.</summary>
    public static byte[] Build(IList<HubImage> images, uint flashSize)
    {
        if (images.Count > MaxEntries) throw new InvalidOperationException($"At most {MaxEntries} album entries are supported.");
        long needed = TableSize + (long)TotalFrames(images) * FrameBytes;
        if (needed > flashSize)
            throw new InvalidOperationException($"Album needs {needed / 1024} KB but the hub has {flashSize / 1024} KB.");
        var buf = new byte[needed];
        int dataOff = TableSize;
        for (int i = 0; i < images.Count; i++)
        {
            var img = images[i];
            int start = dataOff;
            foreach (var f in img.Frames)
            {
                Encode(f, buf, dataOff);
                dataOff += FrameBytes;
            }
            int size = dataOff - start;
            int e = i * EntrySize;
            Compat.PutU32(buf, e, Magic);
            Compat.PutU16(buf, e + 4, Width);
            Compat.PutU16(buf, e + 6, Height);
            Compat.PutU16(buf, e + 8, img.Frames.Count);
            Compat.PutU16(buf, e + 10, img.Frames.Count > 1 ? Compat.Clamp(img.DelayMs, 0, 65535) : 0);
            Compat.PutU32(buf, e + 12, (uint)start);
            Compat.PutU32(buf, e + 16, (uint)size);
            Compat.PutU32(buf, e + 20, Crc32.Compute(buf, start, size));
            Compat.PutU32(buf, e + 24, Crc32.Compute(buf, e, 24));
        }
        return buf;
    }

    /// <summary>All frames back to back with no table (AudioX/HubX), RGB565 in the given byte order.</summary>
    public static byte[] BuildFrames(IList<HubImage> images, bool littleEndian)
    {
        var buf = new byte[(long)TotalFrames(images) * FrameBytes];
        int off = 0;
        foreach (var img in images)
            foreach (var f in img.Frames)
            {
                Encode(f, buf, off, littleEndian);
                off += FrameBytes;
            }
        return buf;
    }

    /// <summary>Parses album entries out of a flash dump. Stops at the first invalid entry.</summary>
    public static List<HubImage> Parse(byte[] flash)
    {
        var list = new List<HubImage>();
        for (int i = 0; i < MaxEntries; i++)
        {
            int p = i * EntrySize;
            if (p + EntrySize > flash.Length) break;
            if (BitConverter.ToUInt32(flash, p) != Magic) break;
            int w = BitConverter.ToUInt16(flash, p + 4), h = BitConverter.ToUInt16(flash, p + 6);
            int frames = BitConverter.ToUInt16(flash, p + 8), delay = BitConverter.ToUInt16(flash, p + 10);
            long off = BitConverter.ToUInt32(flash, p + 12), size = BitConverter.ToUInt32(flash, p + 16);
            uint dataCrc = BitConverter.ToUInt32(flash, p + 20), entCrc = BitConverter.ToUInt32(flash, p + 24);
            if (entCrc != Crc32.Compute(flash, p, 24)) break;
            if (w <= 0 || h <= 0 || frames <= 0 || off + size > flash.Length || size < (long)w * h * 2 * frames) break;
            bool dataOk = dataCrc == Crc32.Compute(flash, (int)off, (int)size);
            var bmps = new List<Bitmap>();
            for (int f = 0; f < frames; f++)
                bmps.Add(Decode(flash, (int)(off + (long)f * w * h * 2), w, h));
            list.Add(new HubImage
            {
                Name = $"hub #{i + 1}" + (dataOk ? "" : " (CRC bad)"),
                Frames = bmps,
                DelayMs = delay > 0 ? delay : 100,
            });
        }
        return list;
    }

    /// <summary>32bpp bitmap -> RGB565 (big-endian for the Hub Pro, little-endian for AudioX/HubX).</summary>
    public static void Encode(Bitmap bmp, byte[] dst, int at, bool littleEndian = false)
    {
        int Width = bmp.Width, Height = bmp.Height;
        var rect = new Rectangle(0, 0, Width, Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[Width * 4];
            for (int y = 0; y < Height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                for (int x = 0; x < Width; x++)
                {
                    int b = row[x * 4], g = row[x * 4 + 1], r = row[x * 4 + 2];
                    int v = ((r & 0xF8) << 8) | ((g & 0xFC) << 3) | (b >> 3);
                    int o = at + (y * Width + x) * 2;
                    dst[o + (littleEndian ? 1 : 0)] = (byte)(v >> 8);
                    dst[o + (littleEndian ? 0 : 1)] = (byte)v;
                }
            }
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>RGB565 big-endian -> 32bpp bitmap.</summary>
    public static Bitmap Decode(byte[] src, int at, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[w * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = at + (y * w + x) * 2;
                    int v = (src[i] << 8) | src[i + 1];
                    int r = (v >> 11) & 0x1F, g = (v >> 5) & 0x3F, b = v & 0x1F;
                    row[x * 4] = (byte)((b << 3) | (b >> 2));
                    row[x * 4 + 1] = (byte)((g << 2) | (g >> 4));
                    row[x * 4 + 2] = (byte)((r << 3) | (r >> 2));
                    row[x * 4 + 3] = 255;
                }
                Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
            }
        }
        finally { bmp.UnlockBits(data); }
        return bmp;
    }
}
