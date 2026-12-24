using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using RdpHero.Controls;
using RdpHero.Services;

namespace RdpHero.Tests;

/// <summary>
/// The test program doubles as the program under attack: it starts like RDP Hero does, without its window or settings.
/// Usage: RdpHero.Tests.exe protected|fail-memory|fail-diagnostics|open|terminal|sessions|crash|crash-fast|crash-native report-file [anything]
/// </summary>
internal static class ProtectionTarget
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 2) return 1;
        if (args[0].StartsWith("crash", StringComparison.Ordinal)) SetErrorMode(0); // like a program started from the desktop
        void Report(string line)
        {
            using var file = new FileStream(args[1], FileMode.Append, FileAccess.Write, FileShare.ReadWrite); // the test may be reading
            file.Write(System.Text.Encoding.UTF8.GetBytes(line + "\n"));
        }

        ProcessProtection.Fail = args[0] switch
        {
            "fail-memory" => ProtectionGap.Memory, "fail-diagnostics" => ProtectionGap.Diagnostics, _ => ProtectionGap.None,
        };
        Report($"start {Environment.ProcessId}");
        if (args[0] != "open" && ProcessProtection.HandOver()) return 0;
        string variable = (Environment.GetEnvironmentVariable(ProcessProtection.DiagnosticsVariable) ??
            Environment.GetEnvironmentVariable(ProcessProtection.StartedVariable)) ?? "none";
        Report($"ready {Environment.ProcessId} gaps={ProcessProtection.Gaps} variable={variable} args={string.Join('|', args.Skip(2))}");
        if (args[0].StartsWith("crash", StringComparison.Ordinal) &&
            !SpinWait.SpinUntil(() => File.Exists(args[1] + ".go"), TimeSpan.FromSeconds(30))) return 0; // the test needs a handle first
        if (args[0] == "crash") throw new InvalidOperationException("Crash on purpose, for a test.");
        if (args[0] == "crash-fast") Environment.FailFast("Crash on purpose, for a test.");
        if (args[0] == "crash-native") RaiseException(0xC0000005, 1, 0, 0);
        if (args[0] == "terminal") Report("terminal " + Terminal(args[1] + ".webview2"));
        if (args[0] == "sessions") Report("sessions " + Sessions(args[1] + ".config"));
        Thread.Sleep(TimeSpan.FromMinutes(1)); // the test ends it before that
        return 0;
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    [DllImport("kernel32.dll")]
    private static extern void RaiseException(uint code, uint flags, uint count, nint arguments);

    private static string Sessions(string dir)
    {
        var result = new TaskCompletionSource<string>();
        WindowsDesktop.OnControlThread(async () =>
        {
            try
            {
                await ProtectedSessions.RunAsync(Directory.CreateDirectory(dir).FullName);
                result.SetResult("ok");
            }
            catch (Exception ex) { result.SetResult(ex.GetType().Name + " " + ex.Message.ReplaceLineEndings(" ")); }
        });
        return result.Task.Wait(TimeSpan.FromMinutes(5)) ? result.Task.Result : "timeout";
    }

    /// <summary>WebView2 starts processes of its own that work together with this one.</summary>
    private static string Terminal(string profile)
    {
        var result = new TaskCompletionSource<string>();
        WindowsDesktop.OnControlThread(async () =>
        {
            try
            {
                var terminal = new TerminalControl();
                var window = new Window
                {
                    Content = terminal, Width = 900, Height = 600, ShowInTaskbar = false, ShowActivated = false,
                    Left = -30000, Top = -30000, WindowStartupLocation = WindowStartupLocation.Manual,
                };
                window.Show();
                await terminal.InitializeAsync(profile);
                terminal.Write("hello from a protected process");
                while (!terminal.IsDrained) await Task.Delay(20);
                string line = await terminal.Web.ExecuteScriptAsync("term.buffer.active.getLine(0).translateToString(true)");
                terminal.Close();
                window.Close();
                result.SetResult(line);
            }
            catch (Exception ex) { result.SetResult(ex.GetType().Name + " " + ex.Message); }
        });
        return result.Task.Wait(TimeSpan.FromSeconds(30)) ? result.Task.Result : "timeout";
    }
}

