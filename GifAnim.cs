namespace HubScreen;

/// <summary>
/// A GIF decoded frame by frame in plain managed code, with no GDI+, so it can run on a background thread
/// while the UI thread draws (GDI+ is not safe to use from two threads at once). Frames are composed on a
/// canvas the size of the GIF, honouring each frame's position, transparency and disposal.
/// </summary>
public sealed class GifAnim
{
    readonly byte[] d;
    readonly int[]? globalColors;
    readonly int firstBlock;
    readonly int[] canvas;
    int[]? saved;
    int pos, frame = -1;
    int prevDisposal, prevX, prevY, prevW, prevH;

    public int Width { get; }
    public int Height { get; }
    public int FrameCount { get; }
    public int[] Delays { get; }          // milliseconds per frame
    public int Frame => frame;

    /// <summary>The composed picture after the last <see cref="Next"/>: ARGB, Width × Height, row by row.</summary>
    public int[] Canvas => canvas;

    public GifAnim(byte[] data)
    {
        d = data;
        if (d.Length < 13 || d[0] != 'G' || d[1] != 'I' || d[2] != 'F') throw new InvalidDataException("not a GIF");
        Width = d[6] | d[7] << 8;
        Height = d[8] | d[9] << 8;
        if (Width <= 0 || Height <= 0 || (long)Width * Height > 4096 * 4096) throw new InvalidDataException("bad GIF size");
        int flags = d[10];
        pos = 13;
        if ((flags & 0x80) != 0) { globalColors = ReadColors(ref pos, 2 << (flags & 7)); }
        firstBlock = pos;
        canvas = new int[Width * Height];
        // count the frames and read their delays without decoding them
        var delays = new List<int>();
        int delay = 0, p = firstBlock;
        while (p < d.Length)
        {
            int b = d[p++];
            if (b == 0x21 && p < d.Length)
            {
                int label = d[p++];
                if (label == 0xF9 && p + 4 < d.Length && d[p] >= 4) delay = (d[p + 2] | d[p + 3] << 8) * 10;
                p = SkipSubBlocks(p);
            }
            else if (b == 0x2C)
            {
                if (p + 9 > d.Length) break;
                int f = d[p + 8];
                p += 9;
                if ((f & 0x80) != 0) p += 3 * (2 << (f & 7));
                p++;                                   // LZW minimum code size
                p = SkipSubBlocks(p);
                delays.Add(delay <= 10 ? 100 : Math.Max(20, delay));
                delay = 0;
            }
            else break;                                // 0x3B trailer, or garbage
        }
        if (delays.Count == 0) throw new InvalidDataException("GIF without frames");
        FrameCount = delays.Count;
        Delays = delays.ToArray();
        pos = firstBlock;
    }

    int[] ReadColors(ref int p, int n)
    {
        var c = new int[n];
        for (int i = 0; i < n; i++, p += 3)
            c[i] = p + 2 < d.Length ? unchecked((int)0xFF000000) | d[p] << 16 | d[p + 1] << 8 | d[p + 2] : unchecked((int)0xFF000000);
        return c;
    }

    int SkipSubBlocks(int p)
    {
        while (p < d.Length)
        {
            int n = d[p++];
            if (n == 0) break;
            p += n;
        }
        return p;
    }

    /// <summary>Composes the next frame onto the canvas (after the last one, starts over).</summary>
    public void Next()
    {
        if (frame + 1 >= FrameCount) Restart();
        // what the previous frame asked to be done with its area
        if (prevDisposal == 2) Fill(prevX, prevY, prevW, prevH, 0);
        else if (prevDisposal == 3 && saved != null) Array.Copy(saved, canvas, canvas.Length);
        prevDisposal = 0;

        int transparent = -1, disposal = 0;
        while (pos < d.Length)
        {
            int b = d[pos++];
            if (b == 0x21 && pos < d.Length)
            {
                int label = d[pos++];
                if (label == 0xF9 && pos + 4 < d.Length && d[pos] >= 4)
                {
                    int f = d[pos + 1];
                    disposal = f >> 2 & 7;
                    if ((f & 1) != 0) transparent = d[pos + 4];
                }
                pos = SkipSubBlocks(pos);
            }
            else if (b == 0x2C)
            {
                if (pos + 9 > d.Length) break;
                int x = d[pos] | d[pos + 1] << 8, y = d[pos + 2] | d[pos + 3] << 8;
                int w = d[pos + 4] | d[pos + 5] << 8, h = d[pos + 6] | d[pos + 7] << 8;
                int f = d[pos + 8];
                pos += 9;
                var colors = (f & 0x80) != 0 ? ReadColors(ref pos, 2 << (f & 7)) : globalColors;
                if (disposal == 3) { saved ??= new int[canvas.Length]; Array.Copy(canvas, saved, canvas.Length); }
                DecodeImage(x, y, w, h, (f & 0x40) != 0, colors, transparent);
                prevDisposal = disposal;
                prevX = x; prevY = y; prevW = w; prevH = h;
                frame++;
                return;
            }
            else break;
        }
        // ran off the end: start over next time
        frame = FrameCount - 1;
    }

