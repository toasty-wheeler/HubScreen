using System.Collections.Concurrent;

namespace HubScreen;

/// <summary>One direction of an in-memory byte pipe.</summary>
sealed class PipeStream(BlockingCollection<byte[]> inbox, BlockingCollection<byte[]> outbox) : Stream
{
    byte[] pending = [];
    int pendingAt;

    public static (Stream A, Stream B) Pair()
    {
        var ab = new BlockingCollection<byte[]>();
        var ba = new BlockingCollection<byte[]>();
        return (new PipeStream(ba, ab), new PipeStream(ab, ba));
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (pendingAt >= pending.Length)
        {
            try { pending = inbox.Take(); } catch (InvalidOperationException) { return 0; }
            pendingAt = 0;
        }
        int n = Math.Min(count, pending.Length - pendingAt);
        Array.Copy(pending, pendingAt, buffer, offset, n);
        pendingAt += n;
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        var b = new byte[count];
        Array.Copy(buffer, offset, b, 0, count);
        try { outbox.Add(b); } catch (InvalidOperationException) { throw new IOException("pipe closed"); }
    }

    protected override void Dispose(bool disposing)
    {
        inbox.CompleteAdding();
        outbox.CompleteAdding();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>
/// A pretend AudioX/HubX for the self-test (HUBSCREEN_SELFTEST_ULTRA=audiox|hubx). It answers
/// the way the hmlab.tech web driver expects the real hub to, sends its frames in odd-sized
/// pieces to exercise resyncing, and keeps what it receives so the test can check it.
/// </summary>
sealed class UltraSim
{
    readonly Stream s;
    readonly HubModel model;
    readonly Thread thread;
    public byte[] Config = new byte[UltraConfig.MinSize + 3];
    public byte[]? Image;
    public int Frames, Interval, Page = 2, ConfigWrites, Clears;
    public string Events = "";
    readonly Random rnd = new(7);

    public UltraSim(Stream s, HubModel model)
    {
        this.s = s;
        this.model = model;
        Config[5] = 60; Config[6] = 1; Config[411] = 0; Config[412] = 1;
        for (int i = 0; i < Config.Length; i++) if (i > 16 && i < 405) Config[i] = (byte)(i * 7);   // EQ etc. must come back untouched
        thread = new Thread(Run) { IsBackground = true, Name = "UltraSim" };
        thread.Start();
    }

    void Send(byte cmd, byte[] payload)
    {
        var f = new byte[UltraLink.FrameSize];
        f[0] = 0xAA;
        f[2] = cmd;
        Array.Copy(payload, 0, f, 3, Math.Min(payload.Length, UltraLink.PayloadSize));
        f[1] = Crc8.Compute(f, 2, 1 + UltraLink.PayloadSize);
        // a little line noise before the frame, then the frame in two writes
        if (rnd.Next(4) == 0) s.Write([0x00, 0x13], 0, 2);
        int cut = rnd.Next(1, f.Length - 1);
        s.Write(f, 0, cut);
        s.Write(f, cut, f.Length - cut);
    }

    void Run()
    {
        var acc = new List<byte>();
        var buf = new byte[1024];
        byte[]? cfgIn = null;
        try
        {
            while (true)
            {
                int n = s.Read(buf, 0, buf.Length);
                if (n <= 0) return;
                acc.AddRange(buf.Take(n));
                while (acc.Count >= UltraLink.FrameSize)
                {
                    var f = acc.GetRange(0, UltraLink.FrameSize).ToArray();
                    acc.RemoveRange(0, UltraLink.FrameSize);
                    if (f[0] != 0xAA || f[1] != Crc8.Compute(f, 2, 1 + UltraLink.PayloadSize)) { Events += "BADFRAME "; continue; }
                    Handle(f, ref cfgIn);
                }
            }
        }
        catch (Exception ex) { Events += "sim error " + ex.Message; }
    }

    void Handle(byte[] f, ref byte[]? cfgIn)
    {
        const int P = 3;
        var p = new byte[UltraLink.PayloadSize];
        switch (f[2])
        {
            case 17:
                Compat.PutU32(p, 0, (uint)model.ProductId() | 0x01);
                Compat.PutU32(p, 4, 0x010302);
                Compat.PutU32(p, 8, 16 * 1024 * 1024);
                p[12] = 2;
                Compat.PutU16(p, 13, 140);
                Send(17, p);
                break;
            case 18:
                SendConfig();
                break;
            case 19:
            {
                int count = f[P], index = f[P + 1], len = f[P + 2] | (f[P + 3] << 8);
                if (index == 0) cfgIn = new byte[count * 246];
                Array.Copy(f, P + 4, cfgIn!, index * 246, len);
                if (index == count - 1)
                {
                    int total = index * 246 + len;
                    var body = cfgIn!.Take(total - 1).ToArray();
                    if (cfgIn![total - 1] == Crc8.Compute(body, 0, body.Length)) { Config = body; ConfigWrites++; }
                    else Events += "CFGCRC ";
                }
                break;
            }
            case 20: Events += "reset "; break;
            case 22:
                if (f[P] >= 2) Page = f[P];
                p[0] = (byte)Page; p[1] = 0xFC; p[2] = 0;
                Send(22, p);
                break;
            case 49:
            {
                Frames = f[P] | (f[P + 1] << 8);
                Interval = f[P + 2] | (f[P + 3] << 8);
                int total = (int)BitConverter.ToUInt32(f, P + 4);
                uint session = BitConverter.ToUInt32(f, P + 8);
                Image = new byte[total];
                new Thread(() => Pull(total, session)) { IsBackground = true }.Start();
                break;
            }
            case 50:
            {
                uint off = BitConverter.ToUInt32(f, P);
                int len = f[P + 4] | (f[P + 5] << 8);
                Array.Copy(f, P + 6, Image!, off, len);
                lock (this) { got = (int)off + len; Monitor.PulseAll(this); }
                break;
            }
            case 51: Clears++; Image = null; break;
            case 52: Events += "done "; break;
            case 53: Events += "cancel "; break;
            case 54: Events += "status? "; break;
        }
    }

    int got;

    void Pull(int total, uint session)
    {
        for (int off = 0; off < total; off += 244)
        {
            int len = Math.Min(244, total - off);
            var p = new byte[UltraLink.PayloadSize];
            Compat.PutU32(p, 0, (uint)off);
            Compat.PutU16(p, 4, len);
            lock (this) got = -1;
            Send(50, p);
            lock (this) while (got != off + len) if (!Monitor.Wait(this, 2000)) { Events += "pull timeout "; return; }
        }
        var st = new byte[UltraLink.PayloadSize];
        st[0] = 2;
        Compat.PutU32(st, 1, (uint)total);
        Compat.PutU32(st, 5, (uint)total);
        Compat.PutU32(st, 9, session);
        Send(54, st);
    }

    void SendConfig()
    {
        var data = Config.Concat([Crc8.Compute(Config, 0, Config.Length)]).ToArray();
        int count = (data.Length + 245) / 246;
        for (int i = 0; i < count; i++)
        {
            int len = Math.Min(246, data.Length - i * 246);
            var p = new byte[UltraLink.PayloadSize];
            p[0] = (byte)count; p[1] = (byte)i;
            Compat.PutU16(p, 2, len);
            Array.Copy(data, i * 246, p, 4, len);
            Send(19, p);
        }
    }
}
