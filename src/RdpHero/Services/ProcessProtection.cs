using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace RdpHero.Services;

/// <summary>What is missing from the protection against other programs of the same user.</summary>
[Flags]
public enum ProtectionGap
{
    None = 0,
    /// <summary>The access list could not be set, or Windows does not report it as set.</summary>
    Memory = 1,
    /// <summary>The restart without .NET's diagnostics channel failed.</summary>
    Diagnostics = 2,
    /// <summary>Started from a debugger, which needs both ways in.</summary>
    Debugger = 4,
}

/// <summary>
/// Keeps other programs of the same user out of this process, before it holds any secret.
///
/// .NET opens a diagnostics pipe that any program of the user can ask for a memory dump. Only an environment variable turns
/// it off, and .NET reads that before our code runs. So the first process starts the program again with the variable set and
/// ends. The second one is created with an access list that refuses reading its memory; there is no moment without it.
///
/// This stops simple password stealers. It does not stop administrators, keyloggers, window hooks, a takeover
/// of running threads or a replaced program.
/// </summary>
internal static class ProcessProtection
{
    internal const string DiagnosticsVariable = "DOTNET_EnableDiagnostics";

    /// <summary>
    /// Tells the second process that it is the second one. The variable above can be set on a PC anyway, and then the first
    /// process would keep running although it was created without the access list.
    /// </summary>
    internal const string StartedVariable = "RDPHERO_PROTECTED_START";

    private const string Started = "1", StartedIncomplete = "incomplete"; // the first process could not protect itself

    /// <summary>
    /// PROCESS_QUERY_LIMITED_INFORMATION, SYNCHRONIZE and PROCESS_TERMINATE. The Restart Manager, which setups use to close
    /// programs, also wants PROCESS_VM_READ. It cannot have that; our setup looks for <see cref="App.RunningName"/> instead.
    /// </summary>
    private const int AllowedToUser = 0x1000 | 0x100000 | 0x1;

    private const int FullAccess = 0x1FFFFF;

    private const uint NoCrashReport = 2; // SEM_NOGPFAULTERRORBOX

    /// <summary>The steps that failed. The program runs anyway, says so in its window and asks before it unlocks Passbolt.</summary>
    public static ProtectionGap Gaps { get; private set; }

    /// <summary>For tests: steps that fail.</summary>
    internal static ProtectionGap Fail { get; set; }

    /// <summary>For the user: what is missing and what that means. Null when nothing is.</summary>
    public static string? Describe(ProtectionGap gaps)
    {
        if (gaps == ProtectionGap.None) return null;
        string what = gaps.HasFlag(ProtectionGap.Debugger) ? "RDP Hero was started from a debugger, so its protection against other programs is off."
            : (gaps & (ProtectionGap.Memory | ProtectionGap.Diagnostics)) switch
            {
                ProtectionGap.Memory => "RDP Hero could not close its memory to other programs.",
                ProtectionGap.Diagnostics => "RDP Hero could not turn off .NET's diagnostics channel.",
                _ => "RDP Hero could not close its memory to other programs or turn off .NET's diagnostics channel.",
            };
        return what + " Other programs running under your account may be able to read passwords and Passbolt keys while it uses them.";
    }

    /// <summary>Call first in Main. True when a protected copy took over: this process then has to end.</summary>
    public static bool HandOver()
    {
        if (Debugger.IsAttached) // it could not follow into the new process, and debugging would be off there
        {
            Gaps = ProtectionGap.Debugger;
            return false;
        }
        // Also before starting the second process: this one holds a handle to it for a moment.
        if (!Try(ProtectionGap.Memory, () => Restrict(GetCurrentProcess()))) Gaps |= ProtectionGap.Memory;
        string? started = Environment.GetEnvironmentVariable(StartedVariable);
        if (started == StartedIncomplete) Gaps |= ProtectionGap.Memory;
        if (Environment.GetEnvironmentVariable(DiagnosticsVariable) != "0" || started is not (Started or StartedIncomplete))
        {
            if (Try(ProtectionGap.Diagnostics, StartAgain)) return true;
            Gaps |= ProtectionGap.Diagnostics;
        }
        // Windows' crash report cannot get into the protected process: it would hang there after a crash, with everything still in
        // memory. A report could also contain secrets.
        SetErrorMode(GetErrorMode() | NoCrashReport);
        // Read by now. Programs opened from here should not inherit them.
        Environment.SetEnvironmentVariable(DiagnosticsVariable, null);
        Environment.SetEnvironmentVariable(StartedVariable, null);
        return false;
    }

