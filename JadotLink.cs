using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace HubScreen;

/// <summary>Packet-oriented bulk pipe pair: WinUSB on real hardware, an in-memory fake in the self-test.</summary>
public interface IBulkPipe : IDisposable
{
    void Write(byte[] data, int offset, int count, int timeoutMs);
    /// <summary>Reads one transfer of up to <paramref name="buf"/>.Length bytes; returns 0 on timeout.</summary>
    int Read(byte[] buf, int timeoutMs);
    /// <summary>Vendor request to the device with no data stage.</summary>
    void VendorOut(byte request, ushort value, ushort index);
}

/// <summary>Display settings of a Jadot screen, as the 4 bytes the window edits.</summary>
public sealed class JadotConfig
{
    public int Brightness;      // 0..255
    public bool ScreenOff;      // reported only
    public int Rotation;        // 0..3
    public bool FollowPc;       // screen sleeps with the computer

    public byte[] Pack() => [(byte)Compat.Clamp(Brightness, 0, 255), (byte)(ScreenOff ? 1 : 0), (byte)Compat.Clamp(Rotation, 0, 3), (byte)(FollowPc ? 1 : 0)];
    public static JadotConfig Unpack(byte[] b) => new() { Brightness = b[0], ScreenOff = b[1] != 0, Rotation = b[2] & 3, FollowPc = b[3] != 0 };
}

/// <summary>What the "JED," reply says about the screen and its storage.</summary>
public sealed record JadotBoard(string Variant, int Model, int Width, int Height, long MaxPayload, int MaxFrames, int MaxFps, bool Gfm1, string[] Caps);

/// <summary>
/// Link to the Jadot (佳点) V1 / V1 Pro screen hub: STM32 VID 0x0483 PID 0x66AA/0x66AB (also 0x2E3C:0x5753),
/// vendor-class bulk endpoints reached through WinUSB. Reverse-engineered from the jadot.cn web tool.
/// Host commands are binary, [0xA5 0x5A cmd ...]; the device answers with short text lines in 64-byte packets.
/// The album is one GFM1 sequence: 56-byte header, a u16 delay per frame, then RGB565 (big-endian) frames.
/// All I/O runs on one worker thread; events fire there.
/// </summary>
public sealed class JadotLink : HubDevice
{
    public static readonly (ushort Vid, ushort Pid)[] UsbIds = [(0x0483, 0x66AA), (0x0483, 0x66AB), (0x2E3C, 0x5753)];

    const byte H0 = 0xA5, H1 = 0x5A;
    const byte CmdStart = 1, CmdReset = 3, CmdPreErase = 4, CmdJedec = 7, CmdDisplay = 8, CmdPing = 9, CmdFirmware = 12;
    const byte DispStatus = 252, DispFollowPc = 253, DispRotation = 254, DispBrightness = 255;
    const int GfmHeader = 56;
    const long DefaultMaxPayload = 33550336, BigMaxPayload = 67104768;

    public override HubModel Model => HubModel.Jadot;
    public override string DisplayName => Board?.Variant switch
    {
        "V1P" => "Jadot V1 Pro",
        "V1" => "Jadot V1",
        "V2" => "Jadot V2",
        _ => "Jadot screen",
    };
    public override bool CanClear => false;
    public override bool CanFactoryReset => false;

    IBulkPipe? pipe;
    Thread? worker;
    BlockingCollection<Action>? queue;
    volatile bool closing, busy;
    ushort productId;
    byte[]? lastCfg;
    uint fwWord;
    public JadotBoard? Board { get; private set; }

    public override bool IsOpen => pipe != null;
    public override bool Busy => busy;

