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

        else
        {
            // anything that goes wrong is written down, so a crash can be tracked down afterwards
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) => CrashLog.Write("UI", e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write("fatal", e.ExceptionObject as Exception);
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

/// <summary>Errors go to %LOCALAPPDATA%\HubScreen\crash.log (kept short), instead of a dialog or nothing at all.</summary>
static class CrashLog
{
    public static string Path => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HubScreen", "crash.log");

    static DateTime lastUi;

    public static void Write(string kind, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var fi = new FileInfo(Path);
            if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
            // the same error in every repaint would fill the log: at most one UI error a second
            if (kind == "UI") { if ((DateTime.Now - lastUi).TotalSeconds < 1) return; lastUi = DateTime.Now; }
            var nl = Environment.NewLine;
            File.AppendAllText(Path, $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} {kind} (v{typeof(CrashLog).Assembly.GetName().Version}){nl}{ex}{nl}{nl}");
        }
        catch { }
    }
}