    private static bool Try(ProtectionGap gap, Action step)
    {
        try
        {
            if (Fail.HasFlag(gap)) return false;
            step();
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// The owner of a process may normally change its permissions. An entry for OWNER RIGHTS (OW) replaces that right.
    /// SYSTEM (SY) and administrators (BA) keep full access; they could take it anyway.
    /// </summary>
    private static byte[] Descriptor()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var descriptor = new RawSecurityDescriptor(
            $"D:P(A;;0x{FullAccess:X};;;SY)(A;;0x{FullAccess:X};;;BA)(A;;0x{AllowedToUser:X};;;OW)(A;;0x{AllowedToUser:X};;;{identity.User!.Value})");
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private static void Restrict(IntPtr process)
    {
        const uint dacl = 4;
        byte[] wanted = Descriptor();
        if (!SetKernelObjectSecurity(process, dacl, wanted)) throw new Win32Exception();
        // Security products can intercept the call: only what Windows reports afterwards counts.
        var found = new byte[4096]; // ours takes about 120 bytes
        if (!GetKernelObjectSecurity(process, dacl, found, found.Length, out _)) throw new Win32Exception();
        if (AccessList(found) != AccessList(wanted)) throw new InvalidOperationException("The access list did not take effect.");
    }

    private static string AccessList(byte[] descriptor) => new RawSecurityDescriptor(descriptor, 0).GetSddlForm(AccessControlSections.Access);

    /// <summary>Same program, same command line, same window state. It cannot loop: the new process always has both variables.</summary>
    private static void StartAgain()
    {
        const uint useStdHandles = 0x100;
        GetStartupInfoW(out var startup);
        startup.Reserved = startup.Reserved2 = IntPtr.Zero;
        startup.Reserved2Size = 0;
        if ((startup.Flags & useStdHandles) != 0) // handles are not inherited
        {
            startup.Flags &= ~useStdHandles;
            startup.StdInput = startup.StdOutput = startup.StdError = IntPtr.Zero;
        }

        // CreateProcess may write into the command line, so it gets a copy.
        char[] commandLine = (Marshal.PtrToStringUni(GetCommandLineW()) + '\0').ToCharArray();
        var descriptor = GCHandle.Alloc(Descriptor(), GCHandleType.Pinned);
        try
        {
            Environment.SetEnvironmentVariable(DiagnosticsVariable, "0");
            Environment.SetEnvironmentVariable(StartedVariable, Gaps != ProtectionGap.None ? StartedIncomplete : Started);
            var security = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor.AddrOfPinnedObject() };
            if (!CreateProcessW(Environment.ProcessPath!, commandLine, ref security, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref startup, out var started))
                throw new Win32Exception();
            CloseHandle(started.Thread);
            CloseHandle(started.Process);
            AllowSetForegroundWindow(started.ProcessId); // its window opens in front, as if it had been started directly
        }
        finally { descriptor.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Size;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute;
        public uint Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern uint GetErrorMode();

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCommandLineW();

    [DllImport("kernel32.dll")]
    private static extern void GetStartupInfoW(out StartupInfo info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, [In, Out] char[] commandLine, ref SecurityAttributes process, IntPtr thread,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation started);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetKernelObjectSecurity(IntPtr handle, uint information, byte[] descriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetKernelObjectSecurity(IntPtr handle, uint information, byte[] descriptor, int length, out int needed);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
