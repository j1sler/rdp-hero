using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace RdpHero.Services;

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

    /// <summary>True when a step failed and the program runs with less protection.</summary>
    public static bool Incomplete { get; private set; }

    /// <summary>Call first in Main. True when a protected copy took over: this process then has to end.</summary>
    public static bool HandOver()
    {
        if (Debugger.IsAttached) return false; // it could not follow into the new process, and debugging would be off there
        // Also before starting the second process: this one holds a handle to it for a moment.
        if (!Try(() => Restrict(GetCurrentProcess()))) Incomplete = true;
        string? started = Environment.GetEnvironmentVariable(StartedVariable);
        if (started == StartedIncomplete) Incomplete = true;
        if (Environment.GetEnvironmentVariable(DiagnosticsVariable) != "0" || started is not (Started or StartedIncomplete))
        {
            if (Try(StartAgain)) return true;
            Incomplete = true;
        }
        // Windows' crash report cannot get into the protected process: it would hang there after a crash, with everything still in
        // memory. A report could also contain secrets.
        SetErrorMode(GetErrorMode() | NoCrashReport);
        // Read by now. Programs opened from here should not inherit them.
        Environment.SetEnvironmentVariable(DiagnosticsVariable, null);
        Environment.SetEnvironmentVariable(StartedVariable, null);
        return false;
    }

    private static bool Try(Action step)
    {
        try
        {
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
        if (!SetKernelObjectSecurity(process, dacl, Descriptor())) throw new Win32Exception();
    }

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
            Environment.SetEnvironmentVariable(StartedVariable, Incomplete ? StartedIncomplete : Started);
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

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
