using System.IO.Ports;
using Microsoft.Win32;

namespace HubScreen;

/// <summary>Standard reflected CRC-32 (poly 0xEDB88320), as used by the hub firmware.</summary>
public static class Crc32
{
    static readonly uint[] Table = Build();

    static uint[] Build()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public static uint Compute(byte[] data) => Compute(data, 0, data.Length);

    public static uint Compute(byte[] data, int offset, int count)
    {
        uint c = 0xFFFFFFFF;
        for (int i = offset, end = offset + count; i < end; i++) c = Table[(c ^ data[i]) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFF;
    }
}

public sealed record DeviceInfo(uint HwId, uint FwVersion, uint FlashSize, int FrameLimit = -1)
{
    public string FwText => $"{(FwVersion >> 16) & 0xFF}.{(FwVersion >> 8) & 0xFF}.{FwVersion & 0xFF}";
    /// <summary>How many full-screen frames the hub can store (reported by AudioX/HubX, computed for the Hub Pro like the web driver).</summary>
    public int MaxFrames => FrameLimit >= 0 ? FrameLimit : (int)Math.Max(0, ((long)FlashSize - ImageCodec.TableSize) / ImageCodec.FrameBytes);
}

/// <summary>The screen hubs this app knows: HM Lab (USB VID 0xC019) and the Jadot V1 / V1 Pro.</summary>
public enum HubModel { Pro, AudioX, HubX, Jadot }

public static class HubModels
{
    public static string Name(this HubModel m) => m switch
    {
        HubModel.AudioX => "HM AudioX",
        HubModel.HubX => "HM HubX",
        HubModel.Jadot => "Jadot screen",
        _ => "HM Hub Pro",
    };

    public static ushort ProductId(this HubModel m) => m switch
    {
        HubModel.AudioX => 0xB100,
        HubModel.HubX => 0xB300,
        HubModel.Jadot => 0x66AA,
        _ => 0x0401,
    };
}

/// <summary>What the window talks to; <see cref="HubLink"/> (Hub Pro) and <see cref="UltraLink"/> (AudioX, HubX) implement it.</summary>
public abstract class HubDevice : IDisposable
{
    public abstract HubModel Model { get; }
    /// <summary>Name for the title bar; the Jadot link refines it once the screen says which board it is.</summary>
    public virtual string DisplayName => Model.Name();
    public string? PortName { get; protected set; }
    public DeviceInfo? Info { get; protected set; }
    public abstract bool IsOpen { get; }
    public abstract bool Busy { get; }
    /// <summary>The Hub Pro can send its album back; the AudioX/HubX cannot.</summary>
    public virtual bool CanReadBack => false;
    /// <summary>Only the Hub Pro streams voltage and current to the PC.</summary>
    public virtual bool ReportsPower => false;
    public virtual bool CanClear => true;
    public virtual bool CanFactoryReset => true;

    public event Action<DeviceInfo>? InfoReceived;
    public event Action<byte[]>? ConfigReceived;
    public event Action? ConfigRequested;
    public event Action<PowerReading>? PowerReceived;
    public event Action<string>? LogLine;
    public event Action? Disconnected;
    /// <summary>(stage, percent) where stage is "erase", "write", "read".</summary>
    public event Action<string, double>? FlashProgress;
    public event Action? UploadFinished;
    public event Action<string>? UploadFailed;
    public event Action<byte[]>? ReadBackFinished;

    protected void RaiseInfo(DeviceInfo i) => InfoReceived?.Invoke(i);
    protected void RaiseConfig(byte[] b) => ConfigReceived?.Invoke(b);
    protected void RaiseConfigRequested() => ConfigRequested?.Invoke();
    protected void RaisePower(PowerReading r) => PowerReceived?.Invoke(r);
    protected void Log(string s) => LogLine?.Invoke(s);
    protected void RaiseDisconnected() => Disconnected?.Invoke();
    protected void RaiseProgress(string stage, double pct) => FlashProgress?.Invoke(stage, pct);
    protected void RaiseUploadFinished() => UploadFinished?.Invoke();
    protected void RaiseUploadFailed(string why) => UploadFailed?.Invoke(why);
    protected void RaiseReadBack(byte[] b) => ReadBackFinished?.Invoke(b);

