using System.IO.Ports;

namespace HubScreen;

/// <summary>CRC-8, poly 0x07, init 0 (the frame check of the AudioX/HubX protocol).</summary>
public static class Crc8
{
    static readonly byte[] Table = Build();

    static byte[] Build()
    {
        var t = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int c = i;
            for (int k = 0; k < 8; k++) c = (c & 0x80) != 0 ? ((c << 1) ^ 0x07) & 0xFF : (c << 1) & 0xFF;
            t[i] = (byte)c;
        }
        return t;
    }

    public static byte Compute(byte[] data, int offset, int count)
    {
        byte c = 0;
        for (int i = offset, end = offset + count; i < end; i++) c = Table[data[i] ^ c];
        return c;
    }
}

/// <summary>
/// Serial link to the HM AudioX (USB PID 0xB100) and HM HubX (0xB300). Reverse-engineered from the
/// hmlab.tech "ultra" web driver 1.3.2; written without the hardware to test against.
/// Every frame is 253 bytes: [0xAA][CRC-8 of bytes 2..252][cmd][250-byte payload], little-endian fields.
/// The hub holds one animation (frames + frame interval) in RGB565 little-endian, 320x170.
/// Events are raised on a background thread.
/// </summary>
public sealed class UltraLink(HubModel model) : HubDevice
{
    public const int FrameSize = 253, PayloadSize = 250;
    const byte Head = 0xAA;
    const int ChunkData = PayloadSize - 4;     // config chunks: [count][index][len u16][data]
    const int UploadChunk = PayloadSize - 6;   // image chunks:  [offset u32][len u16][data]

    const byte CmdInfo = 17;
    const byte CmdConfigRequest = 18;
    const byte CmdConfig = 19;
    const byte CmdFactoryReset = 20;
    const byte CmdPage = 22;
    const byte CmdGifStart = 49;
    const byte CmdGifData = 50;
    const byte CmdGifClear = 51;
    const byte CmdGifDone = 52;
    const byte CmdGifCancel = 53;
    const byte CmdGifStatus = 54;

    /// <summary>Screen pages the hub can show, by id (as the web driver lists them).</summary>
    public static readonly (int Id, string Name)[] Pages =
        [(2, "Power"), (4, "GIF"), (7, "Player"), (5, "Spectrum"), (3, "Watchface"), (6, "Answers")];

    public override HubModel Model => model;

    SerialPort? port;
    Stream? stream;
    Thread? readerThread;
    readonly object writeLock = new();
    volatile bool closing;
    System.Threading.Timer? timer;

    // config receive
    byte[] cfgBuf = new byte[4096];
    bool[]? cfgGot;
    int cfgLen;
    volatile bool cfgArrived;
    int cfgRetries;

    // image upload
    byte[]? upload;
    uint session = (uint)Environment.TickCount;
    long uploadSent;
    bool statusSeen;
    DateTime lastUploadProgress;
    DateTime lastStatusPoll;

    public override bool IsOpen => stream != null;
    public override bool Busy => upload != null;
    /// <summary>1 when the hub waits in its firmware updater (update it with the hmlab.tech driver).</summary>
    public int State { get; private set; }

    /// <summary>(current page id, bitmask of available page ids) whenever the hub reports its page.</summary>
    public event Action<int, int>? PageReceived;

    public override void Open(string portName)
    {
        Close();
        port = OpenPort(portName);
        Start(port.BaseStream, portName);
    }

    /// <summary>Runs the protocol over any stream (the self-test uses a simulated hub).</summary>
    public void Start(Stream s, string name)
    {
        closing = false;
        stream = s;
        PortName = name;
        Info = null;
        State = 0;
        readerThread = new Thread(ReadLoop) { IsBackground = true, Name = "UltraLink reader" };
        readerThread.Start();
        timer = new System.Threading.Timer(_ => Tick(), null, 400, 400);
        Thread.Sleep(100);
        Send(CmdInfo, []);
    }