[Collection(WindowsDesktop.Name)] // one after another: some open windows
public sealed class ProcessProtectionTests : IDisposable
{
    private const uint Terminate = 0x1, CreateThread = 0x2, VmOperation = 0x8, VmRead = 0x10, VmWrite = 0x20, DuplicateHandle = 0x40,
        QueryInformation = 0x400, SuspendResume = 0x800, QueryLimited = 0x1000, ReadControl = 0x20000, WriteDac = 0x40000, WriteOwner = 0x80000,
        Synchronize = 0x100000;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rdphero-protect-");
    private readonly List<int> _started = [];
    private readonly Dictionary<string, string> _environment = [];

    private string ReportFile => Path.Combine(_dir.FullName, "report.txt");

    [NotElevatedFact]
    public void OtherProgramsOfTheUserAreRefused()
    {
        int pid = Start("protected", "two words", "a\"quote", "");

        foreach (uint right in new[] { VmRead, VmWrite, VmOperation, CreateThread, DuplicateHandle, QueryInformation, SuspendResume, ReadControl, WriteDac, WriteOwner })
            Assert.True(TryOpen(pid, right) == 5, $"right 0x{right:X} was not refused"); // ERROR_ACCESS_DENIED
        foreach (uint right in new[] { QueryLimited, Synchronize, Terminate }) Assert.Equal(0, TryOpen(pid, right));
    }

    [Fact]
    public void ItHandsOverOnceAndClosesTheDiagnosticsPipe()
    {
        int pid = Start("protected", "two words", "a\"quote", "");

        string[] lines = File.ReadAllLines(ReportFile);
        Assert.Equal(2, lines.Count(l => l.StartsWith("start "))); // the first process and its one copy
        Assert.Equal($"ready {pid} gaps=None variable=none args=two words|a\"quote|", lines[^1]);
        Assert.False(HasDiagnosticsPipe(pid));
    }

    /// <summary>
    /// Some PCs have the .NET variable set for everything. The first process has no protection from the start, so it still
    /// hands over, and also when only our own variable is left over from somewhere.
    /// </summary>
    [Theory]
    [InlineData(ProcessProtection.DiagnosticsVariable, "0")]
    [InlineData(ProcessProtection.StartedVariable, "1")]
    public void ItAlsoHandsOverWhenOneVariableIsSetAnyway(string name, string value)
    {
        _environment[name] = value;
        int pid = Start("protected");
        Assert.Equal(2, File.ReadAllLines(ReportFile).Count(l => l.StartsWith("start ")));
        Assert.Contains("gaps=None variable=none", File.ReadAllLines(ReportFile)[^1]);
        Assert.False(HasDiagnosticsPipe(pid));
    }

    /// <summary>
    /// Windows' error reporting cannot get into the protected process and waited for minutes, with everything still in memory.
    /// </summary>
    [Theory]
    [InlineData("crash")]
    [InlineData("crash-fast")]
    [InlineData("crash-native")]
    public void ACrashEndsTheProcessAtOnce(string mode)
    {
        int pid = Start(mode);
        IntPtr handle = OpenProcess(Synchronize | QueryLimited, false, pid);
        Assert.NotEqual(IntPtr.Zero, handle);
        try
        {
            File.WriteAllText(ReportFile + ".go", "");
            Assert.Equal(0u, WaitForSingleObject(handle, 10_000));
            Assert.True(GetExitCodeProcess(handle, out uint code));
            Assert.True(code >= 0x80000000, $"it ended with {code:X}, not with a crash");
        }
        finally { CloseHandle(handle); }
    }

    /// <summary>The first process ends without a log, so the second one has to know that something went wrong there.</summary>
    [Fact]
    public void AProblemInTheFirstProcessIsNotForgotten()
    {
        _environment[ProcessProtection.DiagnosticsVariable] = "0";
        _environment[ProcessProtection.StartedVariable] = "incomplete";
        Start("protected");
        Assert.Contains("gaps=Memory variable=none", File.ReadAllLines(ReportFile)[^1]);
    }

