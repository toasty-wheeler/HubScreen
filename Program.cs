namespace HubScreen;

/// <summary>Options for the off-screen self test (HUBSCREEN_SELFTEST=&lt;output folder&gt;).</summary>
public sealed class SelfTest
{
    public required string Dir { get; init; }
    public int Seconds { get; init; } = 6;
    public string[] AddFiles { get; init; } = [];
    public bool ReadBack { get; init; }

    public static SelfTest? FromEnvironment()
    {
        var dir = Environment.GetEnvironmentVariable("HUBSCREEN_SELFTEST");
        if (string.IsNullOrWhiteSpace(dir)) return null;
        Directory.CreateDirectory(dir);
        int.TryParse(Environment.GetEnvironmentVariable("HUBSCREEN_SELFTEST_SECS"), out int secs);
        return new SelfTest
        {
            Dir = dir,
            Seconds = secs > 0 ? secs : 6,
            AddFiles = (Environment.GetEnvironmentVariable("HUBSCREEN_SELFTEST_ADD") ?? "")
                .Split(';').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray(),
            ReadBack = Environment.GetEnvironmentVariable("HUBSCREEN_SELFTEST_READBACK") == "1",
        };
    }
}

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("HUBSCREEN_EXPORT_ICONS") is { Length: > 0 } iconDir)
        {
            IconArt.Export(iconDir);
            return;
        }
        var selfTest = SelfTest.FromEnvironment();
        if (selfTest != null)
        {
            // never leave a crash dialog behind in a test run
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                try { File.WriteAllText(Path.Combine(selfTest.Dir, "error.txt"), e.ExceptionObject.ToString()); } catch { }
                Environment.Exit(3);
            };
        }

        using var mutex = new Mutex(true, @"Local\HubScreen.SingleInstance", out bool first);
        if (!first && selfTest == null)
        {
            MessageBox.Show("HubScreen is already running (check the tray).", "HubScreen");
            return;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        bool startHidden = args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        Application.Run(new MainForm(selfTest, startHidden));
    }
}
