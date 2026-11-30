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

public sealed record DeviceInfo(uint HwId, uint FwVersion, uint FlashSize)
{
    public string FwText => $"{(FwVersion >> 16) & 0xFF}.{(FwVersion >> 8) & 0xFF}.{FwVersion & 0xFF}";
    /// <summary>How many full-screen frames fit in external flash (same formula as the web driver).</summary>
    public int MaxFrames => (int)Math.Max(0, ((long)FlashSize - ImageCodec.TableSize) / ImageCodec.FrameBytes);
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
public sealed class HubLink : IDisposable
{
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

    public string? PortName { get; private set; }
    public DeviceInfo? Info { get; private set; }
    public bool IsOpen => port?.IsOpen == true;
    public bool Busy => uploadData != null || readBack != null;

    public event Action<DeviceInfo>? InfoReceived;
    public event Action<byte[]>? ConfigReceived;
    public event Action? ConfigRequested;
    public event Action<PowerReading>? PowerReceived;
    public event Action<string>? LogLine;
    public event Action? Disconnected;
    /// <summary>(stage, percent) where stage is "erase", "write", "read".</summary>
    public event Action<string, double>? FlashProgress;
    public event Action? UploadFinished;
    public event Action<byte[]>? ReadBackFinished;

    /// <summary>Finds the hub's COM port from the USB enumeration in the registry.</summary>
    public static string? FindPort()
    {
        var present = new HashSet<string>(SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);
        using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
        if (usb == null) return null;
        foreach (var devName in usb.GetSubKeyNames())
        {
            if (!devName.StartsWith("VID_C019&PID_0401", StringComparison.OrdinalIgnoreCase)) continue;
            using var dev = usb.OpenSubKey(devName);
            if (dev == null) continue;
            foreach (var inst in dev.GetSubKeyNames())
            {
                using var p = dev.OpenSubKey(inst + @"\Device Parameters");
                if (p?.GetValue("PortName") is string name && present.Contains(name)) return name;
            }
        }
        return null;
    }

    public void Open(string portName)
    {
        Close();
        closing = false;
        var sp = new SerialPort(portName, 115200, Parity.None, 8, StopBits.One)
        {
            DtrEnable = true,
            RtsEnable = true,
            ReadBufferSize = 65536,
            WriteBufferSize = 65536,
            WriteTimeout = 2000,
        };
        sp.Open();
        port = sp;
        PortName = portName;
        Info = null;
        cfgLen = 0;
        readerThread = new Thread(ReadLoop) { IsBackground = true, Name = "HubLink reader" };
        readerThread.Start();
        Thread.Sleep(100);
        RequestInfo();
    }

    public void Close()
    {
        closing = true;
        var sp = port;
        port = null;
        uploadData = null;
        readBack = null;
        try { sp?.Close(); } catch { }
        sp?.Dispose();
    }

    public void Dispose() => Close();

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
    public void RequestConfig() => Send(CmdConfig, Payload(1));
    public void FactoryReset() => Send(CmdFactoryReset, Payload());

    /// <summary>Writes the 24-byte settings block (sent as chunked transfer with trailing CRC).</summary>
    public void SendConfig(byte[] cfg)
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

    /// <summary>Starts writing an album image to the hub flash. The hub erases, then pulls chunks.</summary>
    public void StartUpload(byte[] flashImage)
    {
        if (Busy) throw new InvalidOperationException("Another flash operation is running.");
        uploadData = flashImage;
        uint len = (uint)flashImage.Length;
        Send(CmdFlash, Payload(1, (byte)len, (byte)(len >> 8), (byte)(len >> 16), (byte)(len >> 24)));
    }

    /// <summary>Erases all album images on the hub.</summary>
    public void ClearAlbum() => Send(CmdFlash, Payload(3));

    /// <summary>Reads the whole album flash back from the hub.</summary>
    public void StartReadBack()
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
                        catch (Exception ex) { LogLine?.Invoke("handler error: " + ex.Message); }
                    }
                    else
                    {
                        if (!warnedSync) { LogLine?.Invoke("frame CRC mismatch, resyncing"); warnedSync = true; }
                        acc.RemoveAt(0);
                    }
                }
            }
        }
        catch (Exception ex) when (!closing)
        {
            LogLine?.Invoke("serial read failed: " + ex.Message);
        }
        catch { }
        if (!closing)
        {
            Close();
            Disconnected?.Invoke();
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
                InfoReceived?.Invoke(Info);
                break;

            case CmdConfig:
                if (t[1] == 1) { ConfigRequested?.Invoke(); break; }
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
                        if (crc == Crc32.Compute(body)) ConfigReceived?.Invoke(body);
                        else LogLine?.Invoke("config CRC mismatch");
                    }
                }
                break;

            case CmdFlash:
                HandleFlash(t);
                break;

            case CmdPower:
                PowerReceived?.Invoke(new PowerReading(DateTime.Now,
                    U16(t, 1) / 1000.0, U16(t, 3) / 1000.0, U16(t, 5) / 1000.0, U16(t, 7) / 1000.0));
                break;

            case CmdLog:
                int n = Math.Min((int)t[1], PayloadSize - 1);
                LogLine?.Invoke("hub: " + System.Text.Encoding.ASCII.GetString(t, 2, n).TrimEnd('\0', '\r', '\n'));
                break;

            default:
                LogLine?.Invoke($"unhandled frame cmd={t[0]} sub={t[1]}");
                break;
        }
    }

    void HandleFlash(byte[] t)
    {
        switch (t[1])
        {
            case 1: // status
                if (t[2] == 2) FlashProgress?.Invoke("erase", t[3]);
                else if (t[2] == 4)
                {
                    if (uploadData != null) { uploadData = null; UploadFinished?.Invoke(); }
                }
                else LogLine?.Invoke($"flash status {t[2]} {t[3]}");
                break;

            case 2: // hub requests a chunk of the upload
            {
                var data = uploadData;
                if (data == null) { LogLine?.Invoke("hub asked for upload data but none pending"); break; }
                int off = (int)U32(t, 2), len = U16(t, 6);
                len = Compat.Clamp(Math.Min(len, data.Length - off), 0, PayloadSize - 7);
                var p = Payload(2, (byte)off, (byte)(off >> 8), (byte)(off >> 16), (byte)(off >> 24), (byte)len, (byte)(len >> 8));
                Array.Copy(data, off, p, 7, len);
                Send(CmdFlash, p);
                double pct = 100.0 * (off + len) / data.Length;
                FlashProgress?.Invoke("write", pct);
                if (off + len >= data.Length)
                {
                    uploadData = null;
                    UploadFinished?.Invoke();
                }
                break;
            }

            case 3: // read-back data chunk
            {
                var rb = readBack;
                if (rb == null) break;
                int off = (int)U32(t, 2), len = U16(t, 6);
                if (off >= 0 && len <= PayloadSize - 7 && off + len <= rb.Length) Array.Copy(t, 8, rb, off, len);
                FlashProgress?.Invoke("read", 100.0 * (off + len) / rb.Length);
                break;
            }

            case 4: // read-back finished
            {
                var rb = readBack;
                readBack = null;
                if (rb != null) ReadBackFinished?.Invoke(rb);
                break;
            }
        }
    }
}