    public override void Open(string devicePath)
    {
        Close();
        var p = WinUsbPipe.Open(devicePath);
        var m = System.Text.RegularExpressions.Regex.Match(devicePath, @"pid_([0-9a-f]{4})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Start(p, "USB", m.Success ? Convert.ToUInt16(m.Groups[1].Value, 16) : (ushort)0);
    }

    /// <summary>Runs over any pipe (the self-test uses an in-memory one).</summary>
    public void Start(IBulkPipe p, string name, ushort pid = 0x66AA)
    {
        Close();
        closing = false;
        pipe = p;
        productId = pid;
        PortName = name;
        Info = null;
        Board = null;
        lastCfg = null;
        queue = new BlockingCollection<Action>();
        worker = new Thread(Run) { IsBackground = true, Name = "JadotLink" };
        worker.Start();
        queue.Add(Hello);
    }

    public override void Close()
    {
        closing = true;
        queue?.CompleteAdding();
        if (worker != null && worker != Thread.CurrentThread) worker.Join(3000);
        worker = null;
        pipe?.Dispose();
        pipe = null;
        busy = false;
    }

    void Run()
    {
        var q = queue!;
        try
        {
            while (!closing)
            {
                if (q.TryTake(out var work, 1500))
                {
                    try { work(); }
                    catch (Exception ex) when (ex is not IOException) { Log("jadot: " + ex.Message); }
                }
                else if (!q.IsAddingCompleted) Idle();
                if (q.IsCompleted) return;
            }
        }
        catch (Exception ex) when (!closing)
        {
            Log("usb: " + ex.Message);
            busy = false;
            pipe?.Dispose();
            pipe = null;
            RaiseDisconnected();
        }
    }

    // ---------------- low-level helpers

    void Send(byte[] data, int timeoutMs = 2000) => pipe!.Write(data, 0, data.Length, timeoutMs);

    /// <summary>Reads one packet as text, or null on timeout.</summary>
    string? ReadLine(int timeoutMs)
    {
        var buf = new byte[64];
        int n = pipe!.Read(buf, timeoutMs);
        if (n <= 0) return null;
        var s = Encoding.ASCII.GetString(buf, 0, n).Replace("\0", "").Trim();
        return s.Length == 0 ? null : s;
    }

    /// <summary>Discards whatever the device already queued (up to 8 packets), handing each to <paramref name="seen"/>.</summary>
    void Drain(Action<string>? seen = null)
    {
        for (int i = 0; i < 8; i++)
        {
            var s = ReadLine(20);
            if (s == null) break;
            seen?.Invoke(s);
        }
    }

    /// <summary>Waits for a line starting with one of <paramref name="prefixes"/> (case-insensitive).</summary>
    string? Expect(int timeoutMs, params string[] prefixes)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
            var s = ReadLine(Math.Max(40, Math.Min(400, left)));
            if (s == null) continue;
            if (prefixes.Any(p => s.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return s;
            Log("hub: " + s);
        }
        return null;
    }

    void Idle()
    {
        if (pipe == null) return;
        var s = ReadLine(30);       // also notices an unplugged device (the read fails)
        if (s != null) Log("hub: " + s);
    }

    // ---------------- connect

    void Hello()
    {
        Drain();
        Send([H0, H1, CmdPing]);
        var pong = Expect(4000, "PONG", "JED,");
        if (pong == null) Log("no PONG (is the jadot.cn page or desktop tool holding the device?)");
        JadotBoard? board = null;
        for (int attempt = 0; attempt < 3 && board == null; attempt++)
        {
            Drain();
            Send([H0, H1, CmdJedec]);
            var jed = Expect(3000, "JED,");
            if (jed != null) { board = ParseJed(jed); Log(jed); }
        }
        if (board == null) throw new IOException("the screen didn't describe itself (no JED reply)");
        Board = board;

        Drain();
        Send([H0, H1, CmdFirmware, 1]);
        var fw = Expect(1800, "FW,1,info,", "FW,1,err,");
        if (fw != null)
        {
            Log(fw);
            var parts = fw.Split(',');
            if (parts.Length >= 6 && parts[2] == "info" && uint.TryParse(parts[3], System.Globalization.NumberStyles.HexNumber, null, out var w)) fwWord = w;
        }
        Info = new DeviceInfo((uint)board.Model, fwWord >> 8, (uint)board.MaxPayload, board.MaxFrames);
        RaiseInfo(Info);
    }

    /// <summary>"JED,&lt;jedec hex&gt;,&lt;model&gt;,&lt;total MB&gt;,&lt;usable MB&gt;,&lt;frames&gt;,&lt;w&gt;,&lt;h&gt;,caps..." as the web tool reads it.</summary>
    public static JadotBoard? ParseJed(string line)
    {
        var x = line.Trim().Split(',');
        if (x[0] != "JED" || x.Length < 6) return null;
        int.TryParse(x[2], out int model);
        double.TryParse(x[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double totalMb);
        int.TryParse(x[5], out int frames);
        int w = x.Length > 6 && int.TryParse(x[6], out var ww) && ww > 0 ? ww : 320;
        int h = x.Length > 7 && int.TryParse(x[7], out var hh) && hh > 0 ? hh : 170;
        if (w < 100 || w > 1024 || h < 100 || h > 1024) { w = 320; h = 170; }
        var caps = x.Skip(8).Select(c => c.Trim()).Where(c => c.Length > 0).ToArray();
        var up = caps.Select(c => c.ToUpperInvariant()).ToArray();
        var hw = up.Where(c => c.StartsWith("HW=")).Select(c => c.Substring(3).Trim()).Distinct().ToArray();
        string variant = hw.Length == 1 && (hw[0] is "V1" or "V1P" or "V2") ? hw[0]
            : hw.Length > 0 ? "UNKNOWN"
            : w == 320 && h == 170 ? "V1P" : w == 320 && h == 240 ? "V2" : "UNKNOWN";
        if ((variant is "V1" or "V1P") && (w != 320 || h != 170)) variant = "UNKNOWN";
        if (variant == "V2" && (w != 320 || h != 240)) variant = "UNKNOWN";
        var kv = caps.Where(c => c.Contains('=')).Select(c => c.Split('=')).GroupBy(a => a[0]).ToDictionary(g => g.Key, g => g.First()[1]);
        bool v1 = variant == "V1";
        bool big = totalMb == 64 && (model is 0 or 256 or 512) && (variant is "V1P" or "V2");
        if (big && frames == 0) frames = 616;
        long total = v1 && kv.TryGetValue("B", out var b) && long.TryParse(b, out var bl) ? bl : totalMb > 0 ? (long)Math.Floor(totalMb * 1024 * 1024) : 0;
        long usable = v1 && kv.TryGetValue("U", out var u) && long.TryParse(u, out var ul) ? ul : total > 0 ? Math.Max(0, total - 4096) : DefaultMaxPayload;
        long maxPayload = Math.Min(big ? BigMaxPayload : DefaultMaxPayload, usable);
        int fit = (int)Math.Max(1, (maxPayload - GfmHeader) / (2 + (long)w * h * 2));
        int maxFrames = frames > 0 ? Math.Max(1, Math.Min(frames, fit)) : 0;
        int fps = variant == "V1" ? 15 : variant == "UNKNOWN" ? 30 : 45;
        bool gfm1 = !up.Contains("GFM3ONLY") && !hw.Contains("REV4");
        return new JadotBoard(variant, model, w, h, maxPayload, maxFrames, fps, gfm1, caps);
    }

    // ---------------- settings

    public override void RequestConfig() => queue?.Add(() =>
    {
        var r = Display([H0, H1, CmdDisplay, DispStatus], "STA,");
        var x = r.Split(',');
        if (x.Length < 5 || !x[0].Equals("STA", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("bad status reply: " + r);
        var b = new byte[4];
        for (int i = 0; i < 4; i++) b[i] = (byte)int.Parse(x[i + 1]);
        lastCfg = b;
        RaiseConfig(b);
    });

    public override void SendConfig(byte[] cfg)
    {
        var want = (byte[])cfg.Clone();
        queue?.Add(() =>
        {
            var have = lastCfg ?? [0xFF, 0xFF, 0xFF, 0xFF];
            if (want[0] != have[0]) Display([H0, H1, CmdDisplay, DispBrightness, want[0]], "DSP,");
            if (want[2] != have[2]) Display([H0, H1, CmdDisplay, DispRotation, want[2]], "ROT,");
            if (want[3] != have[3]) Display([H0, H1, CmdDisplay, DispFollowPc, want[3]], "VSO,");
            lastCfg = [want[0], have[1], want[2], want[3]];
        });
    }

    /// <summary>Sends a display command and returns the device's confirmation line.</summary>
    string Display(byte[] cmd, string ok)
    {
        Drain();
        Send(cmd);
        var r = Expect(2000, ok, "DSP,err", "ROT,err", "VSO,err", "ERR,unsupported");
        if (r == null) { Log($"no {ok} reply"); return ok + "0"; }
        if (r.Equals("ERR,unsupported", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("this firmware doesn't take display settings");
        if (r.IndexOf(",err", StringComparison.OrdinalIgnoreCase) > 0) Log("hub refused: " + r);
        return r;
    }

    public override void FactoryReset() => throw new NotSupportedException("The Jadot screen has no factory reset command.");
    public override void ClearAlbum() => throw new NotSupportedException("The Jadot screen replaces its album on every write; there is no separate clear.");

    // ---------------- album

    /// <summary>GFM1: "GFM1", u16 version 1, u16 w, u16 h, u16 frames, u32 pixel bytes, zero to 56; u16 delay per frame; frames.</summary>
    public static byte[] BuildGfm1(IList<HubImage> album, int stillMs, int maxFps)
    {
        var frames = album.SelectMany(img => img.Frames.Select(f => (f, delay: img.Frames.Count > 1 ? img.DelayMs : stillMs))).ToList();
        if (frames.Count == 0) throw new InvalidOperationException("Add at least one image: the Jadot screen can't store an empty album.");
        if (frames.Count > 65535) throw new InvalidOperationException("Too many frames.");
        int w = frames[0].f.Width, h = frames[0].f.Height;
        if (frames.Any(x => x.f.Width != w || x.f.Height != h)) throw new InvalidOperationException("The images aren't all the same size yet; try again in a moment.");
        int fb = w * h * 2;
        long pixels = (long)frames.Count * fb;
        var buf = new byte[GfmHeader + frames.Count * 2 + pixels];
        Encoding.ASCII.GetBytes("GFM1").CopyTo(buf, 0);
        Compat.PutU16(buf, 4, 1);
        Compat.PutU16(buf, 6, w);
        Compat.PutU16(buf, 8, h);
        Compat.PutU16(buf, 10, frames.Count);
        Compat.PutU32(buf, 12, (uint)pixels);
        int minDelay = (1000 + maxFps - 1) / Math.Max(1, maxFps);
        int at = GfmHeader + frames.Count * 2;
        for (int i = 0; i < frames.Count; i++)
        {
            int d = frames[i].delay <= 0 ? 100 : frames[i].delay;
            Compat.PutU16(buf, GfmHeader + i * 2, Compat.Clamp(d, minDelay, 65535));
            ImageCodec.Encode(frames[i].f, buf, at);
            at += fb;
        }
        return buf;
    }

    public override int WriteAlbum(IList<HubImage> album, int stillMs)
    {
        if (busy) throw new InvalidOperationException("A write is already running.");
        var board = Board ?? throw new InvalidOperationException("The screen hasn't answered yet.");
        if (album.Any(i => i.Size != new Size(board.Width, board.Height)))
            throw new InvalidOperationException($"The images aren't sized for this {board.Width}×{board.Height} screen yet; try again in a moment.");
        if (!board.Gfm1)
            throw new InvalidOperationException("This screen's firmware only takes the compressed GFM3 format, which HubScreen can't write yet.");
        int frames = ImageCodec.TotalFrames(album);
        if (board.MaxFrames > 0 && frames > board.MaxFrames)
            throw new InvalidOperationException($"The album has {frames} frames; the screen holds {board.MaxFrames}.");
        var data = BuildGfm1(album, stillMs, board.MaxFps);
        if (data.Length > board.MaxPayload)
            throw new InvalidOperationException($"The album is {data.Length / 1048576.0:0.0} MB; the screen holds {board.MaxPayload / 1048576.0:0.0} MB.");
        busy = true;
        queue!.Add(() =>
        {
            try { Upload(data); }
            catch (IOException) { throw; }
            catch (Exception ex) { RaiseUploadFailed(ex.Message); }
            finally { busy = false; }
        });
        return data.Length;
    }

    static int EraseTimeout(long len)
    {
        long x = (len + 4095) / 4096 * 4096;
        long n = x / 65536; x -= n * 65536;
        long a = x / 32768; x -= a * 32768;
        long i = (x + 4095) / 4096;
        double t = n * 0.42 + a * 0.24 + i * 0.1;
        return (int)Math.Max(20000, Math.Ceiling(t * 1500 + 45000));
    }

    static byte[] Cmd32(byte cmd, long v, int size)
    {
        var b = new byte[size];
        b[0] = H0; b[1] = H1; b[2] = cmd;
        Compat.PutU32(b, 3, (uint)v);
        return b;
    }

    void Upload(byte[] data)
    {
        RaiseProgress("erase", 0);
        Drain();
        if (!PreErase(data.Length))
        {
            Log("pre-erase failed, resetting the erase state");
            if (productId == 0x66AB) { try { pipe!.VendorOut(91, 0xA65A, 0); Thread.Sleep(30); } catch (Exception ex) { Log("vendor reset: " + ex.Message); } }
            Send([H0, H1, CmdReset, 0xA6]);
            var r = Expect(5000, "OK_ERASE", "RST,2", "ERR", "BUSY", "FAIL");
            if (r == null || !(r.StartsWith("OK_ERASE", StringComparison.OrdinalIgnoreCase) || r.StartsWith("RST,2", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("the screen didn't get ready to erase" + (r != null ? ": " + r : ""));
            Drain();
            if (!PreErase(data.Length)) throw new InvalidOperationException("the screen didn't confirm erasing its storage");
        }

        string? confirmation = null;
        void Seen(string s)
        {
            var u = s.ToUpperInvariant();
            if (u.StartsWith("ERR") || u.StartsWith("BUSY") || u.StartsWith("FAIL"))
                throw new InvalidOperationException(u switch
                {
                    "ERR,FLASH" => "the screen's flash didn't verify",
                    "ERR,VERIFY" => "the screen rejected the data (check failed)",
                    "ERR,PERSIST" => "the screen couldn't save the album",
                    "ERR,BUSY" => "the screen was busy",
                    _ => "the screen refused the album: " + s,
                });
            if (u == "LIVE,OK" || u == "DONE" || u.StartsWith("DONE,"))
            {
                if (u.StartsWith("DONE,") && u.Substring(5) != data.Length.ToString()) throw new InvalidOperationException("the screen confirmed a different size: " + s);
                confirmation = s;
            }
            else Log("hub: " + s);
        }

        Send(Cmd32(CmdStart, data.Length, 8), 60000);
        Drain(Seen);
        const int chunk = 4096;
        long sinceDrain = 0;
        var lastDrain = DateTime.UtcNow;
        var lastReport = DateTime.MinValue;
        for (int off = 0; off < data.Length; off += chunk)
        {
            int len = Math.Min(chunk, data.Length - off);
            // the firmware takes a lone 4-byte packet that reads A5 5A 03 A6 as a reset; split it like the web tool
            if (len % 64 == 4 && data[off + len - 4] == H0 && data[off + len - 3] == H1 && data[off + len - 2] == CmdReset && data[off + len - 1] == 0xA6)
            {
                pipe!.Write(data, off, len - 2, 60000);
                pipe!.Write(data, off + len - 2, 2, 60000);
            }
            else pipe!.Write(data, off, len, 60000);
            Thread.Sleep(2);
            sinceDrain += len;
            if (sinceDrain >= 1024 * 1024 || (DateTime.UtcNow - lastDrain).TotalMilliseconds >= 2000)
            {
                Drain(Seen);
                sinceDrain = 0;
                lastDrain = DateTime.UtcNow;
            }
            if ((DateTime.UtcNow - lastReport).TotalMilliseconds >= 100)
            {
                lastReport = DateTime.UtcNow;
                RaiseProgress("write", 100.0 * (off + len) / data.Length);
            }
        }

        var until = DateTime.UtcNow.AddSeconds(10);
        while (confirmation == null && DateTime.UtcNow < until)
        {
            var s = ReadLine(400);
            if (s != null) Seen(s);
        }
        if (confirmation == null)
        {
            // firmware older than 0x00230000-ish doesn't always confirm; the web tool then just checks the device is alive
            bool mayBeSilent = fwWord == 0 || fwWord < 8960;
            if (!mayBeSilent) throw new InvalidOperationException("all data was sent but the screen never confirmed it");
            Send([H0, H1, CmdPing]);
            if (Expect(4000, "PONG") == null) throw new InvalidOperationException("the screen stopped answering after the write");
            Log("write not confirmed by this firmware, but the screen is answering");
        }
        else Log("write confirmed: " + confirmation);
        RaiseProgress("write", 100);
        RaiseUploadFinished();
    }

    bool PreErase(long len)
    {
        Send(Cmd32(CmdPreErase, len, 7));
        var r = Expect(EraseTimeout(len), "OK_ERASE", "BUSY", "ERR", "FAIL");
        if (r != null && !r.StartsWith("OK_ERASE", StringComparison.OrdinalIgnoreCase)) Log("pre-erase: " + r);
        return r != null && r.StartsWith("OK_ERASE", StringComparison.OrdinalIgnoreCase);
    }

    // ---------------- discovery

    /// <summary>Device path of a connected Jadot screen that WinUSB can open, or null.</summary>
    public static string? FindPath()
    {
        foreach (var (vid, pid) in UsbIds)
        {
            string tag = $"vid_{vid:x4}&pid_{pid:x4}";
            foreach (var guid in InterfaceGuids(vid, pid))
                foreach (var path in WinUsbPipe.InterfacePaths(guid))
                    if (path.IndexOf(tag, StringComparison.OrdinalIgnoreCase) >= 0) return path;
        }
        return null;
    }

    /// <summary>The interface GUIDs WinUSB registered for this device (from its MS OS descriptor), then the generic USB device GUID.</summary>
    static IEnumerable<Guid> InterfaceGuids(ushort vid, ushort pid)
    {
        var list = new List<Guid>();
        try
        {
            using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (usb != null)
                foreach (var dn in usb.GetSubKeyNames().Where(n => n.StartsWith($"VID_{vid:X4}&PID_{pid:X4}", StringComparison.OrdinalIgnoreCase)))
                {
                    using var dev = usb.OpenSubKey(dn);
                    foreach (var inst in dev?.GetSubKeyNames() ?? [])
                    {
                        using var p = dev!.OpenSubKey(inst + @"\Device Parameters");
                        var vals = new List<string>();
                        if (p?.GetValue("DeviceInterfaceGUIDs") is string[] many) vals.AddRange(many);
                        if (p?.GetValue("DeviceInterfaceGUID") is string one) vals.Add(one);
                        foreach (var v in vals) if (Guid.TryParse(v, out var g) && !list.Contains(g)) list.Add(g);
                    }
                }
        }
        catch { }
        var usbDevice = new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED");
        if (!list.Contains(usbDevice)) list.Add(usbDevice);
        return list;
    }
}

/// <summary>WinUSB bulk pipes on interface 0 of a device opened by its interface path.</summary>
sealed class WinUsbPipe : IBulkPipe
{
    readonly SafeFileHandle file;
    readonly IntPtr usb;
    readonly byte outPipe, inPipe;
    uint outTimeout = uint.MaxValue, inTimeout = uint.MaxValue;

    WinUsbPipe(SafeFileHandle file, IntPtr usb, byte outPipe, byte inPipe)
    {
        this.file = file; this.usb = usb; this.outPipe = outPipe; this.inPipe = inPipe;
    }

    public static WinUsbPipe Open(string path)
    {
        var f = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000080, IntPtr.Zero);
        if (f.IsInvalid)
        {
            int e = Marshal.GetLastWin32Error();
            if (e == 5) throw new UnauthorizedAccessException("the device is in use by another app");
            throw new Win32Exception(e);
        }
        if (!WinUsb_Initialize(f, out var h))
        {
            int e = Marshal.GetLastWin32Error();
            f.Dispose();
            throw new IOException("Windows has no WinUSB driver on this device (" + new Win32Exception(e).Message + ")");
        }
        byte o = 0, i = 0;
        if (WinUsb_QueryInterfaceSettings(h, 0, out var desc))
            for (byte k = 0; k < desc.bNumEndpoints; k++)
                if (WinUsb_QueryPipe(h, 0, k, out var pi) && pi.PipeType == 2)
                {
                    if ((pi.PipeId & 0x80) != 0) { if (i == 0) i = pi.PipeId; }
                    else if (o == 0) o = pi.PipeId;
                }
        if (o == 0) o = 0x01;
        if (i == 0) i = 0x81;
        return new WinUsbPipe(f, h, o, i);
    }

    void SetTimeout(byte pipe, ref uint current, int ms)
    {
        uint v = (uint)Math.Max(1, ms);
        if (current == v) return;
        WinUsb_SetPipePolicy(usb, pipe, 3, 4, ref v);   // PIPE_TRANSFER_TIMEOUT
        current = v;
    }

    public void Write(byte[] data, int offset, int count, int timeoutMs)
    {
        SetTimeout(outPipe, ref outTimeout, timeoutMs);
        byte[] b = data;
        if (offset != 0 || count != data.Length) { b = new byte[count]; Array.Copy(data, offset, b, 0, count); }
        if (!WinUsb_WritePipe(usb, outPipe, b, (uint)count, out uint done, IntPtr.Zero))
            throw new IOException("USB write failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        if (done != count) throw new IOException($"USB write incomplete ({done}/{count} bytes)");
    }

    public int Read(byte[] buf, int timeoutMs)
    {
        SetTimeout(inPipe, ref inTimeout, timeoutMs);
        if (WinUsb_ReadPipe(usb, inPipe, buf, (uint)buf.Length, out uint n, IntPtr.Zero)) return (int)n;
        int e = Marshal.GetLastWin32Error();
        if (e == 121) return 0;     // ERROR_SEM_TIMEOUT
        throw new IOException("USB read failed: " + new Win32Exception(e).Message);
    }

    public void VendorOut(byte request, ushort value, ushort index)
    {
        var setup = new SetupPacket { RequestType = 0x40, Request = request, Value = value, Index = index, Length = 0 };
        if (!WinUsb_ControlTransfer(usb, setup, null, 0, out _, IntPtr.Zero))
            throw new IOException("USB control request failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
    }

    public void Dispose()
    {
        WinUsb_Free(usb);
        file.Dispose();
    }

    public static List<string> InterfacePaths(Guid guid)
    {
        var paths = new List<string>();
        var set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, 0x12);   // PRESENT | DEVICEINTERFACE
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return paths;
        try
        {
            var data = new SpDeviceInterfaceData { cbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref data); i++)
            {
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out int need, IntPtr.Zero);
                if (need <= 0) continue;
                var mem = Marshal.AllocHGlobal(need);
                try
                {
                    Marshal.WriteInt32(mem, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref data, mem, need, out _, IntPtr.Zero))
                        paths.Add(Marshal.PtrToStringUni(mem + 4)!);
                }
                finally { Marshal.FreeHGlobal(mem); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return paths;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SpDeviceInterfaceData { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct InterfaceDescriptor
    {
        public byte bLength, bDescriptorType, bInterfaceNumber, bAlternateSetting, bNumEndpoints,
            bInterfaceClass, bInterfaceSubClass, bInterfaceProtocol, iInterface;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PipeInformation { public int PipeType; public byte PipeId; public ushort MaximumPacketSize; public byte Interval; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct SetupPacket { public byte RequestType, Request; public ushort Value, Index, Length; }

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr parent, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid guid, uint index, ref SpDeviceInterfaceData data);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceInterfaceDetailW")]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SpDeviceInterfaceData data, IntPtr detail, int size, out int required, IntPtr devInfo);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_Initialize(SafeFileHandle file, out IntPtr handle);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_Free(IntPtr handle);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_QueryInterfaceSettings(IntPtr handle, byte alt, out InterfaceDescriptor desc);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_QueryPipe(IntPtr handle, byte alt, byte index, out PipeInformation info);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_SetPipePolicy(IntPtr handle, byte pipe, uint policy, uint length, ref uint value);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_ReadPipe(IntPtr handle, byte pipe, byte[] buf, uint length, out uint done, IntPtr overlapped);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_WritePipe(IntPtr handle, byte pipe, byte[] buf, uint length, out uint done, IntPtr overlapped);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_ControlTransfer(IntPtr handle, SetupPacket setup, byte[]? buf, uint length, out uint done, IntPtr overlapped);
}