    public override void Close()
    {
        closing = true;
        timer?.Dispose();
        timer = null;
        var sp = port;
        var st = stream;
        port = null;
        stream = null;
        upload = null;
        try { if (sp != null) sp.Close(); else st?.Dispose(); } catch { }
        sp?.Dispose();
    }

    // ---------- sending ----------

    void Send(byte cmd, byte[] payload)
    {
        var f = new byte[FrameSize];
        f[0] = Head;
        f[2] = cmd;
        Array.Copy(payload, 0, f, 3, Math.Min(payload.Length, PayloadSize));
        f[1] = Crc8.Compute(f, 2, 1 + PayloadSize);
        lock (writeLock)
        {
            var st = stream ?? throw new InvalidOperationException("Hub is not connected.");
            st.Write(f, 0, f.Length);
        }
    }

    static byte[] U32(uint v) { var b = new byte[4]; Compat.PutU32(b, 0, v); return b; }

    public override void RequestConfig()
    {
        cfgArrived = false;
        cfgRetries = 0;
        Send(CmdConfigRequest, []);
    }

    /// <summary>Writes the whole settings block back (the hub has no partial writes); a CRC-8 byte is appended.</summary>
    public override void SendConfig(byte[] cfg)
    {
        var data = new byte[cfg.Length + 1];
        cfg.CopyTo(data, 0);
        data[cfg.Length] = Crc8.Compute(cfg, 0, cfg.Length);
        int total = (data.Length + ChunkData - 1) / ChunkData;
        for (int i = 0, off = 0; i < total; i++)
        {
            int n = Math.Min(ChunkData, data.Length - off);
            var p = new byte[PayloadSize];
            p[0] = (byte)total;
            p[1] = (byte)i;
            Compat.PutU16(p, 2, n);
            Array.Copy(data, off, p, 4, n);
            Send(CmdConfig, p);
            off += n;
        }
    }

    public override void FactoryReset() => Send(CmdFactoryReset, []);

    /// <summary>Asks which page the screen shows (answered by <see cref="PageReceived"/>).</summary>
    public void RequestPage() => Send(CmdPage, [0]);

    /// <summary>Switches the hub's screen to a page id from <see cref="Pages"/>.</summary>
    public void ShowPage(int id)
    {
        if (id < 2 || id > 7) throw new ArgumentOutOfRangeException(nameof(id));
        Send(CmdPage, [(byte)id]);
    }

    public override void ClearAlbum() => Send(CmdGifClear, []);

    /// <summary>The whole album becomes the hub's one animation, frames in album order.</summary>
    public override int WriteAlbum(IList<HubImage> album, int frameIntervalMs)
    {
        if (Busy) throw new InvalidOperationException("Another upload is running.");
        if (Info == null) throw new InvalidOperationException("Device info not received yet.");
        int frames = ImageCodec.TotalFrames(album);
        if (frames == 0) throw new InvalidOperationException("Add at least one image first. Use Clear hub to remove the hub's image.");
        if (frames > Info.MaxFrames)
            throw new InvalidOperationException($"The album has {frames} frames but the {Model.Name()} stores at most {Info.MaxFrames}.");
        var data = ImageCodec.BuildFrames(album, littleEndian: true);
        session = session + 1 == 0 ? 1 : session + 1;
        uploadSent = 0;
        statusSeen = false;
        lastUploadProgress = lastStatusPoll = DateTime.Now;
        upload = data;
        var p = new byte[12];
        Compat.PutU16(p, 0, frames);
        Compat.PutU16(p, 2, Compat.Clamp(frameIntervalMs, 1, 65535));
        Compat.PutU32(p, 4, (uint)data.Length);
        Compat.PutU32(p, 8, session);
        Send(CmdGifStart, p);
        return data.Length;
    }

    void FinishUpload()
    {
        upload = null;
        try { Send(CmdGifDone, []); } catch { }
        RaiseUploadFinished();
    }

    void FailUpload(string why)
    {
        upload = null;
        try { Send(CmdGifCancel, U32(session)); } catch { }
        RaiseUploadFailed(why);
    }

