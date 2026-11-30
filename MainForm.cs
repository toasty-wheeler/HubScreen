using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace HubScreen;

/// <summary>
/// The whole window is painted (same design language as MagicMouseNative / DS4-Native):
/// header with start-with-Windows, pin and theme on the top right, the album "folder", the album actions
/// under it, the hub settings in a column on the right and the live power readings at the bottom.
/// Layout values are in 96-dpi units and go through S().
/// </summary>
public sealed class MainForm : Form
{
    const int RowH = 58, SliderRowH = 52, SwitchW = 46, SwitchH = 28;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string AppKey = @"Software\HubScreen";

    HubDevice link = new HubLink();
    HubConfig cfg = new();
    UltraConfig? ucfg;              // AudioX / HubX settings
    int ultraPage, ultraPages;      // page on the AudioX/HubX screen and which pages it offers
    UltraSim? sim;                  // pretend AudioX/HubX for the self-test
    bool cfgLoaded;
    bool IsUltra => link is UltraLink;
    JadotConfig? jcfg;              // Jadot V1 Pro display settings
    JadotSim? jsim;                 // pretend Jadot screen for the self-test
    int jadotStillSecs = 5;         // how long a still image stays up on the Jadot screen
    bool IsJadot => link is JadotLink;
    /// <summary>Hubs that store the album as one animation instead of separate images.</summary>
    bool OneAnimation => IsUltra || IsJadot;
    UltraConfig U => ucfg ?? UltraConfig.Blank();

    readonly System.Windows.Forms.Timer connectTimer = new() { Interval = 2000 };
    readonly System.Windows.Forms.Timer sendTimer = new() { Interval = 250 };
    readonly System.Windows.Forms.Timer frameTimer = new() { Interval = 33 };
    readonly List<PowerReading> history = [];
    readonly List<HubImage> album = [];
    readonly List<string> log = [];
    readonly NotifyIcon tray;
    readonly SelfTest? selfTest;
    readonly bool startHidden, demo;
    bool readBackDone;
    string? lastConnectError;

    // what the header says
    string statusText = "Looking for the hub";
    Color? statusColor;

    // operation feedback (write / read / clear)
    string opText = "";
    double opPct = -1;
    DateTime opUntil;

    // view state
    float scale = 1;
    Fonts F;
    int themeMode;                      // 0 auto, 1 light, 2 dark
    bool fileDragOver, onTop, startWithWindows, chartHot;
    int settingsTab;
    float folderScroll, settingsScroll, settingsContentH;
    RectangleF folderView, settingsView, chartPlot;
    int lastDotPhase = -1;

    // painted elements (rebuilt by every paint, used for hit testing)
    sealed class Elem
    {
        public RectangleF Rc;
        public Action? Click;
        public Action<PointF>? Drag;
        public int Tile = -1;
        public bool Menu;
    }
    readonly List<Elem> elems = [];
    int hover = -1, pressed = -1;
    Elem? dragElem;
    RectangleF dragRect;
    PointF mouse = new(-1, -1);

    // album tile dragging
    int tileDown = -1, tileDropAt = -1;
    PointF tileDownAt;
    bool tileDragging;
    TileLayout lastLayout;

    record struct TileLayout(RectangleF View, int Cols, float W, float ImgH, float H, float Gap);

    // drop-down menu
    sealed record MenuState(RectangleF Anchor, string[] Names, int Selected, Action<int> Pick, string[]? Glyphs = null);
    MenuState? menu;

    // animated switch knobs
    readonly Dictionary<string, float> knobNow = [], knobGoal = [];

    // GIF playback per album entry
    readonly Dictionary<HubImage, (int Frame, DateTime Next)> anim = [];

    public MainForm(SelfTest? selfTest, bool startHidden)
    {
        this.selfTest = selfTest;
        this.startHidden = startHidden;
        demo = Environment.GetEnvironmentVariable("HUBSCREEN_DEMO") == "1";
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Text = "HubScreen";
        AutoScaleMode = AutoScaleMode.None;
        AllowDrop = true;
        KeyPreview = true;

        themeMode = Registry.GetValue(@"HKEY_CURRENT_USER\" + AppKey, "Theme", 0) is int t ? Compat.Clamp(t, 0, 2) : 0;
        Theme.LoadAccent();
        Theme.IsDark = themeMode == 2 || (themeMode == 0 && Theme.SystemDark());
        scale = DeviceDpi / 96f;
        F = new Fonts(scale);
        ClientSize = new Size((int)S(1180), (int)S(860));
        MinimumSize = new Size((int)S(1000), (int)S(720));
        startWithWindows = StartsWithWindows();
        onTop = Registry.GetValue(@"HKEY_CURRENT_USER\" + AppKey, "OnTop", 0) is 1;
        if (onTop && selfTest == null) TopMost = true;
        StartPosition = FormStartPosition.CenterScreen;
        Icon = IconArt.MakeIcon(32);

        if (selfTest != null)
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-5000, -5000);
            ShowInTaskbar = false;
        }

        tray = new NotifyIcon { Icon = IconArt.MakeIcon(SystemInformation.SmallIconSize.Width), Text = "HubScreen", Visible = selfTest == null };
        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Open", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Exit", null, (_, _) => Close());
        tray.ContextMenuStrip = trayMenu;
        tray.DoubleClick += (_, _) => RestoreFromTray();

        Attach(link);

        connectTimer.Tick += (_, _) => TryConnect();
        sendTimer.Tick += (_, _) => { sendTimer.Stop(); SendConfigNow(); };
        frameTimer.Tick += (_, _) => OnFrame();
        frameTimer.Start();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    float S(double v) => (float)(v * scale);

    void Attach(HubDevice d)
    {
        d.InfoReceived += i => Ui(() => OnInfo(i));
        d.ConfigReceived += b => Ui(() => OnConfig(b));
        d.ConfigRequested += () => Ui(() => { if (cfgLoaded) SendConfigNow(); });
        d.PowerReceived += r => Ui(() => OnPower(r));
        d.LogLine += s => Ui(() => AddLog(s));
        d.Disconnected += () => Ui(OnDisconnected);
        d.FlashProgress += (stage, pct) => Ui(() => OnFlashProgress(stage, pct));
        d.UploadFinished += () => Ui(OnUploadFinished);
        d.UploadFailed += why => Ui(() => SetOp("Write failed: " + why, -1, 6));
        d.ReadBackFinished += data => Ui(() => OnReadBack(data));
        if (d is UltraLink u)
            u.PageReceived += (cur, mask) => Ui(() =>
            {
                ultraPage = cur;
                ultraPages = mask;
                if (ucfg != null && cur >= 2) ucfg.CurrentPage = cur;
                Invalidate();
            });
    }

    /// <summary>Swaps the link when a different kind of hub is plugged in.</summary>
    void UseModel(HubModel model)
    {
        if (link.Model == model) return;
        link.Close();
        link = HubDevice.Create(model);
        Attach(link);
        cfgLoaded = false;
        ucfg = null;
        jcfg = null;
        ultraPages = 0;
        if (settingsTab > 2) settingsTab = 0;
        Invalidate();
    }

    void OnUploadFinished()
    {
        if (ucfg != null && IsUltra)
        {
            // as the web driver does: the settings remember the animation's length
            ucfg.GifFrames = ImageCodec.TotalFrames(album);
            SendConfigNow();
        }
        SetOp(OneAnimation ? "Animation written to the hub" : "Album written to the hub", 100, 4);
    }

    // ================= window plumbing =================

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    void ApplyTheme()
    {
        Theme.LoadAccent();
        Theme.IsDark = themeMode == 2 || (themeMode == 0 && Theme.SystemDark());
        if (IsHandleCreated)
        {
            int dark = Theme.IsDark ? 1 : 0;
            if (DwmSetWindowAttribute(Handle, 20, ref dark, 4) != 0) DwmSetWindowAttribute(Handle, 19, ref dark, 4);
        }
        BackColor = Theme.P.Bg;
        Invalidate();
    }

    void OnUserPreferenceChanged(object? s, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
            Ui(ApplyTheme);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTheme();
        // the window can open on a monitor whose scaling differs from the primary one
        try
        {
            int dpi = (int)GetDpiForWindow(Handle);
            if (dpi > 0 && Math.Abs(dpi / 96f - scale) > 0.01f)
            {
                float k = dpi / 96f / scale;
                SetScale(dpi);
                ClientSize = new Size((int)(ClientSize.Width * k), (int)(ClientSize.Height * k));
            }
        }
        catch (EntryPointNotFoundException) { }
    }

    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    void SetScale(int dpi)
    {
        scale = dpi / 96f;
        F.Dispose();
        F = new Fonts(scale);
        MinimumSize = new Size((int)S(1000), (int)S(720));
        Invalidate();
    }

