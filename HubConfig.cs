namespace HubScreen;

/// <summary>The hub's 24-byte settings block (layout taken from the web driver).</summary>
public sealed class HubConfig
{
    public byte Language;             // web UI language, kept as-is
    public byte WebHelp = 1;          // web UI tooltips, kept as-is
    public byte StartPage = 2;        // 0 Power, 1 Album, 2 sRGB
    public byte Orientation;          // 0 = 0°, 1 = 180°, 2 = 90°, 3 = 270°
    public byte Brightness = 30;      // 1..30
    public byte AlbumFill = 1;        // 1 = crop to fill, 0 = fit with black bars (used when adding images)
    public byte AlbumTrimFrames = 1;  // trim GIF frames that don't fit
    public byte SingleTap;            // 0 none, 1 toggle page
    public byte DoubleTap;            // 0 none, 1 toggle page
    public byte Tilt;                 // 0 none, 1 toggle orientation
    public byte Shake;                // 0 none, 1 toggle page, 2 open web driver
    public byte ShakeSensitivity = 50;// 0..70
    public byte ScreenFollowsPc = 1;  // 0 off, 1 on
    public byte[] Reserved = new byte[5];
    public byte PowerStyle;           // 0 Mechanical, 1 Dog, 2 Flower
    public byte SlideRandom = 1;      // 0 sequence, 1 random
    public ushort Transitions = 255;  // bitmask of 8 transition effects
    public byte SlideInterval = 3;    // seconds, 1..200
    public byte SrgbStyle = 2;        // point style 0..5

    public const int Size = 24;

    public byte[] Pack()
    {
        var b = new byte[Size];
        b[0] = Language; b[1] = WebHelp; b[2] = StartPage; b[3] = Orientation; b[4] = Brightness;
        b[5] = AlbumFill; b[6] = AlbumTrimFrames; b[7] = SingleTap; b[8] = DoubleTap; b[9] = Tilt;
        b[10] = Shake; b[11] = ShakeSensitivity; b[12] = ScreenFollowsPc;
        Reserved.CopyTo(b, 13);
        b[18] = PowerStyle; b[19] = SlideRandom;
        b[20] = (byte)Transitions; b[21] = (byte)(Transitions >> 8);
        b[22] = SlideInterval; b[23] = SrgbStyle;
        return b;
    }

    public static HubConfig Unpack(byte[] b)
    {
        if (b.Length < Size) throw new ArgumentException($"config is {b.Length} bytes, expected {Size}");
        return new HubConfig
        {
            Language = b[0], WebHelp = b[1], StartPage = b[2], Orientation = b[3], Brightness = b[4],
            AlbumFill = b[5], AlbumTrimFrames = b[6], SingleTap = b[7], DoubleTap = b[8], Tilt = b[9],
            Shake = b[10], ShakeSensitivity = b[11], ScreenFollowsPc = b[12],
            Reserved = b.Skip(13).Take(5).ToArray(),
            PowerStyle = b[18], SlideRandom = b[19],
            Transitions = (ushort)(b[20] | (b[21] << 8)),
            SlideInterval = b[22], SrgbStyle = b[23],
        };
    }
}