    void Restart()
    {
        pos = firstBlock;
        frame = -1;
        prevDisposal = 0;
        Array.Clear(canvas, 0, canvas.Length);
    }

    void Fill(int x, int y, int w, int h, int c)
    {
        int x1 = Math.Min(Width, x + w), y1 = Math.Min(Height, y + h);
        for (int yy = Math.Max(0, y); yy < y1; yy++)
            for (int xx = Math.Max(0, x); xx < x1; xx++)
                canvas[yy * Width + xx] = c;
    }

    // LZW tables, reused from frame to frame
    readonly short[] prefix = new short[4096];
    readonly byte[] suffix = new byte[4096];
    readonly byte[] stack = new byte[4097];

    void DecodeImage(int fx, int fy, int fw, int fh, bool interlaced, int[]? colors, int transparent)
    {
        if (pos >= d.Length) return;
        int minCode = d[pos++];
        if (minCode < 2 || minCode > 11) { pos = SkipSubBlocks(pos); return; }
        int clear = 1 << minCode, eoi = clear + 1;
        int codeSize = minCode + 1, mask = (1 << codeSize) - 1, next = clear + 2;
        for (int i = 0; i < clear; i++) { prefix[i] = 0; suffix[i] = (byte)i; }

        int total = fw * fh, written = 0;
        int row = 0, pass = 0, col = 0, step = interlaced ? 8 : 1;
        int old = -1, first = 0;
        int bits = 0, acc = 0, blockLeft = 0;

        while (written < total)
        {
            // next code from the sub-blocks
            while (bits < codeSize)
            {
                if (blockLeft == 0)
                {
                    if (pos >= d.Length) goto done;
                    blockLeft = d[pos++];
                    if (blockLeft == 0) goto done;
                }
                if (pos >= d.Length) goto done;
                acc |= d[pos++] << bits;
                bits += 8;
                blockLeft--;
            }
            int code = acc & mask;
            acc >>= codeSize;
            bits -= codeSize;

            if (code == clear) { codeSize = minCode + 1; mask = (1 << codeSize) - 1; next = clear + 2; old = -1; continue; }
            if (code == eoi) break;

            int sp = 0;
            if (old == -1)
            {
                if (code >= clear) break;          // corrupt
                stack[sp++] = suffix[code];
                old = first = code;
            }
            else
            {
                int inCode = code;
                if (code > next) break;            // corrupt
                if (code == next) { stack[sp++] = (byte)first; code = old; }
                while (code >= clear) { stack[sp++] = suffix[code]; code = prefix[code]; if (sp >= 4096) goto done; }
                first = suffix[code];
                stack[sp++] = (byte)first;
                if (next < 4096)
                {
                    prefix[next] = (short)old;
                    suffix[next] = (byte)first;
                    next++;
                    if (next > mask && codeSize < 12) { codeSize++; mask = (1 << codeSize) - 1; }
                }
                old = inCode;
            }
            // the pixels come out of the stack backwards
            while (sp > 0 && written < total)
            {
                int idx = stack[--sp];
                int cx = fx + col, cy = fy + row;
                if (idx != transparent && colors != null && idx < colors.Length && cx < Width && cy < Height)
                    canvas[cy * Width + cx] = colors[idx];
                written++;
                if (++col == fw)
                {
                    col = 0;
                    if (!interlaced) row++;
                    else
                    {
                        row += step;
                        while (row >= fh && pass < 3)
                        {
                            pass++;
                            row = pass switch { 1 => 4, 2 => 2, _ => 1 };
                            step = pass switch { 1 => 8, 2 => 4, _ => 2 };
                        }
                    }
                }
            }
        }
    done:
        // whatever is left of the image data
        if (blockLeft > 0) pos += blockLeft;
        pos = Math.Min(d.Length, pos);
        pos = SkipSubBlocks(pos);
    }

