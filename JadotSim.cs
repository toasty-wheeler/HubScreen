using System.Collections.Concurrent;
using System.Text;

namespace HubScreen;

/// <summary>
/// A pretend Jadot V1 Pro for the self-test (HUBSCREEN_SELFTEST_JADOT=1). It is the USB pipe itself:
/// host writes are handled at once and the replies queue up as 64-byte text packets, the way the
/// jadot.cn web tool expects the real screen to answer. It keeps what it receives so the test can check it.
/// </summary>
sealed class JadotSim : IBulkPipe
{
    readonly BlockingCollection<byte[]> replies = new();
    readonly Random rnd = new(11);
    public int Brightness = 180, Rotation, FollowPc = 1, DisplayWrites, PreErases;
    public byte[]? Data;
    public string Events = "";
    MemoryStream? incoming;
    long expected;
    readonly bool v2;

    /// <param name="v2">Answer as the 2.4" 320x240 Jadot V2 instead of the 1.9" V1 Pro.</param>
    public JadotSim(bool v2 = false) => this.v2 = v2;

    void Reply(string s)
    {
        if (rnd.Next(5) == 0) replies.Add(Encoding.ASCII.GetBytes("LOG,idle"));   // chatter the host must skip
        replies.Add(Encoding.ASCII.GetBytes(s));
    }

    public void Write(byte[] data, int offset, int count, int timeoutMs)
    {
        if (incoming != null)
        {
            incoming.Write(data, offset, count);
            if (incoming.Length >= expected)
            {
                Data = incoming.ToArray();
                incoming = null;
                Reply(Data.Length == expected && Encoding.ASCII.GetString(Data, 0, 4) == "GFM1" ? "DONE," + expected : "ERR,VERIFY");
            }
            return;
        }
        if (count < 3 || data[offset] != 0xA5 || data[offset + 1] != 0x5A) { Events += "junk "; return; }
        byte cmd = data[offset + 2];
        byte Arg(int i) => count > 3 + i ? data[offset + 3 + i] : (byte)0;
        uint U32() => BitConverter.ToUInt32(data, offset + 3);
        switch (cmd)
        {
            case 9: Reply("PONG,A1"); break;
            case 7: Reply(v2 ? "JED,ef4017,64,8,7.9,50,320,240,GFM2,GFM3,LZ4P,HW=V2" : "JED,ef4017,64,8,7.9,70,320,170,GFM2,GFM3,LZ4P,HW=V1P"); break;
            case 12: Reply("FW,1,info,01025200,0,app"); break;
            case 8:
                switch (Arg(0))
                {
                    case 252: Reply($"STA,{Brightness},0,{Rotation},{FollowPc}"); break;
                    case 255: Brightness = Arg(1); DisplayWrites++; Reply("DSP," + Brightness); break;
                    case 254: Rotation = Arg(1); DisplayWrites++; Reply("ROT," + Rotation); break;
                    case 253: FollowPc = Arg(1); DisplayWrites++; Reply("VSO," + FollowPc); break;
                    default: Reply("ERR,unsupported"); break;
                }
                break;
            case 4: PreErases++; Reply("OK_ERASE," + U32()); break;
            case 3: Events += "reset "; Reply("RST,2"); break;
            case 1:
                expected = U32();
                incoming = new MemoryStream();
                Events += "start ";
                break;
            default: Events += $"cmd{cmd} "; break;
        }
    }

    public int Read(byte[] buf, int timeoutMs)
    {
        if (!replies.TryTake(out var p, timeoutMs)) return 0;
        int n = Math.Min(buf.Length, p.Length);
        Array.Copy(p, buf, n);
        return n;
    }

    public void VendorOut(byte request, ushort value, ushort index) => Events += $"vendor{request} ";

    public void Dispose() { }
}