    void Tick()
    {
        try
        {
            if (stream == null) return;
            // the web driver asks for the settings up to 3 times before giving up
            if (Info != null && State != 1 && !cfgArrived && cfgRetries < 3 && cfgRetries >= 0)
            {
                cfgRetries++;
                Send(CmdConfigRequest, []);
            }
            if (upload != null)
            {
                if (!statusSeen && (DateTime.Now - lastUploadProgress).TotalSeconds > 130)
                    FailUpload("the hub stopped asking for data");
                else if ((DateTime.Now - lastStatusPoll).TotalSeconds >= 5)
                {
                    lastStatusPoll = DateTime.Now;
                    Send(CmdGifStatus, U32(session));
                }
            }
        }
        catch (Exception ex) { Log("tick: " + ex.Message); }
    }

    // ---------- receiving ----------

    void ReadLoop()
    {
        var acc = new List<byte>(4096);
        var buf = new byte[4096];
        bool warned = false;
        try
        {
            while (!closing)
            {
                var st = stream;
                if (st == null) break;
                int n = st.Read(buf, 0, buf.Length);
                if (n <= 0) { if (port == null) break; continue; }
                acc.AddRange(new ArraySegment<byte>(buf, 0, n));
                while (acc.Count > 0)
                {
                    int head = acc.IndexOf(Head);
                    if (head < 0) { acc.Clear(); break; }
                    if (head > 0) acc.RemoveRange(0, head);
                    if (acc.Count < FrameSize) break;
                    var frame = acc.GetRange(0, FrameSize).ToArray();
                    if (frame[1] == Crc8.Compute(frame, 2, 1 + PayloadSize))
                    {
                        acc.RemoveRange(0, FrameSize);
                        try { Handle(frame); }
                        catch (Exception ex) { Log("handler error: " + ex.Message); }
                    }
                    else
                    {
                        if (!warned) { Log("frame CRC-8 mismatch, resyncing"); warned = true; }
                        acc.RemoveAt(0);
                    }
                }
            }
        }
        catch (Exception ex) when (!closing)
        {
            Log("serial read failed: " + ex.Message);
        }
        catch { }
        if (!closing)
        {
            Close();
            RaiseDisconnected();
        }
    }

    const int P = 3;   // payload offset in a frame
    static uint R32(byte[] b, int i) => BitConverter.ToUInt32(b, i);
    static int R16(byte[] b, int i) => b[i] | (b[i + 1] << 8);