    // .NET Framework only rescales on its own with an app.config switch, so the
    // per-monitor DPI change (WM_DPICHANGED) is handled here to keep a single exe
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x02E0)
        {
            int dpi = (int)((long)m.WParam & 0xFFFF);
            var r = Marshal.PtrToStructure<RECT>(m.LParam);
            MinimumSize = Size.Empty;
            SetScale(dpi);
            SetWindowPos(Handle, IntPtr.Zero, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, 0x0014); // NOZORDER | NOACTIVATE
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }

    protected override bool ShowWithoutActivation => selfTest != null;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (demo) StartDemo();
        else if (selfTest != null && Environment.GetEnvironmentVariable("HUBSCREEN_SELFTEST_ULTRA") is { Length: > 0 } simName)
        {
            var model = simName.Equals("hubx", StringComparison.OrdinalIgnoreCase) ? HubModel.HubX : HubModel.AudioX;
            UseModel(model);
            var (a, b) = PipeStream.Pair();
            sim = new UltraSim(b, model);
            ((UltraLink)link).Start(a, "COM5");
        }
        else if (selfTest != null && Environment.GetEnvironmentVariable("HUBSCREEN_SELFTEST_JADOT") is { Length: > 0 })
        {
            UseModel(HubModel.Jadot);
            jsim = new JadotSim();
            ((JadotLink)link).Start(jsim, "USB");
        }
        else { TryConnect(); connectTimer.Start(); }
        if (startHidden) BeginInvoke(Hide);
        if (selfTest != null) _ = RunSelfTest();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized && selfTest == null) Hide();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        connectTimer.Stop();
        tray.Visible = false;
        link.Close();
        base.OnFormClosed(e);
    }

    void RestoreFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    void Ui(Action a)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(a); } catch (InvalidOperationException) { }
    }

    void OnFrame()
    {
        if (!Visible) return;
        bool redraw = false;
        foreach (var k in knobGoal.Keys.ToList())
        {
            float now = knobNow.GetValueOrDefault(k, knobGoal[k]), goal = knobGoal[k];
            if (Math.Abs(goal - now) < 0.01f) { if (now != goal) { knobNow[k] = goal; redraw = true; } continue; }
            knobNow[k] = now + (goal - now) * 0.35f;
            redraw = true;
        }
        {
            var t = DateTime.Now;
            foreach (var img in album)
            {
                if (img.Frames.Count < 2) continue;
                var (frame, next) = anim.GetValueOrDefault(img, (0, t));
                if (t < next) continue;
                anim[img] = ((frame + 1) % img.Frames.Count, t.AddMilliseconds(Math.Max(20, img.DelayMs)));
                redraw = true;
            }
        }
        int phase = DotPhase();
        if (link.Info == null && !demo && phase != lastDotPhase) redraw = true;   // "Searching…" dots
        if (opPct < 0 && opText.Length > 0 && DateTime.Now > opUntil) { opText = ""; redraw = true; TaskbarProgress.Set(Handle, TaskbarProgress.State.None); }
        if (redraw) Invalidate();
    }

    static int DotPhase() => (int)(DateTime.Now.Ticks / 4_000_000 % 4);

    // ================= input =================

    int HitTest(PointF pt)
    {
        for (int i = elems.Count - 1; i >= 0; i--)
            if (elems[i].Rc.Contains(pt)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        mouse = e.Location;
        if (dragElem != null) { dragElem.Drag?.Invoke(e.Location); Invalidate(); return; }
        if (tileDown >= 0)
        {
            if (!tileDragging && Distance(e.Location, tileDownAt) > S(6)) tileDragging = true;
            if (tileDragging) { tileDropAt = TileAt(e.Location); Invalidate(); return; }
        }
        int h = HitTest(e.Location);
        Cursor = h >= 0 && (elems[h].Click != null || elems[h].Drag != null || elems[h].Tile >= 0) ? Cursors.Hand : Cursors.Default;
        bool overChart = chartPlot.Contains(e.Location);
        if (h != hover) { hover = h; Invalidate(); }
        else if (folderView.Contains(e.Location) || overChart || chartHot) Invalidate();   // tile buttons, chart readout
        chartHot = overChart;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        mouse = new PointF(-1, -1);
        hover = -1;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        int h = HitTest(e.Location);
        if (menu != null && (h < 0 || !elems[h].Menu))
        {
            menu = null;                // a click outside an open menu only closes it
            Invalidate();
            return;
        }
        pressed = h;
        if (h < 0) return;
        var el = elems[h];
        if (el.Drag != null)
        {
            dragElem = el;
            dragRect = el.Rc;
            Capture = true;
            el.Drag(e.Location);
            Invalidate();
        }
        else if (el.Tile >= 0)
        {
            tileDown = el.Tile;
            tileDownAt = e.Location;
            tileDragging = false;
            Capture = true;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (dragElem != null) { dragElem = null; Capture = false; pressed = -1; Invalidate(); return; }
        if (tileDown >= 0)
        {
            if (tileDragging && tileDropAt >= 0 && tileDropAt != tileDown)
            {
                var item = album[tileDown];
                album.RemoveAt(tileDown);
                album.Insert(Math.Min(tileDropAt, album.Count), item);
            }
            tileDown = tileDropAt = -1;
            tileDragging = false;
            Capture = false;
            pressed = -1;
            Invalidate();
            return;
        }
        int h = HitTest(e.Location);
        if (h >= 0 && h == pressed) elems[h].Click?.Invoke();
        pressed = -1;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        float step = -e.Delta / 120f * S(70);
        if (settingsView.Contains(e.Location)) settingsScroll += step;     // clamped while painting
        else if (folderView.Contains(e.Location)) folderScroll += step;     // clamped while painting
        menu = null;
        Invalidate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            if (menu != null) menu = null;
            Invalidate();
        }
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        base.OnDragEnter(e);
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
        {
            e.Effect = DragDropEffects.Copy;
            fileDragOver = true;
            menu = null;
            Invalidate();
        }
    }

    protected override void OnDragLeave(EventArgs e)
    {
        base.OnDragLeave(e);
        fileDragOver = false;
        Invalidate();
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        base.OnDragDrop(e);
        fileDragOver = false;
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] files)
            AddFiles(files.Where(f => ImageCodec.Extensions.Contains(Path.GetExtension(f).ToLowerInvariant())));
        Invalidate();
    }

    static float Distance(PointF a, PointF b) => (float)Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    Elem AddElem(RectangleF r, Action? click, Action<PointF>? drag = null)
    {
        var el = new Elem { Rc = r, Click = click, Drag = drag };
        elems.Add(el);
        return el;
    }

    /// <summary>True when the element just added sits where the pointer was on the last hit test.</summary>
    bool IsHover(Elem el) => hover >= 0 && elems.LastIndexOf(el) == hover;

    // ================= painting =================

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        var p = Theme.P;
        elems.Clear();
        lastDotPhase = DotPhase();

        float w = ClientSize.Width, h = ClientSize.Height, m = S(24);
        g.Clear(p.Bg);
        Gfx.Glow(g, w / 2, h * 0.4f, w * 0.6f, h * 0.55f, Theme.WithAlpha(Theme.Accent, Theme.IsDark ? 34 : 20));

        DrawHeader(g, m, w);
        float powerH = S(210), top = S(84);
        var power = new RectangleF(m, h - m - powerH, w - 2 * m, powerH);
        float setW = Compat.Clamp(w * 0.31f, S(340), S(400));
        var settings = new RectangleF(w - m - setW, top, setW, power.Y - S(16) - top);
        float leftW = settings.X - S(20) - m;
        var actions = new RectangleF(m, power.Y - S(12) - S(44), leftW, S(44));
        var folder = new RectangleF(m, top, leftW, actions.Y - S(10) - top);
        DrawFolder(g, folder);
        DrawActions(g, actions);
        DrawSettings(g, settings);
        DrawPower(g, power);
        if (menu != null) DrawMenu(g, menu, h);
    }

    // ---- header

    void DrawHeader(Graphics g, float m, float w)
    {
        var p = Theme.P;
        float y = S(20);
        bool connected = link.Info != null || demo;
        var st = g.Save();
        g.TranslateTransform(m - S(3), y - S(4));
        IconArt.Draw(g, S(36), shadow: false);
        g.Restore(st);
        string title = connected ? link.Model.Name() : "Searching" + new string('.', DotPhase());
        Gfx.Text(g, title, F.Title, p.Text, new RectangleF(m + S(40), y, S(300), S(28)));
        Gfx.Text(g, statusText, F.Caption, statusColor ?? p.Subtext, new RectangleF(m + S(40), y + S(28), w * 0.45f, S(20)));

        // top right, as in the other apps: start with Windows, pin on top, theme
        var themeBtn = new RectangleF(w - m - S(124), y + S(4), S(124), S(36));
        string[] themeNames = ["Auto", "Light", "Dark"];
        string ThemeGlyph(int mode) => mode == 1 ? Glyphs.Sun : mode == 2 ? Glyphs.Moon : Theme.IsDark ? Glyphs.Moon : Glyphs.Sun;
        IconButton(g, themeBtn, ThemeGlyph(themeMode), themeNames[themeMode], menu?.Anchor == themeBtn, () =>
            menu = new MenuState(themeBtn, themeNames, themeMode, SetThemeMode, [ThemeGlyph(0), Glyphs.Sun, Glyphs.Moon]));
        var pinBtn = new RectangleF(themeBtn.X - S(10) - S(36), themeBtn.Y, S(36), S(36));
        IconButton(g, pinBtn, onTop ? Glyphs.Pinned : Glyphs.Pin, null, onTop, ToggleOnTop);
        var startup = new RectangleF(pinBtn.X - S(10) - S(196), themeBtn.Y, S(196), S(36));
        CompactToggle(g, startup, "startup", "Start with Windows", startWithWindows, SetStartWithWindows);
    }

    void CompactToggle(Graphics g, RectangleF r, string key, string label, bool value, Action<bool> set)
    {
        var p = Theme.P;
        var el = AddElem(r, () => set(!value));
        Gfx.FillRound(g, r, S(10), IsHover(el) ? p.Hover : Theme.WithAlpha(p.Card, 255));
        Gfx.StrokeRound(g, r, S(10), p.Line, S(1));
        Gfx.Text(g, label, F.Caption, p.Text, new RectangleF(r.X + S(12), r.Y, r.Width - S(12) - S(54), r.Height));
        DrawSwitch(g, new RectangleF(r.Right - S(8) - S(40), r.Y + (r.Height - S(24)) / 2, S(40), S(24)), key, value, true);
    }

    Elem IconButton(Graphics g, RectangleF r, string? glyph, string? label, bool on, Action click, bool chevron = true)
    {
        var p = Theme.P;
        var el = AddElem(r, click);
        Gfx.FillRound(g, r, S(10), IsHover(el) || on ? p.Hover : Theme.WithAlpha(p.Card, 255));
        Gfx.StrokeRound(g, r, S(10), p.Line, S(1));
        var c = on ? Theme.Accent : p.Text;
        if (label == null)
        {
            Gfx.Text(g, glyph ?? "", F.Icon, c, r, StringAlignment.Center);
            return el;
        }
        float tx = glyph != null ? S(36) : S(12);
        if (glyph != null) Gfx.Text(g, glyph, F.Icon, c, new RectangleF(r.X + S(10), r.Y, S(20), r.Height), StringAlignment.Center);
        Gfx.Text(g, label, F.Caption, p.Text, new RectangleF(r.X + tx, r.Y, r.Width - tx - (chevron ? S(24) : S(8)), r.Height));
        if (chevron) Gfx.Text(g, Glyphs.Chevron, F.Glyph, p.Subtext, new RectangleF(r.Right - S(26), r.Y, S(16), r.Height), StringAlignment.Center);
        return el;
    }

    void Button(Graphics g, RectangleF r, string text, bool primary, bool live, Action click)
    {
        var p = Theme.P;
        Elem? el = live ? AddElem(r, click) : null;
        var fill = primary ? Theme.Accent : Theme.WithAlpha(p.Card, 255);
        if (el != null && IsHover(el)) fill = primary ? Theme.Mix(Theme.Accent, Theme.White, 0.15f) : p.Hover;
        if (!live) fill = Theme.WithAlpha(fill, primary ? 90 : 120);
        Gfx.FillRound(g, r, S(8), fill);
        if (!primary) Gfx.StrokeRound(g, r, S(8), p.Line, S(1));
        var tc = primary ? Theme.OnAccent() : p.Text;
        Gfx.Text(g, text, F.Caption, live ? tc : Theme.WithAlpha(tc, 120), r, StringAlignment.Center);
    }

    // ---- the album folder

    TileLayout TilesFor(RectangleF view)
    {
        float gap = S(14), minW = S(200);
        int cols = Math.Max(1, (int)((view.Width + gap) / (minW + gap)));
        float tw = (view.Width - gap * (cols - 1)) / cols;
        float imgH = tw * ImageCodec.Height / ImageCodec.Width;
        return new TileLayout(view, cols, tw, imgH, imgH + S(30), gap);
    }

    RectangleF TileRect(TileLayout L, int slot) =>
        new(L.View.X + slot % L.Cols * (L.W + L.Gap), L.View.Y + slot / L.Cols * (L.H + L.Gap) - folderScroll, L.W, L.H);

    /// <summary>Album index under the point while dragging a tile (slot 0 is the "add" tile).</summary>
    int TileAt(PointF pt)
    {
        var L = lastLayout;
        if (L.Cols == 0 || album.Count == 0) return -1;
        int best = -1;
        float bestD = float.MaxValue;
        for (int i = 0; i < album.Count; i++)
        {
            var r = TileRect(L, i + 1);
            float d = Distance(pt, new PointF(r.X + r.Width / 2, r.Y + L.ImgH / 2));
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    static GraphicsPath FolderPath(RectangleF r, float tabW, float tabH, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.X + tabW - d, r.Y, d, d, 270, 60);
        p.AddLine(r.X + tabW - radius * 0.3f, r.Y + radius * 0.3f, r.X + tabW + tabH * 0.6f, r.Y + tabH);
        p.AddArc(r.Right - d, r.Y + tabH, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    void DrawFolder(Graphics g, RectangleF r)
    {
        var p = Theme.P;
        float tabH = S(36), tabW = S(OneAnimation ? 300 : 250);
        using (var path = FolderPath(r, tabW, tabH, S(12)))
        {
            using var shadow = new SolidBrush(Theme.WithAlpha(p.Shadow, p.Shadow.A / 2));
            using var fill = new SolidBrush(p.Card);
            g.TranslateTransform(0, S(2));
            g.FillPath(shadow, path);
            g.TranslateTransform(0, -S(2));
            g.FillPath(fill, path);
            if (fileDragOver)
            {
                using var pen = new Pen(Theme.Accent, S(2)) { DashPattern = [4f, 3f] };
                g.DrawPath(pen, path);
            }
        }
        DrawFolderIcon(g, new RectangleF(r.X + S(16), r.Y + tabH / 2 - S(7), S(19), S(14)));
        Gfx.Text(g, "Album", F.Body, p.Text, new RectangleF(r.X + S(42), r.Y, S(60), tabH));
        int frames = ImageCodec.TotalFrames(album);
        string count = album.Count == 0 ? "empty" : $"{album.Count} image{(album.Count == 1 ? "" : "s")} · {frames} frame{(frames == 1 ? "" : "s")}";
        if (OneAnimation && album.Count > 0) count = $"{album.Count} image{(album.Count == 1 ? "" : "s")} as one animation";
        Gfx.Text(g, count, F.Caption, p.Subtext, new RectangleF(r.X + S(98), r.Y, tabW - S(104), tabH));

        var body = new RectangleF(r.X, r.Y + tabH, r.Width, r.Height - tabH);
        var view = new RectangleF(body.X + S(16), body.Y + S(14), body.Width - S(32), body.Height - S(24));
        folderView = view;
        var L = TilesFor(view);
        int slots = album.Count + 1;
        int rows = (slots + L.Cols - 1) / L.Cols;
        float contentH = rows * L.H + (rows - 1) * L.Gap;
        folderScroll = Compat.Clamp(folderScroll, 0, Math.Max(0, contentH - view.Height));
        lastLayout = L;

        var state = g.Save();
        g.SetClip(new RectangleF(view.X - S(4), view.Y - S(4), view.Width + S(8), view.Height + S(8)));
        for (int s = 0; s < slots; s++)
        {
            var tr = TileRect(L, s);
            if (tr.Bottom < view.Y - S(4) || tr.Y > view.Bottom + S(4)) continue;
            if (s == 0) DrawAddTile(g, tr, L, view);
            else DrawTile(g, tr, L, view, s - 1);
        }
        g.Restore(state);

        if (contentH > view.Height)
        {
            float barH = Math.Max(S(30), view.Height * view.Height / contentH);
            float barY = view.Y + (view.Height - barH) * (folderScroll / (contentH - view.Height));
            Gfx.FillRound(g, new RectangleF(body.Right - S(8), barY, S(4), barH), S(2), Theme.WithAlpha(p.Subtext, 110));
        }

        // the tile being dragged follows the cursor
        if (tileDragging && tileDown >= 0 && tileDown < album.Count)
        {
            var img = album[tileDown];
            float gw = L.W * 0.7f, gh = L.ImgH * 0.7f;
            var gr = new RectangleF(mouse.X - gw / 2, mouse.Y - gh / 2, gw, gh);
            Gfx.FillRound(g, new RectangleF(gr.X, gr.Y + S(4), gr.Width, gr.Height), S(8), p.Shadow);
            DrawRoundedImage(g, CurrentFrame(img), gr, S(8), 0.85f);
        }
    }

    void DrawFolderIcon(Graphics g, RectangleF r)
    {
        // back with its tab, then the front flap
        using var back = new GraphicsPath();
        float t = r.Height * 0.28f;
        back.AddLine(r.X, r.Y + S(2), r.X + S(2), r.Y);
        back.AddLine(r.X + r.Width * 0.38f, r.Y, r.X + r.Width * 0.48f, r.Y + t);
        back.AddLine(r.Right - S(2), r.Y + t, r.Right, r.Y + t + S(2));
        back.AddLine(r.Right, r.Bottom - S(2), r.Right - S(2), r.Bottom);
        back.AddLine(r.X + S(2), r.Bottom, r.X, r.Bottom - S(2));
        back.CloseFigure();
        using var b = new SolidBrush(Theme.Mix(Theme.Accent, Color.Black, 0.25f));
        g.FillPath(b, back);
        Gfx.FillRound(g, new RectangleF(r.X, r.Y + t + S(2), r.Width, r.Height - t - S(2)), S(2), Theme.Accent);
    }

    static RectangleF Clip(RectangleF r, RectangleF view) => RectangleF.Intersect(r, view);

    void DrawAddTile(Graphics g, RectangleF tr, TileLayout L, RectangleF view)
    {
        var p = Theme.P;
        var img = new RectangleF(tr.X, tr.Y, tr.Width, L.ImgH);
        var el = AddElem(Clip(img, view), PickFiles);
        bool hot = IsHover(el) || fileDragOver;
        Gfx.FillRound(g, img, S(10), hot ? p.Hover : Theme.WithAlpha(p.Segment, Theme.IsDark ? 90 : 160));
        Gfx.StrokeRound(g, img, S(10), hot ? Theme.Accent : Theme.WithAlpha(p.Subtext, 120), S(1.5), dashed: true);
        Gfx.Text(g, Glyphs.Add, F.IconBig, Theme.Accent, new RectangleF(img.X, img.Y + img.Height / 2 - S(38), img.Width, S(40)), StringAlignment.Center);
        Gfx.Text(g, fileDragOver ? "Drop to add" : "Add or drag and drop images…", F.Body, p.Text,
                 new RectangleF(img.X + S(8), img.Y + img.Height / 2 + S(6), img.Width - S(16), S(22)), StringAlignment.Center);
        Gfx.Text(g, "JPG, PNG, BMP or GIF", F.Caption, p.Subtext, new RectangleF(tr.X, img.Bottom + S(6), tr.Width, S(18)), StringAlignment.Center);
    }

    Bitmap CurrentFrame(HubImage img) =>
        img.Frames[anim.TryGetValue(img, out var a) ? a.Frame % img.Frames.Count : 0];

    static void DrawRoundedImage(Graphics g, Image bmp, RectangleF r, float radius, float alpha = 1)
    {
        var state = g.Save();
        using var path = Gfx.Round(r, radius);
        g.SetClip(path, CombineMode.Intersect);
        if (alpha >= 1) g.DrawImage(bmp, r);
        else
        {
            using var attr = new ImageAttributes();
            attr.SetColorMatrix(new ColorMatrix { Matrix33 = alpha });
            g.DrawImage(bmp, Rectangle.Round(r), 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, attr);
        }
        g.Restore(state);
    }

    void DrawTile(Graphics g, RectangleF tr, TileLayout L, RectangleF view, int i)
    {
        var p = Theme.P;
        var img = album[i];
        var ir = new RectangleF(tr.X, tr.Y, tr.Width, L.ImgH);
        bool beingDragged = tileDragging && tileDown == i;
        bool dropTarget = tileDragging && tileDropAt == i && tileDown != i;

        var el = AddElem(Clip(ir, view), null);
        el.Tile = i;
        Gfx.FillRound(g, new RectangleF(ir.X, ir.Y + S(2), ir.Width, ir.Height), S(10), p.Shadow);
        if (beingDragged)
        {
            Gfx.FillRound(g, ir, S(10), Theme.WithAlpha(p.Segment, 120));
            Gfx.StrokeRound(g, ir, S(10), Theme.WithAlpha(p.Subtext, 120), S(1.5), dashed: true);
        }
        else DrawRoundedImage(g, CurrentFrame(img), ir, S(10));
        if (dropTarget) Gfx.StrokeRound(g, RectangleF.Inflate(ir, S(2), S(2)), S(12), Theme.Accent, S(2.5));

        // GIF badge
        if (img.Frames.Count > 1 && !beingDragged)
        {
            string badge = $"GIF · {img.Frames.Count}";
            var sz = g.MeasureString(badge, F.Tiny);
            var br = new RectangleF(ir.X + S(8), ir.Bottom - S(8) - S(20), sz.Width + S(12), S(20));
            Gfx.FillRound(g, br, S(10), Color.FromArgb(150, 0, 0, 0));
            Gfx.Text(g, badge, F.Tiny, Theme.White, br, StringAlignment.Center);
        }

        // remove button while hovered
        bool hot = !tileDragging && ir.Contains(mouse) && view.Contains(mouse) && menu == null;
        if (hot)
        {
            var xr = new RectangleF(ir.Right - S(34), ir.Y + S(8), S(26), S(26));
            var xe = AddElem(xr, () => RemoveImage(i));
            Gfx.FillRound(g, xr, S(13), xr.Contains(mouse) ? Theme.Red : Color.FromArgb(160, 0, 0, 0));
            Gfx.Text(g, Glyphs.Close, F.Glyph, Theme.White, xr, StringAlignment.Center);
        }

        Gfx.Text(g, $"{i + 1}", F.Section, Theme.Accent, new RectangleF(tr.X + S(2), ir.Bottom + S(6), S(22), S(18)));
        Gfx.Text(g, img.Name, F.Caption, p.Text, new RectangleF(tr.X + S(22), ir.Bottom + S(6), tr.Width - S(22), S(18)));
    }

    void RemoveImage(int i)
    {
        if (i < 0 || i >= album.Count) return;
        var img = album[i];
        album.RemoveAt(i);
        anim.Remove(img);
        img.Dispose();
        Invalidate();
    }

    // ---- album actions

    void DrawActions(Graphics g, RectangleF r)
    {
        var p = Theme.P;
        bool ready = (link.IsOpen && link.Info != null && !link.Busy) || demo;
        float bh = S(36), y = r.Y + (r.Height - bh) / 2, x = r.X;
        Button(g, new RectangleF(x, y, S(136), bh), "Write to hub", true, ready, WriteAlbum);
        x += S(136) + S(10);
        Button(g, new RectangleF(x, y, S(118), bh), "Read back", false, ready && (link.CanReadBack || demo), StartReadBack);
        x += S(118) + S(10);
        Button(g, new RectangleF(x, y, S(118), bh), "Clear hub", false, ready && link.CanClear, ClearHub);

        float rw = Math.Min(S(320), r.Right - x - S(118) - S(20));
        if (rw < S(120)) return;
        var right = new RectangleF(r.Right - rw, r.Y + S(4), rw, r.Height - S(8));
        string line;
        double frac;
        Color barColor;
        if (opText.Length > 0)
        {
            line = opText;
            frac = opPct < 0 ? 1 : opPct / 100;
            barColor = Theme.Accent;
        }
        else
        {
            int used = ImageCodec.TotalFrames(album), max = link.Info?.MaxFrames ?? (demo ? 154 : 0);
            frac = max > 0 ? (double)used / max : 0;
            line = max > 0 ? $"{used} of {max} frames  ·  {frac * 100:0}% of the hub's storage" : $"{used} frames in the album";
            barColor = frac > 1 ? Theme.Red : frac > 0.9 ? Theme.Orange : Theme.Accent;
        }
        Gfx.Text(g, line, F.Caption, opText.Length > 0 ? p.Text : p.Subtext, new RectangleF(right.X, right.Y, right.Width, S(18)), StringAlignment.Far);
        var track = new RectangleF(right.X, right.Y + S(26), right.Width, S(4));
        Gfx.FillRound(g, track, S(2), p.SwitchOff);
        if (frac > 0) Gfx.FillRound(g, new RectangleF(track.X, track.Y, track.Width * (float)Math.Min(1, frac), track.Height), S(2), barColor);
    }

    // ---- power readings

    static (string Text, Color Color) Health(double v) => v switch
    {
        >= 4.75 => ("Healthy, enough power", Theme.Green),
        >= 4.25 => ("Low, some devices may act up", Theme.Yellow),
        >= 3.75 => ("Very low, devices will be affected", Theme.Orange),
        _ => ("Critical, plug in a 5 V supply", Theme.Red),
    };

    void DrawPower(Graphics g, RectangleF r)
    {
        Gfx.FillRound(g, r, S(12), Theme.P.Card);
        if (link.IsOpen && !link.ReportsPower && !demo)
        {
            // the AudioX/HubX show power on their own screen but don't send it to the PC
            var p = Theme.P;
            Gfx.Text(g, "POWER", F.Section, p.Subtext, new RectangleF(r.X + S(20), r.Y + S(16), S(200), S(20)));
            Gfx.Text(g, IsJadot ? $"The {link.Model.Name()} doesn't send power readings to the PC."
                    : $"The {link.Model.Name()} shows voltage and current on its own Power page.", F.Body, p.Text,
                new RectangleF(r.X, r.Y + r.Height / 2 - S(22), r.Width, S(24)), StringAlignment.Center);
            Gfx.Text(g, IsJadot ? "So there's no graph here." : "It doesn't send the readings to the PC, so there's no graph here. Use \"Showing now\" to switch to it.", F.Caption, p.Subtext,
                new RectangleF(r.X, r.Y + r.Height / 2 + S(4), r.Width, S(20)), StringAlignment.Center);
            return;
        }
        DrawChart(g, RectangleF.Inflate(r, -S(16), -S(14)), history.Count > 0 ? history[^1] : null);
    }

    void DrawChart(Graphics g, RectangleF r, PowerReading? last)
    {
        var p = Theme.P;
        const double window = 60;
        float labelW = S(40);
        var plot = new RectangleF(r.X + labelW, r.Y, r.Width - labelW, r.Height - S(18));
        chartPlot = plot;
        float gap = S(10), vh = (plot.Height - gap) / 2;
        var vr = new RectangleF(plot.X, plot.Y, plot.Width, vh);
        var ar = new RectangleF(plot.X, plot.Y + vh + gap, plot.Width, plot.Height - vh - gap);
        Gfx.FillRound(g, RectangleF.Inflate(vr, S(2), S(2)), S(6), Theme.WithAlpha(p.Segment, 120));
        Gfx.FillRound(g, RectangleF.Inflate(ar, S(2), S(2)), S(6), Theme.WithAlpha(p.Segment, 120));

        // the voltage scale follows the readings so small sags show up
        double vMin = 4.5, vMax = 5.3;
        foreach (var d in history) { vMin = Math.Min(vMin, d.Volts - 0.05); vMax = Math.Max(vMax, d.Volts + 0.05); }
        vMin = Math.Floor(vMin * 10) / 10;
        vMax = Math.Ceiling(vMax * 10) / 10;
        double aMax = 0.5;
        foreach (var d in history) aMax = Math.Max(aMax, d.Total);
        aMax = Math.Ceiling(aMax * 2) / 2;

        var lw = labelW - S(6);
        Gfx.Text(g, $"{vMax:0.0} V", F.Tiny, p.Subtext, new RectangleF(r.X, vr.Y - S(2), lw, S(14)), StringAlignment.Far);
        Gfx.Text(g, $"{vMin:0.0} V", F.Tiny, p.Subtext, new RectangleF(r.X, vr.Bottom - S(12), lw, S(14)), StringAlignment.Far);
        Gfx.Text(g, $"{aMax:0.#} A", F.Tiny, p.Subtext, new RectangleF(r.X, ar.Y - S(2), lw, S(14)), StringAlignment.Far);
        Gfx.Text(g, "0 A", F.Tiny, p.Subtext, new RectangleF(r.X, ar.Bottom - S(12), lw, S(14)), StringAlignment.Far);
        Gfx.Text(g, "last minute", F.Tiny, p.Subtext, new RectangleF(plot.X, plot.Bottom + S(4), plot.Width, S(14)), StringAlignment.Center);

        float Y(double v, double min, double max, RectangleF rr) => (float)(rr.Bottom - (Compat.Clamp(v, min, max) - min) / (max - min) * rr.Height);
        if (4.75 > vMin && 4.75 < vMax)
        {
            using var dash = new Pen(Theme.WithAlpha(Theme.Green, 110), S(1)) { DashPattern = [3f, 3f] };
            g.DrawLine(dash, vr.X, Y(4.75, vMin, vMax, vr), vr.Right, Y(4.75, vMin, vMax, vr));
        }

        DateTime now = history.Count > 0 ? history[^1].Time : DateTime.Now;
        float X(PowerReading d) => plot.Right - (float)((now - d.Time).TotalSeconds / window * plot.Width);
        void Line(Func<PowerReading, double> sel, double min, double max, RectangleF rr, Color c, float width)
        {
            var pts = new List<PointF>();
            foreach (var d in history)
                if ((now - d.Time).TotalSeconds <= window) pts.Add(new PointF(X(d), Y(sel(d), min, max, rr)));
            if (pts.Count < 2) return;
            using var pen = new Pen(c, width) { LineJoin = LineJoin.Round };
            g.DrawLines(pen, pts.ToArray());
        }
        Line(d => d.Volts, vMin, vMax, vr, Theme.Accent, S(2));
        Line(d => d.Total, 0, aMax, ar, Theme.WithAlpha(p.Text, 150), S(1.5));
        Line(d => d.UpperC, 0, aMax, ar, Theme.Ports[0], S(1.75));
        Line(d => d.LowerC, 0, aMax, ar, Theme.Ports[1], S(1.75));
        Line(d => d.APort, 0, aMax, ar, Theme.Ports[2], S(1.75));

        // the readings sit on top of their graphs
        var pill = Theme.Mix(Theme.WithAlpha(p.Card, 255), p.Bg, Theme.IsDark ? 0.25f : 0f);
        void Overlay(RectangleF rr, string label, string value, Color? dot, string? note)
        {
            float lwid = g.MeasureString(label, F.Section).Width, vwid = g.MeasureString(value, F.Big).Width;
            float nwid = note == null ? 0 : g.MeasureString(note, F.Caption).Width + S(16);
            var box = new RectangleF(rr.X + S(6), rr.Y + S(6), S(10) + lwid + S(4) + vwid + nwid + S(8), S(30));
            Gfx.FillRound(g, box, S(8), Theme.WithAlpha(pill, 230));
            float x = box.X + S(10);
            Gfx.Text(g, label, F.Section, p.Subtext, new RectangleF(x, box.Y, lwid + S(2), box.Height));
            x += lwid + S(4);
            Gfx.Text(g, value, F.Big, p.Text, new RectangleF(x, box.Y - S(1), vwid + S(4), box.Height));
            if (note == null) return;
            x += vwid + S(6);
            using (var b = new SolidBrush(dot ?? p.Subtext)) g.FillEllipse(b, x, box.Y + box.Height / 2 - S(4), S(8), S(8));
            Gfx.Text(g, note, F.Caption, p.Subtext, new RectangleF(x + S(12), box.Y, nwid, box.Height));
        }
        if (last != null)
        {
            var (text, c) = Health(last.Volts);
            Overlay(vr, "BUS VOLTAGE", $"{last.Volts:0.00} V", c, text);
            Overlay(ar, "TOTAL", $"{last.Total:0.00} A  ·  {last.Total * last.Volts:0.0} W", null, null);
        }
        else
        {
            Overlay(vr, "BUS VOLTAGE", "–.–– V", null, !link.IsOpen ? "Hub not connected" : "Waiting for readings");
            Overlay(ar, "TOTAL", "–.–– A", null, null);
        }

        // hovering the graph reads out every line at that moment
        if (history.Count < 2 || !plot.Contains(mouse) || menu != null || tileDragging) return;
        var at = now.AddSeconds(-(plot.Right - mouse.X) / plot.Width * window);
        var hit = history.MinBy(d => Math.Abs((d.Time - at).TotalSeconds))!;
        float hx = X(hit);
        using (var cursor = new Pen(Theme.WithAlpha(p.Subtext, 160), S(1)) { DashPattern = [3f, 3f] })
            g.DrawLine(cursor, hx, plot.Y, hx, plot.Bottom);
        (Color C, string Name, double V, string Unit, bool Volt)[] rows =
        [
            (Theme.Accent, "Bus", hit.Volts, "V", true),
            (Theme.Ports[0], "Upper USB-C", hit.UpperC, "A", false),
            (Theme.Ports[1], "Lower USB-C", hit.LowerC, "A", false),
            (Theme.Ports[2], "USB-A", hit.APort, "A", false),
            (Theme.WithAlpha(p.Text, 200), "Total", hit.Total, "A", false),
        ];
        foreach (var row in rows)
        {
            float dy = row.Volt ? Y(row.V, vMin, vMax, vr) : Y(row.V, 0, aMax, ar);
            using var dot = new SolidBrush(row.C);
            g.FillEllipse(dot, hx - S(3.5), dy - S(3.5), S(7), S(7));
        }
        float rowH = S(18), bw = S(176), bh = rowH * (rows.Length + 1) + S(14);
        float bx = hx + S(14) + bw > plot.Right ? hx - S(14) - bw : hx + S(14);
        var tip = new RectangleF(bx, plot.Y + (plot.Height - bh) / 2, bw, bh);
        Gfx.FillRound(g, new RectangleF(tip.X, tip.Y + S(3), tip.Width, tip.Height), S(10), p.Shadow);
        Gfx.FillRound(g, tip, S(10), Theme.IsDark ? Color.FromArgb(255, 44, 44, 46) : Color.White);
        Gfx.StrokeRound(g, tip, S(10), p.Line, S(1));
        double ago = (now - hit.Time).TotalSeconds;
        Gfx.Text(g, ago < 1 ? "now" : $"{ago:0} s ago", F.Section, p.Subtext, new RectangleF(tip.X + S(12), tip.Y + S(7), bw - S(24), rowH));
        for (int i = 0; i < rows.Length; i++)
        {
            float ry = tip.Y + S(7) + rowH * (i + 1);
            using (var dot = new SolidBrush(rows[i].C)) g.FillEllipse(dot, tip.X + S(12), ry + rowH / 2 - S(4), S(8), S(8));
            Gfx.Text(g, rows[i].Name, F.Caption, p.Text, new RectangleF(tip.X + S(26), ry, bw - S(90), rowH));
            Gfx.Text(g, $"{rows[i].V:0.00} {rows[i].Unit}", F.Caption, p.Text, new RectangleF(tip.X + S(12), ry, bw - S(24), rowH), StringAlignment.Far);
        }
    }

    // ---- settings column: everything here changes what the hub's screen shows

    void DrawSettings(Graphics g, RectangleF col)
    {
        var p = Theme.P;
        var tabRect = new RectangleF(col.X, col.Y, col.Width, S(34));
        Segmented(g, tabRect, OneAnimation ? ["Display", "Animation", "Hub"] : ["Display", "Slideshow", "Gestures"], settingsTab,
                  v => { settingsTab = v; settingsScroll = 0; }, true, config: false);

        var view = new RectangleF(col.X, tabRect.Bottom + S(14), col.Width, col.Bottom - tabRect.Bottom - S(14));
        settingsView = view;
        bool live = cfgLoaded;
        int first = elems.Count;
        var state = g.Save();
        g.SetClip(new RectangleF(view.X - S(4), view.Y, view.Width + S(8), view.Height));
        float y0 = view.Y - settingsScroll, y = y0, x = view.X, w = view.Width;
        if (IsUltra) DrawUltraSettings(g, ref y, x, w);
        else if (IsJadot) DrawJadotSettings(g, ref y, x, w);
        else switch (settingsTab)
        {
            case 0:
                Group(g, ref y, x, w, "SCREEN",
                    (RowH, r => ChoiceRow(g, r, "Startup page", "Shown at power-on", ["Power", "Album", "sRGB"], cfg.StartPage, v => cfg.StartPage = (byte)v, live, S(170))),
                    (RowH, r => ChoiceRow(g, r, "Orientation", "Turn the picture", ["0°", "90°", "180°", "270°"],
                        OrientationIndex(cfg.Orientation), v => cfg.Orientation = (byte)new[] { 0, 2, 1, 3 }[v], live, S(170))),
                    (SliderRowH, r => SliderRow(g, r, "Brightness", 1, 30, cfg.Brightness, v => cfg.Brightness = (byte)v, v => $"{v * 100 / 30}%", live)),
                    (RowH, r => ToggleRow(g, r, "follow", "Follow the PC", "Screen sleeps with the computer", cfg.ScreenFollowsPc != 0,
                        v => cfg.ScreenFollowsPc = (byte)(v ? 1 : 0), live)));
                Group(g, ref y, x, w, "PAGES",
                    (RowH, r => DropdownRow(g, r, "Power page", "Look of the readings", ["Mechanical", "Dog", "Flower"], cfg.PowerStyle, v => cfg.PowerStyle = (byte)v, live)),
                    (RowH, r => DropdownRow(g, r, "sRGB page", "SignalRGB pixel shape",
                        ["Square", "Soft square", "Circle", "Oval", "Hollow square", "Outline"], cfg.SrgbStyle, v => cfg.SrgbStyle = (byte)v, live)));
                break;
            case 1:
                Group(g, ref y, x, w, "ALBUM SLIDESHOW",
                    (RowH, r => ChoiceRow(g, r, "Order", "How images follow", ["In order", "Random"], cfg.SlideRandom, v => cfg.SlideRandom = (byte)v, live, S(150))),
                    (SliderRowH, r => SliderRow(g, r, "Next image after", 1, 200, cfg.SlideInterval, v => cfg.SlideInterval = (byte)v, v => $"{v} s", live)),
                    (128f, r => TransitionChips(g, r, live)));
                Group(g, ref y, x, w, "ADDING IMAGES",
                    (RowH, r => ToggleRow(g, r, "fill", "Crop to fill", cfg.AlbumFill != 0 ? "Edges are cut off" : "Black bars keep the whole image",
                        cfg.AlbumFill != 0, v => cfg.AlbumFill = (byte)(v ? 1 : 0), true)),
                    (RowH, r => ToggleRow(g, r, "trim", "Trim long GIFs", "Drop frames that don't fit", cfg.AlbumTrimFrames != 0,
                        v => cfg.AlbumTrimFrames = (byte)(v ? 1 : 0), true)));
                break;
            default:
                Group(g, ref y, x, w, "GESTURES",
                    (RowH, r => DropdownRow(g, r, "Tap", "Knock on the hub once", ["Nothing", "Next page"], cfg.SingleTap, v => cfg.SingleTap = (byte)v, live)),
                    (RowH, r => DropdownRow(g, r, "Double tap", "Knock twice", ["Nothing", "Next page"], cfg.DoubleTap, v => cfg.DoubleTap = (byte)v, live)),
                    (RowH, r => DropdownRow(g, r, "Tilt", "Hub tipped over", ["Nothing", "Rotate screen"], cfg.Tilt, v => cfg.Tilt = (byte)v, live)),
                    (RowH, r => DropdownRow(g, r, "Shake", "Quick shake", ["Nothing", "Next page", "Open web driver"], cfg.Shake, v => cfg.Shake = (byte)v, live)),
                    (SliderRowH, r => SliderRow(g, r, "Shake sensitivity", 0, 70, cfg.ShakeSensitivity, v => cfg.ShakeSensitivity = (byte)v, v => $"{v * 100 / 70}%", live)));
                Group(g, ref y, x, w, "HUB",
                    (56f, r =>
                    {
                        float bw = (r.Width - S(16) * 2 - S(10)) / 2;
                        Button(g, new RectangleF(r.X + S(16), r.Y + S(11), bw, S(34)), "Factory reset", false, live, FactoryReset);
                        Button(g, new RectangleF(r.X + S(16) + bw + S(10), r.Y + S(11), bw, S(34)), "Copy log", false, true, CopyLog);
                    }));
                break;
        }
        g.Restore(state);

        settingsContentH = y - S(20) - y0;
        settingsScroll = Compat.Clamp(settingsScroll, 0, Math.Max(0, settingsContentH - view.Height));
        if (settingsContentH > view.Height)
        {
            float barH = Math.Max(S(30), view.Height * view.Height / settingsContentH);
            float barY = view.Y + (view.Height - barH) * (settingsScroll / (settingsContentH - view.Height));
            Gfx.FillRound(g, new RectangleF(col.Right + S(8), barY, S(4), barH), S(2), Theme.WithAlpha(p.Subtext, 110));
        }
        // rows scrolled out of view must not take clicks
        for (int i = first; i < elems.Count; i++)
        {
            var el = elems[i];
            el.Rc = RectangleF.Intersect(el.Rc, view);
            if (el.Rc.IsEmpty) { el.Click = null; el.Drag = null; }
        }
    }

    static int OrientationIndex(byte v) => v switch { 0 => 0, 2 => 1, 1 => 2, 3 => 3, _ => -1 };

    void Group(Graphics g, ref float y, float x, float w, string title, params (float H, Action<RectangleF> Draw)[] rows)
    {
        var p = Theme.P;
        Gfx.Text(g, title, F.Section, p.Subtext, new RectangleF(x + S(4), y, w, S(20)));
        y += S(24);
        float total = rows.Sum(r => S(r.H));
        Gfx.FillRound(g, new RectangleF(x, y, w, total), S(12), p.Card);
        float yy = y;
        using var line = new Pen(p.Line, S(1));
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0) g.DrawLine(line, x + S(16), yy, x + w, yy);
            rows[i].Draw(new RectangleF(x, yy, w, S(rows[i].H)));
            yy += S(rows[i].H);
        }
        y = yy + S(20);
    }

    // ---- AudioX / HubX settings (a different, smaller set than the Hub Pro's)

    void DrawUltraSettings(Graphics g, ref float y, float x, float w)
    {
        bool live = cfgLoaded && ucfg != null;
        var u = U;
        switch (settingsTab)
        {
            case 0:
                Group(g, ref y, x, w, "SCREEN",
                    (SliderRowH, r => SliderRow(g, r, "Brightness", 30, 90, u.Brightness, v => u.Brightness = v, v => $"{v}%", live)),
                    (RowH, r => ToggleRow(g, r, "follow", "Follow the PC", "Screen sleeps with the computer", u.ScreenFollowsPc,
                        v => u.ScreenFollowsPc = v, live)),
                    (RowH, r => ToggleRow(g, r, "glitch", "Cyberpunk effect", "Glitchy look on the hub's pages", u.Glitch, v => u.Glitch = v, live)));
                var pages = UltraLink.Pages.Where(pg => ultraPages == 0 || (ultraPages & (1 << pg.Id)) != 0).ToArray();
                int cur = Array.FindIndex(pages, pg => pg.Id == ultraPage);
                var rows = new List<(float, Action<RectangleF>)>
                {
                    (RowH, r => DropdownRow(g, r, "Showing now", "Switch the hub's screen", pages.Select(pg => pg.Name).ToArray(), Math.Max(0, cur), v =>
                    {
                        try { ((UltraLink)link).ShowPage(pages[v].Id); ultraPage = pages[v].Id; u.CurrentPage = pages[v].Id; }
                        catch (Exception ex) { AddLog("page switch failed: " + ex.Message); }
                    }, live && ultraPages != 0)),
                };
                if (link.Model == HubModel.AudioX)
                    rows.Add((RowH, r => DropdownRow(g, r, "Power page", "Look of the readings", ["AudioX original", "HubX style"], u.PowerStyle, v => u.PowerStyle = v, live)));
                if (link.Model == HubModel.HubX)
                    rows.Add((RowH, r => ToggleRow(g, r, "tilt", "Tilt to change page", "Tip the hub sideways and back", u.TiltSwitching, v => u.TiltSwitching = v, live)));
                Group(g, ref y, x, w, "PAGES", rows.ToArray());
                break;
            case 1:
                Group(g, ref y, x, w, "ANIMATION",
                    (SliderRowH, r => SliderRow(g, r, "Time per frame", 20, 2000, u.GifInterval, v => u.GifInterval = v,
                        v => v >= 1000 ? $"{v / 1000.0:0.0#} s" : $"{v} ms", live)));
                Group(g, ref y, x, w, "ADDING IMAGES",
                    (RowH, r => ToggleRow(g, r, "fill", "Crop to fill", cfg.AlbumFill != 0 ? "Edges are cut off" : "Black bars keep the whole image",
                        cfg.AlbumFill != 0, v => cfg.AlbumFill = (byte)(v ? 1 : 0), true)),
                    (RowH, r => ToggleRow(g, r, "trim", "Trim long GIFs", "Drop frames that don't fit", cfg.AlbumTrimFrames != 0,
                        v => cfg.AlbumTrimFrames = (byte)(v ? 1 : 0), true)));
                break;
            default:
                Group(g, ref y, x, w, "HUB",
                    (56f, r =>
                    {
                        float bw = (r.Width - S(16) * 2 - S(10)) / 2;
                        Button(g, new RectangleF(r.X + S(16), r.Y + S(11), bw, S(34)), "Factory reset", false, live, FactoryReset);
                        Button(g, new RectangleF(r.X + S(16) + bw + S(10), r.Y + S(11), bw, S(34)), "Copy log", false, true, CopyLog);
                    }));
                break;
        }
    }

    // ---- Jadot V1 Pro settings: brightness, orientation and sleep are what its firmware takes from the PC

    void DrawJadotSettings(Graphics g, ref float y, float x, float w)
    {
        bool live = cfgLoaded && jcfg != null;
        var j = jcfg ?? new JadotConfig { Brightness = 180 };
        switch (settingsTab)
        {
            case 0:
                Group(g, ref y, x, w, "SCREEN",
                    (SliderRowH, r => SliderRow(g, r, "Brightness", 0, 255, j.Brightness, v => j.Brightness = v, v => $"{v * 100 / 255}%", live)),
                    (RowH, r => ChoiceRow(g, r, "Orientation", "Turn the picture", ["0°", "90°", "180°", "270°"], j.Rotation, v => j.Rotation = v, live, S(170))),
                    (RowH, r => ToggleRow(g, r, "follow", "Follow the PC", "Screen sleeps with the computer", j.FollowPc, v => j.FollowPc = v, live)));
                break;
            case 1:
                Group(g, ref y, x, w, "ANIMATION",
                    (SliderRowH, r => SliderRow(g, r, "Time per image", 1, 60, jadotStillSecs, v => jadotStillSecs = v, v => $"{v} s", true)));
                Group(g, ref y, x, w, "ADDING IMAGES",
                    (RowH, r => ToggleRow(g, r, "fill", "Crop to fill", cfg.AlbumFill != 0 ? "Edges are cut off" : "Black bars keep the whole image",
                        cfg.AlbumFill != 0, v => cfg.AlbumFill = (byte)(v ? 1 : 0), true)),
                    (RowH, r => ToggleRow(g, r, "trim", "Trim long GIFs", "Drop frames that don't fit", cfg.AlbumTrimFrames != 0,
                        v => cfg.AlbumTrimFrames = (byte)(v ? 1 : 0), true)));
                break;
            default:
                Group(g, ref y, x, w, "HUB",
                    (56f, r => Button(g, new RectangleF(r.X + S(16), r.Y + S(11), r.Width - S(32), S(34)), "Copy log", false, true, CopyLog)));
                break;
        }
    }

    void ConfigEdited()
    {
        sendTimer.Stop();
        sendTimer.Start();
        Invalidate();
    }

    void ToggleRow(Graphics g, RectangleF r, string key, string title, string detail, bool value, Action<bool> set, bool live)
    {
        var p = Theme.P;
        Elem? el = live ? AddElem(r, () => { set(!value); ConfigEdited(); }) : null;
        if (el != null && IsHover(el)) Gfx.FillRound(g, new RectangleF(r.X + S(4), r.Y + S(3), r.Width - S(8), r.Height - S(6)), S(8), p.Hover);
        float textW = r.Width - S(16) - S(SwitchW) - S(28);
        Gfx.Text(g, title, F.Body, live ? p.Text : Theme.WithAlpha(p.Text, 110), new RectangleF(r.X + S(16), r.Y + S(9), textW, S(20)));
        Gfx.Text(g, detail, F.Caption, live ? p.Subtext : Theme.WithAlpha(p.Subtext, 110), new RectangleF(r.X + S(16), r.Y + S(30), textW, S(18)));
        DrawSwitch(g, new RectangleF(r.Right - S(16) - S(SwitchW), r.Y + (r.Height - S(SwitchH)) / 2, S(SwitchW), S(SwitchH)), key, value, live);
    }

    void DrawSwitch(Graphics g, RectangleF sr, string key, bool value, bool live)
    {
        var p = Theme.P;
        knobGoal[key] = value ? 1 : 0;
        if (!knobNow.TryGetValue(key, out float t)) knobNow[key] = t = value ? 1 : 0;
        Gfx.FillRound(g, sr, sr.Height / 2, Theme.WithAlpha(Theme.Mix(p.SwitchOff, Theme.SwitchOn, t), live ? 255 : 110));
        float d = sr.Height - S(4), kx = sr.X + S(2) + t * (sr.Width - d - S(4));
        using var shadow = new SolidBrush(Color.FromArgb(50, 0, 0, 0));
        using var knob = new SolidBrush(Theme.WithAlpha(Theme.White, live ? 255 : 150));
        g.FillEllipse(shadow, kx, sr.Y + S(3), d, d);
        g.FillEllipse(knob, kx, sr.Y + S(2), d, d);
    }

    void SliderRow(Graphics g, RectangleF r, string label, int lo, int hi, int value, Action<int> set, Func<int, string> fmt, bool live)
    {
        var p = Theme.P;
        var track = new RectangleF(r.X + S(18), r.Y + S(35), r.Width - S(36), S(4));
        Elem? el = live ? AddElem(r, null, pt =>
        {
            float f = Compat.Clamp((pt.X - track.X) / Math.Max(1, track.Width), 0, 1);
            int v = Compat.Clamp(lo + (int)Math.Round(f * (hi - lo)), lo, hi);
            set(v);
            ConfigEdited();
        }) : null;
        value = Compat.Clamp(value, lo, hi);
        var text = live ? p.Text : Theme.WithAlpha(p.Text, 110);
        var sub = live ? p.Subtext : Theme.WithAlpha(p.Subtext, 110);
        Gfx.Text(g, label, F.Caption, text, new RectangleF(r.X + S(16), r.Y + S(8), r.Width - S(100), S(18)));
        Gfx.Text(g, fmt(value), F.Caption, sub, new RectangleF(r.Right - S(16) - S(90), r.Y + S(8), S(90), S(18)), StringAlignment.Far);
        float t = (float)(value - lo) / (hi - lo);
        float kx = track.X + t * track.Width, ky = track.Y + track.Height / 2;
        Gfx.FillRound(g, track, S(2), p.SwitchOff);
        Gfx.FillRound(g, new RectangleF(track.X, track.Y, kx - track.X, track.Height), S(2), live ? Theme.Accent : p.Line);
        bool hot = el != null && (IsHover(el) || dragElem != null && dragRect == r);
        float kr = hot ? S(9) : S(8);
        using var shadow = new SolidBrush(Color.FromArgb(50, 0, 0, 0));
        using var knob = new SolidBrush(live ? Theme.White : Theme.Mix(Theme.White, p.Line, 0.5f));
        g.FillEllipse(shadow, kx - kr, ky - kr + S(1), kr * 2, kr * 2);
        g.FillEllipse(knob, kx - kr, ky - kr, kr * 2, kr * 2);
    }

    void Segmented(Graphics g, RectangleF r, string[] labels, int selected, Action<int> pick, bool live, bool config = true)
    {
        var p = Theme.P;
        Gfx.FillRound(g, r, S(9), p.Segment);
        float w = r.Width / labels.Length;
        for (int i = 0; i < labels.Length; i++)
        {
            int idx = i;
            var seg = new RectangleF(r.X + w * i, r.Y, w, r.Height);
            Elem? el = live ? AddElem(seg, () => { pick(idx); if (config) ConfigEdited(); else Invalidate(); }) : null;
            var pill = new RectangleF(seg.X + S(2), seg.Y + S(2), seg.Width - S(4), seg.Height - S(4));
            if (i == selected)
            {
                Gfx.FillRound(g, new RectangleF(pill.X, pill.Y + S(1), pill.Width, pill.Height), S(7), p.Shadow);
                Gfx.FillRound(g, pill, S(7), Theme.WithAlpha(p.SegmentOn, live ? 255 : 120));
            }
            else if (el != null && IsHover(el)) Gfx.FillRound(g, pill, S(7), Theme.WithAlpha(p.SegmentOn, 110));
            Gfx.Text(g, labels[i], i == selected ? F.Section : F.Caption, live ? p.Text : Theme.WithAlpha(p.Text, 110), seg, StringAlignment.Center);
        }
    }

    void ChoiceRow(Graphics g, RectangleF r, string title, string detail, string[] labels, int selected, Action<int> pick, bool live, float segW)
    {
        var p = Theme.P;
        var seg = new RectangleF(r.Right - S(12) - segW, r.Y + (r.Height - S(30)) / 2, segW, S(30));
        float textW = seg.X - r.X - S(24);
        Gfx.Text(g, title, F.Body, live ? p.Text : Theme.WithAlpha(p.Text, 110), new RectangleF(r.X + S(16), r.Y + S(9), textW, S(20)));
        Gfx.Text(g, detail, F.Caption, live ? p.Subtext : Theme.WithAlpha(p.Subtext, 110), new RectangleF(r.X + S(16), r.Y + S(30), textW, S(18)));
        Segmented(g, seg, labels, selected, pick, live);
    }

    void DropdownRow(Graphics g, RectangleF r, string title, string detail, string[] names, int selected, Action<int> pick, bool live)
    {
        var p = Theme.P;
        float bw = S(134);
        var button = new RectangleF(r.Right - S(12) - bw, r.Y + (r.Height - S(32)) / 2, bw, S(32));
        float textW = button.X - r.X - S(24);
        Gfx.Text(g, title, F.Body, live ? p.Text : Theme.WithAlpha(p.Text, 110), new RectangleF(r.X + S(16), r.Y + S(9), textW, S(20)));
        Gfx.Text(g, detail, F.Caption, live ? p.Subtext : Theme.WithAlpha(p.Subtext, 110), new RectangleF(r.X + S(16), r.Y + S(30), textW, S(18)));
        string value = selected >= 0 && selected < names.Length ? names[selected] : "–";
        if (live)
        {
            bool open = menu != null && menu.Anchor == button;
            IconButton(g, button, null, value, open, () =>
            {
                menu = new MenuState(button, names, selected, v => { pick(v); ConfigEdited(); });
            });
        }
        else
        {
            Gfx.StrokeRound(g, button, S(10), Theme.WithAlpha(p.Line, 120), S(1));
            Gfx.Text(g, value, F.Caption, Theme.WithAlpha(p.Text, 110), new RectangleF(button.X + S(12), button.Y, button.Width - S(20), button.Height));
        }
    }

    void TransitionChips(Graphics g, RectangleF r, bool live)
    {
        var p = Theme.P;
        Gfx.Text(g, "Transitions", F.Body, live ? p.Text : Theme.WithAlpha(p.Text, 110), new RectangleF(r.X + S(16), r.Y + S(9), r.Width - S(32), S(20)));
        Gfx.Text(g, "Between still images, picked at random", F.Caption, live ? p.Subtext : Theme.WithAlpha(p.Subtext, 110),
                 new RectangleF(r.X + S(16), r.Y + S(30), r.Width - S(32), S(18)));
        string[] names = ["Instant", "Wipe ↓", "Wipe ↑", "Wipe →", "Wipe ←", "Fade", "Crossfade", "Blocks"];
        float gap = S(6), cw = (r.Width - S(32) - 3 * gap) / 4, ch = S(28);
        for (int i = 0; i < 8; i++)
        {
            int bit = i;
            var c = new RectangleF(r.X + S(16) + i % 4 * (cw + gap), r.Y + S(56) + i / 4 * (ch + gap), cw, ch);
            bool on = (cfg.Transitions & (1 << i)) != 0;
            Elem? el = live ? AddElem(c, () =>
            {
                ushort v = (ushort)(cfg.Transitions ^ (1 << bit));
                if ((v & 0xFF) != 0) { cfg.Transitions = v; ConfigEdited(); }
            }) : null;
            var fill = on ? Theme.WithAlpha(Theme.Accent, live ? 60 : 30) : p.Segment;
            if (el != null && IsHover(el)) fill = on ? Theme.WithAlpha(Theme.Accent, 90) : p.Hover;
            Gfx.FillRound(g, c, S(8), fill);
            if (on) Gfx.StrokeRound(g, c, S(8), Theme.WithAlpha(Theme.Accent, live ? 200 : 90), S(1));
            Gfx.Text(g, names[i], on ? F.Section : F.Caption, live ? p.Text : Theme.WithAlpha(p.Text, 110), c, StringAlignment.Center);
        }
    }

    void DrawMenu(Graphics g, MenuState ms, float limit)
    {
        var p = Theme.P;
        float rowH = S(34), width = Math.Max(ms.Anchor.Width, S(180));
        float h = rowH * ms.Names.Length + S(8);
        float y = ms.Anchor.Bottom + S(6);
        if (y + h > limit - S(8)) y = ms.Anchor.Y - S(6) - h;
        var box = new RectangleF(ms.Anchor.Right - width, y, width, h);
        Gfx.FillRound(g, new RectangleF(box.X, box.Y + S(3), box.Width, box.Height), S(12), p.Shadow);
        Gfx.FillRound(g, box, S(12), Theme.IsDark ? Color.FromArgb(255, 44, 44, 46) : Color.White);
        Gfx.StrokeRound(g, box, S(12), p.Line, S(1));
        for (int i = 0; i < ms.Names.Length; i++)
        {
            int idx = i;
            var row = new RectangleF(box.X + S(4), box.Y + S(4) + rowH * i, box.Width - S(8), rowH);
            var el = AddElem(row, () => { menu = null; ms.Pick(idx); });
            el.Menu = true;
            if (IsHover(el)) Gfx.FillRound(g, row, S(8), p.Hover);
            float tx = S(12);
            if (ms.Glyphs != null)
            {
                Gfx.Text(g, ms.Glyphs[i], F.Icon, p.Text, new RectangleF(row.X + S(10), row.Y, S(22), row.Height), StringAlignment.Center);
                tx = S(40);
            }
            Gfx.Text(g, ms.Names[i], F.Body, p.Text, new RectangleF(row.X + tx, row.Y, row.Width - tx - S(34), row.Height));
            if (i == ms.Selected)
                Gfx.Text(g, Glyphs.Check, F.Icon, Theme.Accent, new RectangleF(row.Right - S(30), row.Y, S(22), row.Height), StringAlignment.Center);
        }
    }

    // ================= app settings =================

    void SetThemeMode(int mode)
    {
        themeMode = mode;
        Registry.SetValue(@"HKEY_CURRENT_USER\" + AppKey, "Theme", mode, RegistryValueKind.DWord);
        ApplyTheme();
    }

    static bool StartsWithWindows()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue("HubScreen") is string;
    }

    void SetStartWithWindows(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue("HubScreen", $"\"{Application.ExecutablePath}\" --tray");
        else k.DeleteValue("HubScreen", false);
        startWithWindows = on;
        Invalidate();
    }

    void ToggleOnTop()
    {
        onTop = !onTop;
        if (selfTest == null) TopMost = onTop;
        Registry.SetValue(@"HKEY_CURRENT_USER\" + AppKey, "OnTop", onTop ? 1 : 0, RegistryValueKind.DWord);
        Invalidate();
    }

    void CopyLog()
    {
        try { Clipboard.SetText(log.Count > 0 ? string.Join(Environment.NewLine, log) : "(empty)"); SetOp("Log copied to the clipboard", 100, 3); }
        catch (Exception ex) { AddLog("clipboard: " + ex.Message); }
    }

    void FactoryReset()
    {
        if (MessageBox.Show(this, "Reset every hub setting to its factory default?", "Factory reset",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        try
        {
            link.FactoryReset();
            AddLog("factory reset sent");
            var t = new System.Windows.Forms.Timer { Interval = 800 };
            t.Tick += (_, _) => { t.Stop(); t.Dispose(); try { link.RequestConfig(); } catch { } };
            t.Start();
        }
        catch (Exception ex) { AddLog("factory reset failed: " + ex.Message); }
    }

    // ================= album operations =================

    int MaxFrames => link.Info?.MaxFrames ?? 0;

    void PickFiles()
    {
        using var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Filter = "Images (*.jpg;*.jpeg;*.png;*.bmp;*.gif)|*.jpg;*.jpeg;*.png;*.bmp;*.gif|All files|*.*",
            Title = "Add images to the hub album",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK) AddFiles(dlg.FileNames);
    }

    void AddFiles(IEnumerable<string> files)
    {
        var errors = new StringBuilder();
        foreach (var f in files)
        {
            try
            {
                int maxFrames = 0;
                if (cfg.AlbumTrimFrames != 0 && MaxFrames > 0)
                    maxFrames = Math.Max(1, MaxFrames - ImageCodec.TotalFrames(album));
                var img = ImageCodec.Load(f, cfg.AlbumFill != 0, maxFrames);
                if (IsUltra && ucfg != null && album.Count == 0 && img.Frames.Count > 1) ucfg.GifInterval = img.DelayMs;
                album.Add(img);
            }
            catch (Exception ex) { errors.AppendLine($"{Path.GetFileName(f)}: {ex.Message}"); }
        }
        Invalidate();
        if (errors.Length > 0)
        {
            if (selfTest != null) AddLog("add failed: " + errors);
            else MessageBox.Show(this, errors.ToString(), "Some files could not be loaded", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    void WriteAlbum()
    {
        if (link.Info == null) return;
        if (!OneAnimation && album.Count == 0 && selfTest == null &&
            MessageBox.Show(this, "The album is empty, so this removes every image from the hub. Continue?", "Write empty album",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        try
        {
            int bytes = link.WriteAlbum(album, IsJadot ? jadotStillSecs * 1000 : U.GifInterval);
            SetOp($"Starting write ({bytes / 1024} KB)", 0);
        }
        catch (InvalidOperationException ex)
        {
            if (selfTest != null) AddLog("write refused: " + ex.Message);
            else MessageBox.Show(this, ex.Message, "Can't write to the hub", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex) { SetOp("Write failed: " + ex.Message, -1, 6); }
    }

    void StartReadBack()
    {
        if (link.Info == null) return;
        try
        {
            readBackDone = false;
            link.StartReadBack();
            SetOp("Reading the album from the hub", 0);
        }
        catch (Exception ex) { SetOp("Read failed: " + ex.Message, -1, 6); }
    }

    void ClearHub()
    {
        if (link.Info == null) return;
        if (MessageBox.Show(this, IsUltra ? "Erase the animation stored on the hub?" : "Erase every image stored on the hub?", "Clear hub",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        try
        {
            link.ClearAlbum();
            foreach (var a in album) a.Dispose();
            album.Clear();
            anim.Clear();
            SetOp("Hub album cleared", 100, 4);
        }
        catch (Exception ex) { SetOp("Clear failed: " + ex.Message, -1, 6); }
    }

    void OnReadBack(byte[] data)
    {
        try
        {
            var imgs = ImageCodec.Parse(data);
            foreach (var a in album) a.Dispose();
            album.Clear();
            anim.Clear();
            album.AddRange(imgs);
            folderScroll = 0;
            SetOp($"Read {imgs.Count} image{(imgs.Count == 1 ? "" : "s")} from the hub", 100, 4);
        }
        catch (Exception ex) { SetOp("Could not read the hub's album: " + ex.Message, -1, 6); }
        readBackDone = true;
    }

    void OnFlashProgress(string stage, double pct)
    {
        string what = stage switch { "erase" => "Erasing", "write" => "Writing", "read" => "Reading", _ => stage };
        SetOp($"{what}… {pct:0}%", pct);
    }

    /// <summary>
    /// Shows an operation line over the storage meter. With holdSeconds it is a finished
    /// result that stays for that long; otherwise it is a running operation at pct.
    /// </summary>
    void SetOp(string text, double pct, double holdSeconds = 0)
    {
        bool finished = holdSeconds > 0;
        opText = text;
        opPct = finished ? -1 : pct;
        opUntil = DateTime.Now.AddSeconds(finished ? holdSeconds : 3600);
        if (finished || pct == 0) AddLog(text);
        // mirror it on the taskbar button; a failure stays red until the message goes
        if (IsHandleCreated)
            TaskbarProgress.Set(Handle, !finished ? TaskbarProgress.State.Normal : pct < 0 ? TaskbarProgress.State.Error : TaskbarProgress.State.None,
                                finished ? 100 : pct);
        Invalidate();
    }

    // ================= connection / device events =================

    void SendConfigNow()
    {
        if (!link.IsOpen || !cfgLoaded) return;
        try { link.SendConfig(IsUltra ? U.Pack() : IsJadot ? (jcfg ?? new JadotConfig()).Pack() : cfg.Pack()); }
        catch (Exception ex) { AddLog("send config failed: " + ex.Message); }
    }

    void TryConnect()
    {
        if (link.IsOpen) return;
        var found = HubDevice.Find();
        if (found == null)
        {
            SetStatus("Plug in the hub", null);
            return;
        }
        var (port, model) = found.Value;
        UseModel(model);
        try
        {
            link.Open(port);
            lastConnectError = null;
            SetStatus($"{link.PortName}  ·  connecting", null);
            AddLog($"opened {port}");
        }
        catch (UnauthorizedAccessException)
        {
            SetStatus(model == HubModel.Jadot ? "The Jadot screen is in use by another app (close the jadot.cn tab and desktop tool)"
                : $"{port} is in use by another app (close the hmlab.tech tab)", Theme.Orange);
            if (lastConnectError != "busy") AddLog($"{port} busy");
            lastConnectError = "busy";
        }
        catch (Exception ex)
        {
            SetStatus($"{(model == HubModel.Jadot ? "Jadot screen" : port)}: {ex.Message}", Theme.Red);
            if (lastConnectError != ex.Message) AddLog("open failed: " + ex.Message);
            lastConnectError = ex.Message;
        }
    }

    void SetStatus(string text, Color? c)
    {
        if (text == statusText && c == statusColor) return;
        statusText = text;
        statusColor = c;
        Invalidate();
    }

    void OnInfo(DeviceInfo info)
    {
        if (link is UltraLink { State: 1 })
        {
            SetStatus($"{link.PortName}  ·  the hub is waiting for a firmware update: run the hmlab.tech driver once", Theme.Orange);
            AddLog($"hw_id=0x{info.HwId:X8} fw={info.FwText} in firmware update mode");
            return;
        }
        string note = link is HubLink && info.FwVersion != 0x010307 ? "  ·  web driver expects 1.3.7"
            : link is JadotLink { Board: { } b } ? $"  ·  {b.Variant} board, up to {b.MaxFrames} frames" : "";
        SetStatus($"{link.PortName}  ·  firmware {info.FwText}  ·  {Math.Round(info.FlashSize / 1048576.0)} MB storage{note}", null);
        AddLog($"hw_id=0x{info.HwId:X8} fw={info.FwText} flash={info.FlashSize} maxFrames={info.MaxFrames}");
        try { link.RequestConfig(); } catch (Exception ex) { AddLog("config request failed: " + ex.Message); }
    }

    void OnConfig(byte[] body)
    {
        try
        {
            if (IsUltra) ucfg = UltraConfig.Unpack(body);
            else if (IsJadot) jcfg = JadotConfig.Unpack(body);
            else cfg = HubConfig.Unpack(body);
            cfgLoaded = true;
            AddLog("config: " + Compat.Hex(body));
            Invalidate();
        }
        catch (Exception ex) { AddLog("bad config: " + ex.Message); }
    }

    void OnPower(PowerReading r)
    {
        history.Add(r);
        var cutoff = r.Time.AddSeconds(-65);
        int drop = history.FindIndex(x => x.Time >= cutoff);
        if (drop > 0) history.RemoveRange(0, drop);
        string tip = $"HM Hub · {r.Volts:0.00} V · {r.Total:0.00} A";
        tray.Text = tip.Length > 63 ? tip[..63] : tip;
        if (Visible) Invalidate();
    }

    void OnDisconnected()
    {
        cfgLoaded = false;
        ultraPages = 0;
        SetStatus("Hub disconnected", Theme.Orange);
        AddLog("disconnected");
        if (opPct >= 0 && opText.Length > 0) SetOp("Interrupted, the hub was disconnected", -1, 6);
    }

    void AddLog(string s)
    {
        log.Add($"{DateTime.Now:HH:mm:ss}  {s}");
        if (log.Count > 300) log.RemoveAt(0);
    }

    // ================= demo (HUBSCREEN_DEMO=1): fake hub for screenshots =================

    void StartDemo()
    {
        cfgLoaded = true;
        cfg.Brightness = 22;
        cfg.SlideInterval = 10;
        cfg.Transitions = 0b0010_0110;
        cfg.ShakeSensitivity = 35;
        SetStatus("COM6  ·  firmware 1.3.7  ·  16 MB storage", null);
        var rnd = new Random(3);
        var start = DateTime.Now.AddSeconds(-60);
        for (int i = 0; i <= 120; i++)
        {
            double t = i / 2.0;
            history.Add(new PowerReading(start.AddSeconds(t), 5.02 - 0.05 * Math.Max(0, Math.Sin(t / 6)) + rnd.NextDouble() * 0.01,
                0.42 + 0.3 * Math.Max(0, Math.Sin(t / 5)), 0.9 + 0.05 * rnd.NextDouble(), 0.12 + (t > 35 ? 0.35 : 0)));
        }
        var tick = new System.Windows.Forms.Timer { Interval = 500 };
        tick.Tick += (_, _) =>
        {
            var l = history[^1];
            OnPower(l with { Time = DateTime.Now, Volts = 5.0 + rnd.NextDouble() * 0.03 });
        };
        tick.Start();
    }

    // ================= self test =================

    async Task RunSelfTest()
    {
        var st = selfTest!;
        try
        {
            if (st.AddFiles.Length > 0) { await Task.Delay(1500); AddFiles(st.AddFiles); }
            var until = DateTime.Now.AddSeconds(st.Seconds);
            while (DateTime.Now < until) await Task.Delay(100);

            if (st.ReadBack && link.Info != null)
            {
                StartReadBack();
                var limit = DateTime.Now.AddSeconds(180);
                while (!readBackDone && DateTime.Now < limit) await Task.Delay(200);
                AddLog(readBackDone ? "selftest: read-back done" : "selftest: read-back timed out");
            }

            void Shot(string name)
            {
                foreach (var k in knobGoal.Keys.ToList()) knobNow[k] = knobGoal[k];   // switches mid-animation would look wrong
                using var bmp = new Bitmap(ClientSize.Width, ClientSize.Height);
                using (var g = Graphics.FromImage(bmp)) OnPaint(new PaintEventArgs(g, new Rectangle(Point.Empty, ClientSize)));
                bmp.Save(Path.Combine(st.Dir, name));
            }
            Shot("page0.png");
            mouse = new PointF(folderView.X + lastLayout.W + lastLayout.Gap + S(60), folderView.Y + S(40));   // hover the first image
            Shot("page0-hover.png");
            mouse = new PointF(chartPlot.X + chartPlot.Width * 0.6f, chartPlot.Y + chartPlot.Height / 2);
            Shot("page0-chart.png");
            mouse = new PointF(-1, -1);
            settingsTab = 1;
            Shot("page1.png");
            settingsTab = 2;
            Shot("page2.png");
            settingsTab = 0;

            var sb = new StringBuilder();
            sb.AppendLine($"port: {link.PortName} open={link.IsOpen} demo={demo}");
            sb.AppendLine($"info: {link.Info}");
            sb.AppendLine($"configLoaded: {cfgLoaded}  packed: {Compat.Hex(cfg.Pack())}");
            SetOp("Writing… 40%", 40);
            sb.AppendLine($"taskbar progress: {TaskbarProgress.Available}");
            if (Environment.GetEnvironmentVariable("HUBSCREEN_SELFTEST_FLASH") is { Length: > 0 } flashPath)
            {
                // codec check: the album as flash bytes, parsed back
                var flash = ImageCodec.Build(album, 16 * 1024 * 1024);
                File.WriteAllBytes(flashPath, flash);
                var back = ImageCodec.Parse(flash);
                sb.AppendLine($"flash: {flash.Length} bytes, parsed back {back.Count} entries, {ImageCodec.TotalFrames(back)} frames, names {string.Join(",", back.Select(b => b.Name))}");
                foreach (var b in back) b.Dispose();
            }
            if (sim != null)
            {
                var u = (UltraLink)link;
                var original = sim.Config.ToArray();
                sb.AppendLine($"ultra: model={link.Model.Name()} state={u.State} pages=0x{ultraPages:X} page={ultraPage} cfg={(ucfg != null ? "loaded" : "missing")}");
                if (ucfg != null)
                {
                    ucfg.Brightness = 45;
                    ucfg.Glitch = true;
                    SendConfigNow();
                    u.ShowPage(5);
                    await Task.Delay(800);
                    bool kept = sim.Config.Length == original.Length && sim.Config.Where((b, i) => i != 5 && i != 15 && b != original[i]).Count() == 0;
                    sb.AppendLine($"ultra settings: writes={sim.ConfigWrites} brightness={sim.Config[5]} glitch={sim.Config[15]} otherBytesKept={kept} simPage={sim.Page} uiPage={ultraPage}");
                }
                opText = "";
                WriteAlbum();
                var limit = DateTime.Now.AddSeconds(90);
                while (link.Busy && DateTime.Now < limit) await Task.Delay(100);
                await Task.Delay(600);
                var expect = ImageCodec.BuildFrames(album, littleEndian: true);
                bool same = sim.Image != null && sim.Image.SequenceEqual(expect);
                sb.AppendLine($"ultra upload: busy={link.Busy} frames={sim.Frames} interval={sim.Interval} bytes={sim.Image?.Length} match={same} cfgFrames={(sim.Config.Length > 8 ? sim.Config[7] | (sim.Config[8] << 8) : -1)} op='{opText}' events='{sim.Events.Trim()}'");
                Shot("page-ultra-done.png");
            }
            if (jsim != null)
            {
                var jl = (JadotLink)link;
                sb.AppendLine($"jadot: board={jl.Board} info={link.Info} cfg={(jcfg != null ? Compat.Hex(jcfg.Pack()) : "missing")}");
                if (jcfg != null)
                {
                    jcfg.Brightness = 99;
                    jcfg.Rotation = 2;
                    SendConfigNow();
                    await Task.Delay(800);
                    sb.AppendLine($"jadot settings: writes={jsim.DisplayWrites} brightness={jsim.Brightness} rotation={jsim.Rotation} follow={jsim.FollowPc}");
                }
                opText = "";
                WriteAlbum();
                var limit = DateTime.Now.AddSeconds(90);
                while (link.Busy && DateTime.Now < limit) await Task.Delay(100);
                await Task.Delay(300);
                var expect = JadotLink.BuildGfm1(album, jadotStillSecs * 1000, jl.Board?.MaxFps ?? 45);
                bool same = jsim.Data != null && jsim.Data.SequenceEqual(expect);
                sb.AppendLine($"jadot upload: busy={link.Busy} bytes={jsim.Data?.Length} expected={expect.Length} match={same} erases={jsim.PreErases} op='{opText}' events='{jsim.Events.Trim()}'");
                if (jsim.Data != null)
                {
                    int n = jsim.Data[10] | (jsim.Data[11] << 8);
                    var delays = Enumerable.Range(0, Math.Min(n, 8)).Select(i => jsim.Data[56 + i * 2] | (jsim.Data[57 + i * 2] << 8));
                    sb.AppendLine($"jadot gfm: frames={n} w={jsim.Data[6] | (jsim.Data[7] << 8)} h={jsim.Data[8] | (jsim.Data[9] << 8)} delays={string.Join(",", delays)}");
                }
                Shot("page-jadot-done.png");
                settingsTab = 0;
                Shot("page-jadot-settings.png");
            }
            sb.AppendLine($"readings: {history.Count}");
            foreach (var r in history.TakeLast(3)) sb.AppendLine($"  {r}");
            sb.AppendLine($"album: {album.Count} entries, {ImageCodec.TotalFrames(album)} frames");
            foreach (var a in album) sb.AppendLine($"  {a.Name} frames={a.Frames.Count} delay={a.DelayMs}");
            sb.AppendLine("log:");
            foreach (var l in log) sb.AppendLine("  " + l);
            File.WriteAllText(Path.Combine(st.Dir, "status.txt"), sb.ToString());
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(st.Dir, "error.txt"), ex.ToString());
        }
        link.Close();
        Environment.Exit(0);
    }
}