    /// <summary>It still starts, once, and knows what is missing.</summary>
    [Theory]
    [InlineData("fail-memory", "Memory", 2, false)]
    [InlineData("fail-diagnostics", "Diagnostics", 1, true)]
    public void AFailedStepIsKnownByName(string mode, string gap, int processes, bool pipe)
    {
        int pid = Start(mode);
        string[] lines = File.ReadAllLines(ReportFile);
        Assert.Contains($"gaps={gap} variable=none", lines[^1]);
        Assert.Equal(processes, lines.Count(l => l.StartsWith("start ")));
        Assert.Equal(pipe, HasDiagnosticsPipe(pid));
    }

    /// <summary>
    /// Both variables are set, so it takes itself for the second process, but Windows created it without the limits. It sets
    /// them, and still says that they were not there from the start.
    /// </summary>
    [NotElevatedFact]
    public void LimitsThatCameLateAreAGap()
    {
        _environment[ProcessProtection.DiagnosticsVariable] = "0";
        _environment[ProcessProtection.StartedVariable] = "1";
        int pid = Start("protected");
        string[] lines = File.ReadAllLines(ReportFile);
        Assert.Contains("gaps=Memory variable=none", lines[^1]);
        Assert.Equal(1, lines.Count(l => l.StartsWith("start ")));
        Assert.Equal(5, TryOpen(pid, VmRead));
    }

    [Theory]
    [InlineData("D:P(A;;0x1FFFFF;;;SY)(A;;0x101001;;;OW)", true)]
    [InlineData("D:P(A;;0x101001;;;OW)(A;;0x1FFFFF;;;SY)", true)] // another order
    [InlineData("D:(A;;0x1FFFFF;;;SY)(A;;0x101001;;;OW)", false)] // could inherit more
    [InlineData("D:P(A;;0x1FFFFF;;;SY)(A;;0x101001;;;OW)(A;;0x10;;;WD)", false)] // one more
    [InlineData("D:P(A;;0x1FFFFF;;;SY)(A;;0x101011;;;OW)", false)] // may read memory
    [InlineData("D:P(A;;0x1FFFFF;;;SY)", false)]
    [InlineData("O:SY", false)] // no list: everyone may do everything
    public void LimitsAreComparedByWhatTheyAllow(string found, bool same) =>
        Assert.Equal(same, ProcessProtection.SameLimits(new(found), new("D:P(A;;0x1FFFFF;;;SY)(A;;0x101001;;;OW)")));

    [Fact]
    public void EveryGapIsExplained()
    {
        Assert.Null(ProcessProtection.Describe(ProtectionGap.None));
        var texts = new[] { ProtectionGap.Memory, ProtectionGap.Diagnostics, ProtectionGap.Memory | ProtectionGap.Diagnostics, ProtectionGap.Debugger }
            .Select(ProcessProtection.Describe).ToList();
        Assert.Equal(4, texts.Distinct().Count());
        Assert.All(texts, text => Assert.Contains("Other programs running under your account", text));
    }

    /// <summary>For example when RDP Hero already runs as administrator and is started once more without.</summary>
    [Fact]
    public void AMarkerItMayNotOpenDoesNotStopTheProgram()
    {
        // Synchronize is what the default permissions of an administrator's program leave to the others.
        foreach (var (rights, marked) in new[] { ("0x100000", true), ("0x20000", false) })
        {
            string name = "RdpHero.Test." + Guid.NewGuid().ToString("N");
            var security = new System.Security.AccessControl.MutexSecurity();
            security.SetSecurityDescriptorSddlForm($"D:P(A;;{rights};;;WD)");
            var foreign = MutexAcl.Create(false, name, out _, security);
            var own = App.MarkRunning(name);
            Assert.Equal(marked, own != null);
            foreign.Dispose(); // the other one ends
            if (marked) MutexAcl.OpenExisting(name, System.Security.AccessControl.MutexRights.Synchronize).Dispose(); // setup still finds it
            own?.Dispose();
        }
    }