    void Handle(byte[] t)
    {
        switch (t[2])
        {
            case CmdInfo:
            {
                uint hw = R32(t, P), fw = R32(t, P + 4), flash = R32(t, P + 8);
                State = t[P + 12];
                int maxFrames = R16(t, P + 13);
                if ((hw & 0xFF00) != model.ProductId())
                    Log($"hw_id 0x{hw:X} is not a {model.Name()} (expected 0x{model.ProductId():X4})");
                Info = new DeviceInfo(hw, fw, flash, maxFrames);
                if (State == 1) Log("the hub is in firmware update mode; update it with the hmlab.tech driver first");
                RaiseInfo(Info);
                if (State != 1) { try { RequestPage(); } catch { } }
                break;
            }

            case CmdConfig:
            {
                int count = t[P], index = t[P + 1], len = R16(t, P + 2);
                int off = index * ChunkData;
                if (count == 0 || index >= count || len == 0 || len > ChunkData || (index != count - 1 && len != ChunkData) || off + len > cfgBuf.Length)
                {
                    Log($"config packet invalid count={count} index={index} len={len}");
                    break;
                }
                if (index == 0 || cfgGot == null || cfgGot.Length != count) { cfgGot = new bool[count]; cfgLen = 0; }
                Array.Copy(t, P + 4, cfgBuf, off, len);
                cfgGot[index] = true;
                if (index == count - 1) cfgLen = off + len;
                if (cfgLen > 1 && cfgGot.All(x => x))
                {
                    cfgGot = null;
                    var body = new byte[cfgLen - 1];
                    Array.Copy(cfgBuf, body, body.Length);
                    if (cfgBuf[cfgLen - 1] == Crc8.Compute(body, 0, body.Length))
                    {
                        cfgArrived = true;
                        RaiseConfig(body);
                    }
                    else Log("config CRC-8 mismatch");
                }
                break;
            }

            case CmdPage:
                PageReceived?.Invoke(t[P], t[P + 1] | (t[P + 2] << 8));
                break;

            case CmdGifData:
            {
                var data = upload;
                if (data == null) break;
                uint off = R32(t, P);
                int len = R16(t, P + 4);
                if (len == 0 || len > UploadChunk || off > data.Length || len > data.Length - off)
                {
                    Log($"invalid image data request off={off} len={len}");
                    break;
                }
                var p = new byte[PayloadSize];
                Compat.PutU32(p, 0, off);
                Compat.PutU16(p, 4, len);
                Array.Copy(data, off, p, 6, len);
                Send(CmdGifData, p);
                if (off <= uploadSent) uploadSent = Math.Max(uploadSent, off + len);
                lastUploadProgress = DateTime.Now;
                double pct = 100.0 * uploadSent / data.Length;
                RaiseProgress("write", statusSeen ? Math.Min(99, pct) : pct);
                // older firmware has no status reports: done once every byte went out
                if (!statusSeen && uploadSent >= data.Length) FinishUpload();
                break;
            }

            case CmdGifStatus:
            {
                var data = upload;
                if (data == null || R32(t, P + 9) != session || R32(t, P + 5) != data.Length) break;
                statusSeen = true;
                int status = t[P];
                uint received = R32(t, P + 1);
                if (status == 2 && received == data.Length) FinishUpload();
                else if (status != 1) FailUpload($"the hub reported status {status}");
                break;
            }

            default:
                break;   // watch faces, PC monitor, audio spectrum: not used here
        }
    }
}

/// <summary>
/// The AudioX/HubX settings block. Only the fields below are edited; every other byte
/// (EQ presets, lights, watch-face data) is sent back exactly as the hub reported it.
/// </summary>
public sealed class UltraConfig
{
    public const int MinSize = 413;   // 17 + 6 EQ presets * 48 + 6 names * 16 + 8 light + 4
    readonly byte[] raw;

    UltraConfig(byte[] raw) => this.raw = raw;

    public static UltraConfig Unpack(byte[] b)
    {
        if (b.Length < MinSize) throw new ArgumentException($"config is {b.Length} bytes, expected at least {MinSize}");
        return new UltraConfig((byte[])b.Clone());
    }

    public byte[] Pack() => (byte[])raw.Clone();

    /// <summary>Placeholder shown before the hub has sent its settings.</summary>
    public static UltraConfig Blank()
    {
        var b = new byte[MinSize];
        b[5] = 60;
        b[9] = 100;
        return new UltraConfig(b);
    }

    /// <summary>Page shown at the moment (kept in step so a settings write doesn't switch it back).</summary>
    public int CurrentPage { get => raw[3]; set => raw[3] = (byte)value; }

    public int Brightness { get => raw[5]; set => raw[5] = (byte)Compat.Clamp(value, 30, 90); }
    public bool ScreenFollowsPc { get => raw[6] == 1; set => raw[6] = (byte)(value ? 1 : 0); }
    public int GifFrames { get => raw[7] | (raw[8] << 8); set => Compat.PutU16(raw, 7, value); }
    public int GifInterval { get => (raw[9] | (raw[10] << 8)) is var v && v > 0 ? v : 100; set => Compat.PutU16(raw, 9, Compat.Clamp(value, 1, 65535)); }
    public bool Glitch { get => raw[15] == 1; set => raw[15] = (byte)(value ? 1 : 0); }
    /// <summary>AudioX only: 0 = AudioX original, 1 = HubX style.</summary>
    public int PowerStyle { get => raw[411]; set => raw[411] = (byte)Compat.Clamp(value, 0, 1); }
    /// <summary>HubX only: tilt the hub sideways to change page.</summary>
    public bool TiltSwitching { get => raw[412] == 1; set => raw[412] = (byte)(value ? 1 : 0); }
}