    public abstract void Open(string portName);
    public abstract void Close();
    public void Dispose() => Close();
    public abstract void RequestConfig();
    public abstract void SendConfig(byte[] cfg);
    public abstract void FactoryReset();
    public abstract void ClearAlbum();
    public virtual void StartReadBack() => throw new NotSupportedException($"The {Model.Name()} can't send its images back.");
    /// <summary>Starts writing the album; returns the number of bytes being sent. Throws InvalidOperationException when it doesn't fit.</summary>
    public abstract int WriteAlbum(IList<HubImage> album, int frameIntervalMs);

    /// <summary>Finds a connected hub: an HM hub's COM port from the USB enumeration in the registry, or a Jadot screen's WinUSB path.</summary>
    public static (string Port, HubModel Model)? Find()
    {
        try { if (JadotLink.FindPath() is string jadot) return (jadot, HubModel.Jadot); } catch { }
        var present = new HashSet<string>(SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);
        using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
        if (usb == null) return null;
        foreach (var devName in usb.GetSubKeyNames())
        {
            foreach (HubModel m in Enum.GetValues(typeof(HubModel)))
            {
                if (m == HubModel.Jadot) continue;
                if (!devName.StartsWith($"VID_C019&PID_{m.ProductId():X4}", StringComparison.OrdinalIgnoreCase)) continue;
                using var dev = usb.OpenSubKey(devName);
                if (dev == null) continue;
                foreach (var inst in dev.GetSubKeyNames())
                {
                    using var p = dev.OpenSubKey(inst + @"\Device Parameters");
                    if (p?.GetValue("PortName") is string name && present.Contains(name)) return (name, m);
                }
            }
        }
        return null;
    }

    public static HubDevice Create(HubModel m) => m switch
    {
        HubModel.Pro => new HubLink(),
        HubModel.Jadot => new JadotLink(),
        _ => new UltraLink(m),
    };

    protected static SerialPort OpenPort(string portName)
    {
        var sp = new SerialPort(portName, 115200, Parity.None, 8, StopBits.One)
        {
            DtrEnable = true,
            RtsEnable = true,
            ReadBufferSize = 65536,
            WriteBufferSize = 65536,
            WriteTimeout = 2000,
        };
        sp.Open();
        return sp;
    }
}

/// <summary>One power sample: bus voltage and the current on each downstream port.</summary>
public sealed record PowerReading(DateTime Time, double Volts, double UpperC, double LowerC, double APort)
{
    public double Total => UpperC + LowerC + APort;
}

/// <summary>
/// Serial link to the "HM HUB" (USB VID 0xC019, PID 0x0401). Every message in both
/// directions is a fixed 256-byte frame: [cmd][251-byte payload][CRC32 of bytes 0..251, LE].
/// Events are raised on a background thread.
/// </summary>
public sealed class HubLink : HubDevice
{
    public override HubModel Model => HubModel.Pro;
    public override bool CanReadBack => true;
    public override bool ReportsPower => true;

    public const int FrameSize = 256;
    public const int PayloadSize = FrameSize - 5;
    const int ChunkData = 240;              // config transfer chunk size used by the web driver

    const byte CmdInfo = 1;
    const byte CmdConfig = 3;
    const byte CmdFactoryReset = 6;
    const byte CmdFlash = 8;
    const byte CmdPower = 9;
    const byte CmdLog = 10;

    SerialPort? port;
    Thread? readerThread;
    readonly object writeLock = new();
    volatile bool closing;

    // config receive
    byte[] cfgBuf = new byte[2000];
    int cfgLen;

    // flash transfers
    byte[]? uploadData;
    byte[]? readBack;

    public override bool IsOpen => port?.IsOpen == true;
    public override bool Busy => uploadData != null || readBack != null;