    /// <summary>Without the protection both ways in are open, so the tests above would notice if it did nothing.</summary>
    [Fact]
    public void WithoutItBothWaysInAreOpen()
    {
        int pid = Start("open");
        Assert.Equal(0, TryOpen(pid, VmRead | DuplicateHandle | WriteDac));
        Assert.True(HasDiagnosticsPipe(pid));
    }

    /// <summary>Setup cannot see the protected process by itself.</summary>
    [Fact]
    public void SetupLooksForTheNameTheProgramHolds()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "RdpHero.slnx"))) folder = folder.Parent!;
        Assert.Contains("AppMutex=" + App.RunningName, File.ReadAllLines(Path.Combine(folder.FullName, "installer", "RdpHero.iss")));
    }

    [Fact]
    public void TheTerminalWorksInAProtectedProcess()
    {
        Start("terminal");
        Assert.Equal("terminal \"hello from a protected process\"", WaitFor("terminal "));
    }

    /// <summary>Also needs RDPHERO_LAB_SSH_PASSWORD. Uses the clipboard of this PC.</summary>
    [LabFact("RDPHERO_LAB_RDP_PASSWORD")]
    public void Lab_SessionsWorkInAProtectedProcess()
    {
        Start("sessions");
        Assert.Equal("sessions ok", WaitFor("sessions ", seconds: 320));
    }

    /// <summary>Returns the id of the process that finally runs.</summary>
    private int Start(string mode, params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "RdpHero.Tests.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[] { mode, ReportFile }.Concat(args)) info.ArgumentList.Add(arg);
        // The .NET these tests run on; it does not have to be the one Windows knows.
        info.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        info.Environment.Remove(ProcessProtection.DiagnosticsVariable);
        foreach (var (name, value) in _environment) info.Environment[name] = value;
        using var first = Process.Start(info)!;
        int pid = int.Parse(WaitFor("ready ").Split(' ')[1]);
        _started.Add(pid);
        return pid;
    }

    private string WaitFor(string prefix, int seconds = 40)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(seconds); Thread.Sleep(50))
        {
            try
            {
                string text = "";
                if (File.Exists(ReportFile))
                {
                    using var reader = new StreamReader(new FileStream(ReportFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                    text = reader.ReadToEnd();
                }
                if (text.EndsWith('\n') && text.Split('\n').FirstOrDefault(l => l.StartsWith(prefix)) is { } line) return line;
            }
            catch (IOException) { } // not there yet
        }
        throw new TimeoutException($"No \"{prefix}\" in: {(File.Exists(ReportFile) ? File.ReadAllText(ReportFile) : "nothing")}");
    }

    /// <summary>0, or the Windows error.</summary>
    private static int TryOpen(int pid, uint rights)
    {
        IntPtr handle = OpenProcess(rights, false, pid);
        if (handle == IntPtr.Zero) return Marshal.GetLastWin32Error();
        CloseHandle(handle);
        return 0;
    }

    private static bool HasDiagnosticsPipe(int pid) =>
        Directory.GetFiles(@"\\.\pipe\").Any(p => p.EndsWith($"dotnet-diagnostic-{pid}", StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        foreach (int pid in _started)
        {
            IntPtr handle = OpenProcess(Terminate | Synchronize, false, pid);
            if (handle == IntPtr.Zero) continue;
            TerminateProcess(handle, 0);
            WaitForSingleObject(handle, 5000);
            CloseHandle(handle);
        }
        // WebView2's own processes may keep the profile for a moment.
        try { _dir.Delete(true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint code);

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr process, uint code);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>Administrators keep access on purpose, so there is nothing to refuse when the tests run as one.</summary>
public sealed class NotElevatedFactAttribute : FactAttribute
{
    public NotElevatedFactAttribute()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) Skip = "Run without administrator rights.";
    }
}