    /// <summary>
    /// The canvas scaled to w × h (bilinear, or box-averaged when shrinking by more than half), laid over
    /// <paramref name="bg"/> and with its corners rounded into <paramref name="bg"/>. Output is opaque ARGB.
    /// </summary>
    public void RenderTo(int[] dst, int w, int h, float radius, int bg)
    {
        int W = Width, H = Height;
        int bgR = bg >> 16 & 255, bgG = bg >> 8 & 255, bgB = bg & 255;
        float sxScale = (float)W / w, syScale = (float)H / h;
        int boxX = Math.Max(1, (int)sxScale), boxY = Math.Max(1, (int)syScale);
        bool box = boxX >= 2 || boxY >= 2;
        for (int y = 0; y < h; y++)
        {
            float sy = (y + 0.5f) * syScale - 0.5f;
            int y0 = (int)Math.Floor(sy);
            float fy = sy - y0;
            int ya = Clamp(y0, H), yb = Clamp(y0 + 1, H);
            // rounded corners: how much of this row's edge pixels is inside
            float ry = y < radius ? radius - y - 0.5f : y >= h - radius ? y - (h - radius) + 0.5f : 0;
            for (int x = 0; x < w; x++)
            {
                float a, r, g, b;
                if (box)
                {
                    int bx0 = Math.Min(W - 1, (int)(x * sxScale)), by0 = Math.Min(H - 1, (int)(y * syScale));
                    int bx1 = Math.Min(W, bx0 + boxX), by1 = Math.Min(H, by0 + boxY);
                    a = r = g = b = 0;
                    int n = 0;
                    for (int yy = by0; yy < by1; yy++)
                        for (int xx = bx0; xx < bx1; xx++, n++)
                            Add(canvas[yy * W + xx], 1, ref a, ref r, ref g, ref b);
                    if (n > 0) { float k = 1f / n; a *= k; r *= k; g *= k; b *= k; }
                }
                else
                {
                    float sx = (x + 0.5f) * sxScale - 0.5f;
                    int x0 = (int)Math.Floor(sx);
                    float fx = sx - x0;
                    int xa = Clamp(x0, W), xb = Clamp(x0 + 1, W);
                    a = r = g = b = 0;
                    Add(canvas[ya * W + xa], (1 - fx) * (1 - fy), ref a, ref r, ref g, ref b);
                    Add(canvas[ya * W + xb], fx * (1 - fy), ref a, ref r, ref g, ref b);
                    Add(canvas[yb * W + xa], (1 - fx) * fy, ref a, ref r, ref g, ref b);
                    Add(canvas[yb * W + xb], fx * fy, ref a, ref r, ref g, ref b);
                }
                // r, g, b are premultiplied by alpha: lay over the background
                float inv = 1 - a;
                float or = r + bgR * inv, og = g + bgG * inv, ob = b + bgB * inv;
                if (ry > 0)
                {
                    float rx = x < radius ? radius - x - 0.5f : x >= w - radius ? x - (w - radius) + 0.5f : 0;
                    if (rx > 0)
                    {
                        float dist = (float)Math.Sqrt(rx * rx + ry * ry);
                        float cov = Math.Max(0, Math.Min(1, radius - dist + 0.5f));
                        or = or * cov + bgR * (1 - cov);
                        og = og * cov + bgG * (1 - cov);
                        ob = ob * cov + bgB * (1 - cov);
                    }
                }
                dst[y * w + x] = unchecked((int)0xFF000000) | Byte(or) << 16 | Byte(og) << 8 | Byte(ob);
            }
        }
    }

    static int Clamp(int v, int n) => v < 0 ? 0 : v >= n ? n - 1 : v;
    static int Byte(float v) => v <= 0 ? 0 : v >= 255 ? 255 : (int)(v + 0.5f);

    static void Add(int c, float wgt, ref float a, ref float r, ref float g, ref float b)
    {
        float ca = (c >> 24 & 255) / 255f * wgt;
        if (ca <= 0) return;
        a += ca;
        r += (c >> 16 & 255) * ca;
        g += (c >> 8 & 255) * ca;
        b += (c & 255) * ca;
    }
}
