using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace HubScreen;

/// <summary>
/// The GIF results that pop down from the search bar: a row of popular searches as round bubbles
/// (scroll with the wheel or drag them sideways), then the GIFs in rounded tiles at their own aspect
/// ratio, in columns, loading the next page by itself near the bottom. Clicking a GIF adds it to the album.
/// Everything is painted here; the control never takes focus, so typing stays in the search box.
/// </summary>
public sealed class GifDropDown : Control
{
    sealed class Tile
    {
        public required GifResult Result;
        public float Aspect;                 // width / height
        public RectangleF Rc;                // in content coordinates
        public bool Busy, Added;
        // set by the UI thread, read by the decoder thread
        public volatile byte[]? Bytes;
        public volatile int W, H;            // tile size in pixels
        public volatile bool OnView, Dead, Failed, NeedFrame;
        // decoder thread only: the GIF and the frame being drawn
        public GifAnim? Gif;
        public int Next, MadeW, MadeH;
        public int[]? Work;
        // decoder -> UI, under lock(tile): the newest finished frame, plain pixels
        public int[]? Ready;
        public int ReadyW, ReadyH;
        public bool Fresh;
        // UI thread only: the frame on screen. GDI+ is only ever used on the UI thread; two threads
        // drawing at once corrupts it (that crashed the app).
        public Bitmap? Shown;
    }