    public override void Open(string portName)
    {
        Close();
        closing = false;
        port = OpenPort(portName);
        PortName = portName;
        Info = null;
        cfgLen = 0;
        readerThread = new Thread(ReadLoop) { IsBackground = true, Name = "HubLink reader" };
        readerThread.Start();
        Thread.Sleep(100);
        RequestInfo();
    }

    public override void Close()
    {
        closing = true;
        var sp = port;
        port = null;
        uploadData = null;
        readBack = null;
        try { sp?.Close(); } catch { }
        sp?.Dispose();
    }


    // ---------- sending ----------

    void Send(byte cmd, byte[] payload)
    {
        var f = new byte[FrameSize];
        f[0] = cmd;
        Array.Copy(payload, 0, f, 1, Math.Min(payload.Length, PayloadSize));
        Compat.PutU32(f, FrameSize - 4, Crc32.Compute(f, 0, FrameSize - 4));
        lock (writeLock)
        {
            var sp = port ?? throw new InvalidOperationException("Hub is not connected.");
            sp.BaseStream.Write(f, 0, f.Length);
        }
    }

    static byte[] Payload(params byte[] head)
    {
        var p = new byte[PayloadSize];
        head.CopyTo(p, 0);
        return p;
    }

    public void RequestInfo() => Send(CmdInfo, Payload());
    public override void RequestConfig() => Send(CmdConfig, Payload(1));
    public override void FactoryReset() => Send(CmdFactoryReset, Payload());

    /// <summary>Writes the 24-byte settings block (sent as chunked transfer with trailing CRC).</summary>
    public override void SendConfig(byte[] cfg)
    {
        var data = new byte[cfg.Length + 4];
        cfg.CopyTo(data, 0);
        Compat.PutU32(data, cfg.Length, Crc32.Compute(cfg));
        int total = (data.Length + ChunkData - 1) / ChunkData;
        for (int i = 0, off = 0; i < total; i++)
        {
            int n = Math.Min(ChunkData, data.Length - off);
            var p = Payload(2, (byte)total, (byte)(total >> 8), (byte)i, (byte)(i >> 8), (byte)n, (byte)(n >> 8));
            Array.Copy(data, off, p, 7, n);
            Send(CmdConfig, p);
            off += n;
        }
    }

    public override int WriteAlbum(IList<HubImage> album, int frameIntervalMs)
    {
        if (Info == null) throw new InvalidOperationException("Device info not received yet.");
        var data = ImageCodec.Build(album, Info.FlashSize);
        StartUpload(data);
        return data.Length;
    }

    /// <summary>Starts writing an album image to the hub flash. The hub erases, then pulls chunks.</summary>
    public void StartUpload(byte[] flashImage)
    {
        if (Busy) throw new InvalidOperationException("Another flash operation is running.");
        uploadData = flashImage;
        uint len = (uint)flashImage.Length;
        Send(CmdFlash, Payload(1, (byte)len, (byte)(len >> 8), (byte)(len >> 16), (byte)(len >> 24)));
    }

    /// <summary>Erases all album images on the hub.</summary>
    public override void ClearAlbum() => Send(CmdFlash, Payload(3));

    /// <summary>Reads the whole album flash back from the hub.</summary>
    public override void StartReadBack()
    {
        if (Busy) throw new InvalidOperationException("Another flash operation is running.");
        if (Info == null) throw new InvalidOperationException("Device info not received yet.");
        readBack = new byte[Info.FlashSize];
        Send(CmdFlash, Payload(4));
    }

    // ---------- receiving ----------