    readonly List<Tile> tiles = [];
    readonly List<(string Word, RectangleF Rc)> chips = [];
    readonly float scale;
    readonly Color bg, line, chipBg, tileBg;
    readonly Font chipFont, msgFont, badgeFont;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 16 };
    readonly SemaphoreSlim previewSlots = new(4);
    // GIF frames are decoded and scaled on this thread in plain code (no GDI+), so the UI thread only copies pixels
    readonly Thread decoder;
    readonly AutoResetEvent wake = new(false);
    // scrolling and GIF frames are shown in step with the display's refresh (WinForms timers only manage ~32 a second)
    readonly Thread pump;
    readonly AutoResetEvent pumpWake = new(false);
    readonly Action frameAction;
    volatile bool shown;
    int framePending;
    long lastFrameTs;
    int lastFrameAt;
    volatile Tile[] near = [];
    volatile bool stopping;
    long decodeTicks, paintTicks;
    int paints;
    int framesDrawn;
    Tile? hotTile;
    string? hotChip;

    float chipOffset, chipContentW, scroll, scrollTarget, contentH;
    int targetHeight;
    PointF mouse = new(-1, -1), downAt;
    bool down, dragging, thumbHot;
    enum Drag { None, Chips, Grid, Thumb }
    Drag drag;
    float dragFrom;

    CancellationTokenSource? cts;
    string lastQuery = "", message = "";
    bool messageError, more, loading;
    int page;
    Task current = Task.CompletedTask;

    public GifProvider Provider { get; }

    /// <summary>What these results are for (kept while the bar is closed).</summary>
    public string Query => lastQuery;
    public bool HasResults => tiles.Count > 0;

    /// <summary>Starts small again so showing it pops it down.</summary>
    public void Collapse() => Height = (int)S(12);

    /// <summary>Called when a GIF is clicked; returns null when it was added, otherwise what went wrong.</summary>
    public Func<GifResult, Task<string?>>? Pick;

    /// <summary>A popular search was clicked.</summary>
    public Action<string>? ChipClicked;

    public GifDropDown(float scale, GifProvider provider)
    {
        this.scale = scale;
        Provider = provider;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        var p = Theme.P;
        bg = Theme.WithAlpha(p.Bg, 255);
        line = Theme.Mix(p.Line, GifSearch.Brand(provider), 0.55f);
        chipBg = Theme.WithAlpha(p.Card, 255);
        tileBg = Theme.Mix(bg, p.Text, 0.07f);
        chipFont = new Font("Segoe UI", 12 * scale, GraphicsUnit.Pixel);
        msgFont = new Font("Segoe UI", 13 * scale, GraphicsUnit.Pixel);
        badgeFont = new Font("Segoe UI Semibold", 11 * scale, GraphicsUnit.Pixel);

        // bubbles for the popular searches
        using (var g = CreateGraphics())
        {
            float x = 0;
            foreach (var word in GifSearch.Popular)
            {
                float w = g.MeasureString(word, chipFont).Width + S(22);
                chips.Add((word, new RectangleF(x, 0, w, S(30))));
                x += w + S(6);
            }
            chipContentW = x - S(6);
        }

        timer.Tick += (_, _) => Tick();
        timer.Start();
        decoder = new Thread(Decode) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "GIF frames" };
        decoder.Start();
        frameAction = Frame;
        pump = new Thread(Pump) { IsBackground = true, Name = "GIF display refresh" };
        pump.Start();
    }

    float S(double v) => (float)(v * scale);
    const int Radius = 14;
    float Pad => S(10);
    RectangleF ChipStrip => new(Pad, Pad, Width - 2 * Pad, S(30));
    RectangleF GridArea => new(Pad, ChipStrip.Bottom + S(10), Width - 2 * Pad, Math.Max(0, Height - ChipStrip.Bottom - S(10) - Pad));
    float Footer => message.Length > 0 && tiles.Count > 0 || loading && tiles.Count > 0 ? S(40) : 0;
    float MaxScroll => Math.Max(0, contentH + Footer - GridArea.Height);
    float MaxChipOffset => Math.Max(0, chipContentW - ChipStrip.Width);

    /// <summary>Pops down to this height (animated).</summary>
    public void SetTargetHeight(int h)
    {
        if (targetHeight == h) return;
        targetHeight = h;
    }

    void Tick()
    {
        if (targetHeight > 0 && Height != targetHeight)
        {
            int step = (int)Math.Ceiling(Math.Abs(targetHeight - Height) * 0.3);
            Height += Math.Sign(targetHeight - Height) * Math.Max(1, step);
        }
        if (!Visible)
        {
            if (near.Length > 0)
            {
                // closed: let go of the pictures; they're drawn again when it opens
                near = [];
                wake.Set();
                foreach (var t in tiles) DropShown(t);
            }
            return;
        }
        if (Environment.TickCount - lastFrameAt > 100) Frame();     // the refresh thread fell silent
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmFlush();

    /// <summary>Background thread: once per display refresh while the results show, asks the UI thread for a frame.</summary>
    void Pump()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!stopping)
        {
            if (!shown) { pumpWake.WaitOne(500); continue; }
            double t0 = sw.Elapsed.TotalMilliseconds;
            if (DwmFlush() != 0 || sw.Elapsed.TotalMilliseconds - t0 < 1) Thread.Sleep(4);   // no compositor to wait on
            wake.Set();                                       // the decoder checks which GIFs are due a frame
            if (stopping || !IsHandleCreated) continue;
            if (Interlocked.CompareExchange(ref framePending, 1, 0) == 0)
            {
                try { BeginInvoke(frameAction); }
                catch (Exception) { framePending = 0; Thread.Sleep(50); }
            }
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        shown = Visible;
        lastFrameTs = System.Diagnostics.Stopwatch.GetTimestamp();
        pumpWake.Set();
    }

    /// <summary>One display frame (UI thread): the wheel's glide, new GIF frames, and painting them right away.</summary>
    void Frame()
    {
        framePending = 0;
        lastFrameAt = Environment.TickCount;
        if (IsDisposed || !Visible) return;
        long ts = System.Diagnostics.Stopwatch.GetTimestamp();
        double dt = Math.Min(50, (ts - lastFrameTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        lastFrameTs = ts;
        var area = GridArea;
        bool repaint = false;
        // the wheel glides: most of the way in about 60 ms, whatever the refresh rate
        if (Math.Abs(scrollTarget - scroll) > 0.5f)
        {
            scroll += (scrollTarget - scroll) * (float)(1 - Math.Exp(-dt / 28.0));
            if (Math.Abs(scrollTarget - scroll) < 0.5f) scroll = scrollTarget;
            Invalidate(Rectangle.Ceiling(area));
            repaint = true;
        }
        // tiles within a screen of the view keep their pictures; only the ones in view animate
        var list = new List<Tile>(32);
        bool changed = false;
        foreach (var t in tiles)
        {
            var r = OnScreen(t);
            if (r.Bottom <= area.Y - area.Height || r.Y >= area.Bottom + area.Height) { DropShown(t); continue; }
            t.OnView = r.Bottom > area.Y && r.Y < area.Bottom;
            changed |= list.Count >= near.Length || near[list.Count] != t;
            list.Add(t);
            if (t.Fresh && TakeFrame(t) && t.OnView) { Invalidate(Rectangle.Round(RectangleF.Intersect(r, area))); repaint = true; }
        }
        if (changed || list.Count != near.Length) { near = list.ToArray(); wake.Set(); }
        // endless scrolling: the next page when the bottom comes near
        if (!loading && more && lastQuery.Length > 0 && cts != null && scrollTarget + area.Height >= contentH - S(300))
            current = LoadPage();
        if (repaint) Update();                    // paint now, in step with the display
    }

    /// <summary>Copies the decoder's newest frame into the tile's bitmap (UI thread). True when there was one.</summary>
    static bool TakeFrame(Tile t)
    {
        lock (t)
        {
            if (!t.Fresh) return false;
            t.Fresh = false;
            var px = t.Ready;
            if (px == null) return true;             // failed: repaint to show it
            int w = t.ReadyW, h = t.ReadyH;
            if (t.Shown != null && (t.Shown.Width != w || t.Shown.Height != h)) { t.Shown.Dispose(); t.Shown = null; }
            t.Shown ??= new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            var bd = t.Shown.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try
            {
                if (bd.Stride == w * 4) System.Runtime.InteropServices.Marshal.Copy(px, 0, bd.Scan0, w * h);
                else for (int y = 0; y < h; y++) System.Runtime.InteropServices.Marshal.Copy(px, y * w, bd.Scan0 + y * bd.Stride, w);
            }
            finally { t.Shown.UnlockBits(bd); }
            return true;
        }
    }

    /// <summary>Lets go of a tile's bitmap (UI thread); the decoder draws it again when it's wanted.</summary>
    static void DropShown(Tile t)
    {
        if (t.Shown == null) return;
        t.Shown.Dispose();
        t.Shown = null;
        t.NeedFrame = true;
    }

    // ================= the decoder thread =================

    void Decode()
    {
        var held = new HashSet<Tile>();
        var sw = new System.Diagnostics.Stopwatch();
        int bgArgb = bg.ToArgb();
        float radius = S(10);
        while (!stopping)
        {
            var list = near;
            int now = Environment.TickCount, wait = 250;
            sw.Restart();
            foreach (var t in list)
            {
                if (stopping) break;
                try
                {
                    if (t.Dead || t.Failed) continue;
                    if (t.Gif == null)
                    {
                        if (t.Bytes == null) continue;
                        t.Gif = new GifAnim(t.Bytes);
                        t.Gif.Next();
                        t.Next = now + t.Gif.Delays[0];
                    }
                    var gif = t.Gif;
                    int w = t.W, h = t.H;
                    if (w <= 0 || h <= 0) continue;
                    bool need = t.NeedFrame || t.MadeW != w || t.MadeH != h;
                    bool due = gif.FrameCount > 1 && t.OnView && now - t.Next >= 0;
                    if (due)
                    {
                        do { gif.Next(); t.Next += gif.Delays[gif.Frame]; } while (now - t.Next >= 0 && now - t.Next < 1000);
                        if (now - t.Next >= 0) t.Next = now + gif.Delays[gif.Frame];
                    }
                    if (due || need)
                    {
                        t.NeedFrame = false;
                        if (t.Work == null || t.Work.Length != w * h) t.Work = new int[w * h];
                        gif.RenderTo(t.Work, w, h, radius, bgArgb);
                        lock (t)
                        {
                            (t.Ready, t.Work) = (t.Work, t.Ready);
                            t.ReadyW = w;
                            t.ReadyH = h;
                            t.Fresh = true;
                        }
                        t.MadeW = w;
                        t.MadeH = h;
                        held.Add(t);
                        framesDrawn++;
                    }
                    if (gif.FrameCount > 1 && t.OnView) wait = Math.Min(wait, t.Next - now);
                }
                catch (Exception)
                {
                    // a broken GIF shows as a red tile; the others keep playing
                    t.Failed = true;
                    lock (t) { t.Ready = null; t.Fresh = true; }
                }
            }
            Interlocked.Add(ref decodeTicks, sw.ElapsedTicks);
            // pixels of tiles far from the view are let go; they're drawn again when scrolled back
            if (held.Count > list.Length || held.Count > 0 && list.Length == 0)
            {
                var keep = new HashSet<Tile>(list);
                held.RemoveWhere(t =>
                {
                    if (keep.Contains(t)) return false;
                    lock (t) { t.Ready = null; t.Fresh = false; }
                    t.Work = null;
                    t.MadeW = t.MadeH = 0;
                    if (t.Dead) t.Gif = null;
                    return true;
                });
            }
            wake.WaitOne(Math.Max(4, wait));
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        using (var path = Gfx.Round(new RectangleF(0, 0, Width, Height), S(Radius)))
        {
            var old = Region;
            Region = new Region(path);
            old?.Dispose();
        }
        Relayout();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            cts?.Cancel();
            stopping = true;
            wake.Set();
            pumpWake.Set();
            decoder.Join(2000);
            pump.Join(500);
            foreach (var t in tiles) { t.Dead = true; t.Shown?.Dispose(); t.Shown = null; }
            chipFont.Dispose();
            msgFont.Dispose();
            badgeFont.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>A tile that's going away.</summary>
    static void Release(Tile t)
    {
        t.Dead = true;
        t.Shown?.Dispose();
        t.Shown = null;
    }

    void SetMessage(string text, bool error = false)
    {
        message = text;
        messageError = error;
        Invalidate();
    }

    // ================= searching =================

    /// <summary>A new search from the first page.</summary>
    public Task Search(string query)
    {
        cts?.Cancel();
        cts = new CancellationTokenSource();
        foreach (var t in tiles) Release(t);
        tiles.Clear();
        near = [];
        wake.Set();
        lastQuery = query;
        page = 0;
        more = true;
        loading = false;
        scroll = scrollTarget = 0;
        contentH = 0;
        Invalidate();
        return current = LoadPage();
    }

    async Task LoadPage()
    {
        if (loading || !more || cts == null) return;
        loading = true;
        var ct = cts.Token;
        string q = lastQuery;
        int want = page + 1;
        SetMessage(want == 1 ? $"Searching {GifSearch.Name(Provider)} for “{q}”…" : "Loading more…");
        try
        {
            var (results, hasMore) = await GifSearch.Find(Provider, q, want, ct);
            if (ct.IsCancellationRequested) return;
            page = want;
            more = hasMore && results.Count > 0;
            foreach (var r in results)
            {
                float aspect = r.PreviewW > 0 && r.PreviewH > 0 ? (float)r.PreviewW / r.PreviewH : 4f / 3;
                var t = new Tile { Result = r, Aspect = aspect };
                tiles.Add(t);
                _ = LoadPreview(t, ct);
            }
            Relayout();
            SetMessage(tiles.Count == 0 ? $"Nothing found for “{q}”." : "");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            more = false;
            string why = GifSearch.Short(ex);
            SetMessage((page == 0 ? "Search failed: " : "Couldn't load more: ") + why
                       + (why.StartsWith("the API key") ? ". Change it with the key button in the bar." : ""), true);
        }
        finally
        {
            if (!ct.IsCancellationRequested) { loading = false; Invalidate(); }
        }
    }

    async Task LoadPreview(Tile t, CancellationToken ct)
    {
        try { await previewSlots.WaitAsync(ct).ConfigureAwait(true); }
        catch (OperationCanceledException) { return; }
        try
        {
            var bytes = await GifSearch.Download(t.Result.PreviewUrl, ct);
            if (ct.IsCancellationRequested || IsDisposed) return;
            if ((t.Result.PreviewW <= 0 || t.Result.PreviewH <= 0) && bytes.Length > 10 && bytes[0] == 'G')
            {
                int w = bytes[6] | bytes[7] << 8, h = bytes[8] | bytes[9] << 8;   // GIF logical screen size
                if (w > 0 && h > 0) { t.Aspect = (float)w / h; Relayout(); }
            }
            t.Bytes = bytes;
            wake.Set();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            t.Failed = true;
            if (!IsDisposed) Invalidate();
        }
        catch (OperationCanceledException) { }
        finally { previewSlots.Release(); }
    }

    async Task PickTile(Tile t)
    {
        if (t.Busy || t.Added || Pick == null) return;
        t.Busy = true;
        Invalidate();
        string? error = await Pick(t.Result);
        t.Busy = false;
        if (IsDisposed) return;
        if (error == null) t.Added = true;
        else SetMessage("Couldn't add it: " + error, true);
        Invalidate();
    }

    // ================= layout =================

    /// <summary>Columns of tiles, each GIF in the shortest column, at its own aspect ratio.</summary>
    void Relayout()
    {
        var area = GridArea;
        float gap = S(8), w = area.Width - S(10);              // room on the right for the scroll thumb
        if (w <= 0) return;
        int cols = Math.Max(2, (int)((w + gap) / (S(140) + gap)));
        float cw = (w - gap * (cols - 1)) / cols;
        var heights = new float[cols];
        foreach (var t in tiles)
        {
            int c = 0;
            for (int i = 1; i < cols; i++) if (heights[i] < heights[c] - 0.5f) c = i;
            float h = cw / Compat.Clamp(t.Aspect, 0.45f, 2.6f);
            var rc = new RectangleF((float)Math.Round(c * (cw + gap)), (float)Math.Round(heights[c]), (float)Math.Round(cw), (float)Math.Round(h));
            t.Rc = rc;
            t.W = (int)rc.Width;
            t.H = (int)rc.Height;
            heights[c] += h + gap;
        }
        contentH = tiles.Count == 0 ? 0 : heights.Max() - gap;
        scroll = Compat.Clamp(scroll, 0, MaxScroll);
        scrollTarget = Compat.Clamp(scrollTarget, 0, MaxScroll);
        wake.Set();
        Invalidate();
    }

    RectangleF OnScreen(Tile t)
    {
        var a = GridArea;
        return new RectangleF((float)Math.Round(a.X + t.Rc.X), (float)Math.Round(a.Y + t.Rc.Y - scroll), t.Rc.Width, t.Rc.Height);
    }

    RectangleF ChipScreen(RectangleF rc) => new(ChipStrip.X + rc.X - chipOffset, ChipStrip.Y, rc.Width, rc.Height);

    RectangleF Thumb
    {
        get
        {
            var a = GridArea;
            float total = contentH + Footer;
            if (total <= a.Height) return RectangleF.Empty;
            float h = Math.Max(S(30), a.Height * a.Height / total);
            float y = a.Y + (a.Height - h) * (scroll / Math.Max(1, MaxScroll));
            return new RectangleF(a.Right - S(5), y, S(5), h);
        }
    }

    Tile? TileAt(PointF pt) => GridArea.Contains(pt) ? tiles.FirstOrDefault(t => OnScreen(t).Contains(pt)) : null;
    string? ChipAt(PointF pt) => ChipStrip.Contains(pt) ? chips.FirstOrDefault(c => ChipScreen(c.Rc).Contains(pt)).Word : null;

    // ================= painting =================

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        PaintAll(e);
        paintTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        paints++;
    }

    float lastPaintedScroll = -1;
    int scrollFrames;

    void PaintAll(PaintEventArgs e)
    {
        if (scroll != lastPaintedScroll) { lastPaintedScroll = scroll; scrollFrames++; }
        var g = e.Graphics;
        var p = Theme.P;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.Clear(bg);

        // popular searches: bubbles in a strip that scrolls sideways
        var strip = ChipStrip;
        var st = g.Save();
        g.SetClip(strip);
        foreach (var (word, rc) in chips)
        {
            var r = ChipScreen(rc);
            if (r.Right < strip.X || r.X > strip.Right) continue;
            bool chipHot = word == hotChip;
            Gfx.FillRound(g, r, r.Height / 2, chipHot ? Theme.Mix(chipBg, GifSearch.Brand(Provider), 0.35f) : chipBg);
            Gfx.StrokeRound(g, r, r.Height / 2, chipHot ? GifSearch.Brand(Provider) : p.Line, S(1));
            Gfx.Text(g, word, chipFont, p.Text, r, StringAlignment.Center);
        }
        // soft edges where more bubbles are hidden
        float fade = S(28);
        if (chipOffset > 0.5f)
            using (var b = new LinearGradientBrush(new RectangleF(strip.X - 1, strip.Y, fade + 1, strip.Height), bg, Color.FromArgb(0, bg), 0f))
                g.FillRectangle(b, strip.X, strip.Y, fade, strip.Height);
        if (chipOffset < MaxChipOffset - 0.5f)
            using (var b = new LinearGradientBrush(new RectangleF(strip.Right - fade, strip.Y, fade + 1, strip.Height), Color.FromArgb(0, bg), bg, 0f))
                g.FillRectangle(b, strip.Right - fade, strip.Y, fade, strip.Height);
        g.Restore(st);

        // the GIFs
        var area = GridArea;
        st = g.Save();
        g.SetClip(area);
        var hot = !dragging ? hotTile : null;
        float rad = S(10);
        var clip = e.ClipRectangle;
        foreach (var t in tiles)
        {
            var r = OnScreen(t);
            if (r.Bottom < area.Y || r.Y > area.Bottom || r.Bottom < clip.Y || r.Y > clip.Bottom) continue;
            bool drawn = false;
            if (t.Shown is Bitmap f && !t.Failed)
            {
                if (f.Width == (int)r.Width && f.Height == (int)r.Height) g.DrawImageUnscaled(f, (int)r.X, (int)r.Y);
                else g.DrawImage(f, r);          // resized a moment ago; the decoder redraws it
                drawn = true;
            }
            if (!drawn) Gfx.FillRound(g, r, rad, t.Failed ? Theme.WithAlpha(Theme.Red, 50) : tileBg);
            if (t.Busy) Gfx.FillRound(g, r, rad, Color.FromArgb(120, 0, 0, 0));
            if (t.Added || t.Busy || t == hot)
                Gfx.StrokeRound(g, RectangleF.Inflate(r, -S(1), -S(1)), rad - S(1), t.Added ? Theme.Accent : t.Busy ? p.Subtext : GifSearch.Brand(Provider), S(t == hot && !t.Added ? 2.5 : 2));
            if (t.Added || t.Busy)
            {
                string text = t.Added ? "Added" : "Adding…";
                float bw = g.MeasureString(text, badgeFont).Width + S(16), bh = S(22);
                var br = new RectangleF(r.X + (r.Width - bw) / 2, r.Bottom - bh - S(8), bw, bh);
                Gfx.FillRound(g, br, bh / 2, t.Added ? Theme.Accent : Color.FromArgb(200, 30, 30, 32));
                Gfx.Text(g, text, badgeFont, t.Added ? Theme.OnAccent() : Color.White, br, StringAlignment.Center);
            }
        }
        // a message: in the middle while there are no GIFs, under them otherwise
        if (message.Length > 0)
        {
            var mr = tiles.Count == 0 ? area : new RectangleF(area.X, area.Y + contentH - scroll + S(8), area.Width, S(28));
            Gfx.Text(g, message, msgFont, messageError ? Theme.Red : p.Subtext, mr, StringAlignment.Center);
        }
        var thumb = Thumb;
        if (!thumb.IsEmpty)
            Gfx.FillRound(g, thumb, thumb.Width / 2, Theme.WithAlpha(p.Text, drag == Drag.Thumb || thumbHot ? 140 : 70));
        g.Restore(st);

        using var border = Gfx.Round(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), S(Radius));
        using var pen = new Pen(line, S(1.2));
        g.DrawPath(pen, border);
    }

    // ================= mouse =================

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        down = true;
        dragging = false;
        downAt = e.Location;
        var thumb = Thumb;
        scroll = scrollTarget;                // a press stops a glide where it's headed
        if (!thumb.IsEmpty && RectangleF.Inflate(thumb, S(4), 0).Contains(e.Location)) { drag = Drag.Thumb; dragFrom = scroll; dragging = true; }
        else if (ChipStrip.Contains(e.Location)) { drag = Drag.Chips; dragFrom = chipOffset; }
        else if (GridArea.Contains(e.Location)) { drag = Drag.Grid; dragFrom = scroll; }
        else drag = Drag.None;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        mouse = e.Location;
        if (down && drag != Drag.None)
        {
            float dx = e.X - downAt.X, dy = e.Y - downAt.Y;
            if (!dragging && (Math.Abs(dx) > S(5) || Math.Abs(dy) > S(5))) dragging = true;
            if (dragging)
            {
                switch (drag)
                {
                    case Drag.Chips: chipOffset = Compat.Clamp(dragFrom - dx, 0, MaxChipOffset); break;
                    case Drag.Grid: scroll = scrollTarget = Compat.Clamp(dragFrom - dy, 0, MaxScroll); break;
                    case Drag.Thumb:
                        var a = GridArea;
                        float travel = Math.Max(1, a.Height - Thumb.Height);
                        scroll = scrollTarget = Compat.Clamp(dragFrom + dy * MaxScroll / travel, 0, MaxScroll);
                        break;
                }
                Cursor = drag == Drag.Thumb ? Cursors.Default : Cursors.SizeAll;
                Invalidate();
                return;
            }
        }
        var tile = TileAt(mouse);
        var chip = ChipAt(mouse);
        bool overThumb = !Thumb.IsEmpty && Thumb.Contains(mouse);
        Cursor = tile is { Added: false } || chip != null ? Cursors.Hand : Cursors.Default;
        if (tile != hotTile || chip != hotChip || overThumb != thumbHot)
        {
            hotTile = tile;
            hotChip = chip;
            thumbHot = overThumb;
            Invalidate();
        }
    }

    protected override async void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!down) return;
        bool click = !dragging;
        var kind = drag;
        down = dragging = false;
        drag = Drag.None;
        Capture = false;
        Invalidate();
        if (!click) return;
        if (kind == Drag.Chips && ChipAt(e.Location) is string word) ChipClicked?.Invoke(word);
        else if (kind == Drag.Grid && TileAt(e.Location) is Tile t) await PickTile(t);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        mouse = new PointF(-1, -1);
        hotTile = null;
        hotChip = null;
        thumbHot = false;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        Wheel(e.Location, e.Delta, false);
    }

    /// <summary>A wheel turn that reached the main window (e.g. while the search box has focus).</summary>
    public void WheelAt(Point clientPoint, int delta) => Wheel(clientPoint, delta, false);

    void Wheel(PointF at, int delta, bool sideways)
    {
        if (ChipStrip.Contains(at)) { chipOffset = Compat.Clamp(chipOffset + (sideways ? delta : -delta) / 120f * S(70), 0, MaxChipOffset); Invalidate(); }
        else if (!sideways) scrollTarget = Compat.Clamp(scrollTarget - delta / 120f * S(110), 0, MaxScroll);   // Frame() glides there
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x020E)   // WM_MOUSEHWHEEL: tilt wheel / touchpad sideways
        {
            int delta = (short)((long)m.WParam >> 16);
            var pt = PointToClient(new Point((short)((long)m.LParam & 0xFFFF), (short)((long)m.LParam >> 16)));
            Wheel(pt, delta, true);
            m.Result = (IntPtr)1;
            return;
        }
        base.WndProc(ref m);
    }

    // ---- for the self-test
    public int ResultCount => tiles.Count;
    public int PreviewsLoaded => tiles.Count(t => t.Bytes != null);
    public int AddedCount => tiles.Count(t => t.Added);
    public string StatusText => message;
    public Task Idle => current;
    public float ChipScroll { get => chipOffset; set { chipOffset = Compat.Clamp(value, 0, MaxChipOffset); Invalidate(); } }
    public void ScrollBy(float dy) { scroll = scrollTarget = Compat.Clamp(scroll + dy, 0, MaxScroll); Invalidate(); }
    /// <summary>Average time of a full repaint while scrolling up and down a little.</summary>
    public double PaintTimeMs()
    {
        using var bmp = new Bitmap(Math.Max(1, Width), Math.Max(1, Height));
        using var g = Graphics.FromImage(bmp);
        var rc = new Rectangle(0, 0, Width, Height);
        for (int k = 0; k < 4; k++) { ScrollBy(k % 2 == 0 ? 37 : -37); OnPaint(new PaintEventArgs(g, rc)); }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int k = 0; k < 30; k++) { ScrollBy(k % 2 == 0 ? 37 : -37); OnPaint(new PaintEventArgs(g, rc)); }
        return sw.Elapsed.TotalMilliseconds / 30;
    }
    /// <summary>Self-test: every frame of the loaded GIFs from the managed decoder against GDI+'s, pixel by pixel.</summary>
    public string CompareDecoders(int count)
    {
        int gifs = 0, frames = 0, badFrames = 0; long badPx = 0, px = 0; double ms = 0;
        foreach (var t in tiles.Where(t => t.Bytes != null).Take(count))
        {
            var bytes = t.Bytes!;
            using var ms1 = new MemoryStream(bytes);
            using var img = Image.FromStream(ms1);
            int n = img.GetFrameCount(FrameDimension.Time);
            var gif = new GifAnim(bytes);
            if (gif.FrameCount != n) return $"frame count differs for {t.Result.Id}: {gif.FrameCount} vs {n}";
            gifs++;
            using var bmp = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppArgb);
            for (int i = 0; i < n; i++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                gif.Next();
                ms += sw.Elapsed.TotalMilliseconds;
                img.SelectActiveFrame(FrameDimension.Time, i);
                using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.Transparent); g.CompositingMode = CompositingMode.SourceCopy; g.DrawImageUnscaled(img, 0, 0); }
                var bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var want = new int[bmp.Width * bmp.Height];
                System.Runtime.InteropServices.Marshal.Copy(bd.Scan0, want, 0, want.Length);
                bmp.UnlockBits(bd);
                int bad = 0;
                for (int k = 0; k < want.Length; k++)
                {
                    int x = want[k], y = gif.Canvas[k];
                    if ((x >> 24 & 255) < 128 && (y >> 24 & 255) < 128) continue;       // both see-through
                    if (x != y) bad++;
                }
                frames++; px += want.Length; badPx += bad;
                if (bad > want.Length / 100) badFrames++;
            }
        }
        return $"{gifs} GIFs, {frames} frames: {badFrames} frames off by more than 1%, {badPx * 100.0 / Math.Max(1, px):0.000}% of pixels differ; managed decode {ms / Math.Max(1, frames):0.00} ms per frame";
    }

    public long PaintTicks => paintTicks;
    public int Paints => paints;
    public int ScrollFrames => scrollFrames;
    public long DecodeTicks => Interlocked.Read(ref decodeTicks);
    public int FramesDrawn => framesDrawn;
    public void WheelDown(int notches = 1) => Wheel(new PointF(Width / 2f, GridArea.Y + GridArea.Height / 2), -120 * notches, false);
    public void ScrollToTop() { scroll = scrollTarget = 0; Invalidate(); }
    public void ScrollToBottom() { scroll = scrollTarget = MaxScroll; Invalidate(); }
    public string TileSizes() => string.Join(" ", tiles.Take(6).Select(t => $"{t.Rc.Width:0}x{t.Rc.Height:0}"));
    public Task PickAt(int i) => i < tiles.Count ? PickTile(tiles[i]) : Task.CompletedTask;
}