    void ReadLoop()
    {
        var acc = new List<byte>(4096);
        var buf = new byte[4096];
        bool warnedSync = false;
        try
        {
            while (!closing)
            {
                var sp = port;
                if (sp == null) break;
                int n = sp.BaseStream.Read(buf, 0, buf.Length);
                if (n <= 0) continue;
                acc.AddRange(new ArraySegment<byte>(buf, 0, n));
                while (acc.Count >= FrameSize)
                {
                    var frame = acc.GetRange(0, FrameSize).ToArray();
                    uint crc = BitConverter.ToUInt32(frame, FrameSize - 4);
                    if (crc == Crc32.Compute(frame, 0, FrameSize - 4))
                    {
                        acc.RemoveRange(0, FrameSize);
                        try { Handle(frame); }
                        catch (Exception ex) { Log("handler error: " + ex.Message); }
                    }
                    else
                    {
                        if (!warnedSync) { Log("frame CRC mismatch, resyncing"); warnedSync = true; }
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

    static uint U32(byte[] b, int i) => BitConverter.ToUInt32(b, i);
    static int U16(byte[] b, int i) => b[i] | (b[i + 1] << 8);

    void Handle(byte[] t)
    {
        switch (t[0])
        {
            case CmdInfo:
                Info = new DeviceInfo(U32(t, 1), U32(t, 5), U32(t, 9));
                RaiseInfo(Info);
                break;

            case CmdConfig:
                if (t[1] == 1) { RaiseConfigRequested(); break; }
                if (t[1] == 2)
                {
                    // device -> host chunk: [3][2][total][index][len u16][data...]
                    int total = t[2], index = t[3], len = U16(t, 4);
                    if (index == 0) cfgLen = 0;
                    if (cfgLen + len > cfgBuf.Length || len > PayloadSize - 5) { cfgLen = 0; break; }
                    Array.Copy(t, 6, cfgBuf, cfgLen, len);
                    cfgLen += len;
                    if (index + 1 == total && cfgLen >= 4)
                    {
                        var body = new byte[cfgLen - 4];
                        Array.Copy(cfgBuf, body, body.Length);
                        uint crc = BitConverter.ToUInt32(cfgBuf, cfgLen - 4);
                        cfgLen = 0;
                        if (crc == Crc32.Compute(body)) RaiseConfig(body);
                        else Log("config CRC mismatch");
                    }
                }
                break;

            case CmdFlash:
                HandleFlash(t);
                break;

            case CmdPower:
                RaisePower(new PowerReading(DateTime.Now,
                    U16(t, 1) / 1000.0, U16(t, 3) / 1000.0, U16(t, 5) / 1000.0, U16(t, 7) / 1000.0));
                break;

            case CmdLog:
                int n = Math.Min((int)t[1], PayloadSize - 1);
                Log("hub: " + System.Text.Encoding.ASCII.GetString(t, 2, n).TrimEnd('\0', '\r', '\n'));
                break;

            default:
                Log($"unhandled frame cmd={t[0]} sub={t[1]}");
                break;
        }
    }

    void HandleFlash(byte[] t)
    {
        switch (t[1])
        {
            case 1: // status
                if (t[2] == 2) RaiseProgress("erase", t[3]);
                else if (t[2] == 4)
                {
                    if (uploadData != null) { uploadData = null; RaiseUploadFinished(); }
                }
                else Log($"flash status {t[2]} {t[3]}");
                break;

            case 2: // hub requests a chunk of the upload
            {
                var data = uploadData;
                if (data == null) { Log("hub asked for upload data but none pending"); break; }
                int off = (int)U32(t, 2), len = U16(t, 6);
                len = Compat.Clamp(Math.Min(len, data.Length - off), 0, PayloadSize - 7);
                var p = Payload(2, (byte)off, (byte)(off >> 8), (byte)(off >> 16), (byte)(off >> 24), (byte)len, (byte)(len >> 8));
                Array.Copy(data, off, p, 7, len);
                Send(CmdFlash, p);
                double pct = 100.0 * (off + len) / data.Length;
                RaiseProgress("write", pct);
                if (off + len >= data.Length)
                {
                    uploadData = null;
                    RaiseUploadFinished();
                }
                break;
            }

            case 3: // read-back data chunk
            {
                var rb = readBack;
                if (rb == null) break;
                int off = (int)U32(t, 2), len = U16(t, 6);
                if (off >= 0 && len <= PayloadSize - 7 && off + len <= rb.Length) Array.Copy(t, 8, rb, off, len);
                RaiseProgress("read", 100.0 * (off + len) / rb.Length);
                break;
            }

            case 4: // read-back finished
            {
                var rb = readBack;
                readBack = null;
                if (rb != null) RaiseReadBack(rb);
                break;
            }
        }
    }
}
