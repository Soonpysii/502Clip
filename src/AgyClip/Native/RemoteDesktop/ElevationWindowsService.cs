using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using AgyClip.Services;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Lightweight NT AUTHORITY\SYSTEM Windows Service (`502ClipService`).
/// Supervises the active console session's `--elevation-helper` process so 502Clip can capture
/// and inject into UAC Secure Desktop (`Winlogon`) and elevated administrator windows seamlessly.
/// </summary>
public sealed class ElevationWindowsService : ServiceBase
{
    private const uint INVALID_SESSION_ID = 0xFFFFFFFF;
    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_ADJUST_DEFAULT = 0x0080;
    private const uint TOKEN_ADJUST_SESSIONID = 0x0100;
    private const uint TOKEN_ALL_ACCESS_NEEDED = TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID;

    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int TokenSessionId = 12;
    private const int TokenUIAccess = 26;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken,
        uint dwDesiredAccess,
        IntPtr lpTokenAttributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr phNewToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        ref uint tokenInformation,
        uint tokenInformationLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUserW(
        IntPtr hToken,
        string? lpApplicationName,
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private readonly AutoResetEvent _wakeEvent = new(false);
    private volatile bool _stopping;
    private Thread? _supervisorThread;
    private IntPtr _helperProcessHandle;
    private uint _helperSessionId = INVALID_SESSION_ID;

    public ElevationWindowsService()
    {
        ServiceName = ElevationServiceInstaller.ServiceName;
        CanHandleSessionChangeEvent = true;
        CanShutdown = true;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        _stopping = false;
        _supervisorThread = new Thread(SupervisorLoop)
        {
            IsBackground = true,
            Name = "502Clip-ElevServiceSupervisor"
        };
        _supervisorThread.Start();
    }

    protected override void OnSessionChange(SessionChangeDescription changeDescription)
    {
        _wakeEvent.Set();
    }

    protected override void OnStop() => StopSupervisor();

    protected override void OnShutdown() => StopSupervisor();

    private void StopSupervisor()
    {
        _stopping = true;
        _wakeEvent.Set();
        try { _supervisorThread?.Join(3000); } catch { }
        TerminateActiveHelper();
    }

    private void SupervisorLoop()
    {
        int selfPid = Process.GetCurrentProcess().Id;
        string exePath = Net48Compat.CurrentProcessPath ?? string.Empty;

        while (!_stopping)
        {
            uint activeSession = WTSGetActiveConsoleSessionId();
            if (activeSession == 0 || activeSession == INVALID_SESSION_ID)
            {
                TerminateActiveHelper();
            }
            else
            {
                bool helperAlive = IsActiveHelperAlive();
                if (!helperAlive || _helperSessionId != activeSession)
                {
                    TerminateActiveHelper();
                    if (!string.IsNullOrWhiteSpace(exePath))
                        SpawnHelperInSession(exePath, activeSession, selfPid);
                }
            }

            _wakeEvent.WaitOne(1500);
        }

        TerminateActiveHelper();
    }

    private bool IsActiveHelperAlive()
    {
        if (_helperProcessHandle == IntPtr.Zero)
            return false;
        const uint WAIT_TIMEOUT = 258;
        return WaitForSingleObject(_helperProcessHandle, 0) == WAIT_TIMEOUT;
    }

    private void SpawnHelperInSession(string exePath, uint sessionId, int parentPid)
    {
        IntPtr selfToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ALL_ACCESS_NEEDED, out selfToken))
                return;
            if (!DuplicateTokenEx(selfToken, TOKEN_ALL_ACCESS_NEEDED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
                return;

            uint sid = sessionId;
            if (!SetTokenInformation(primaryToken, TokenSessionId, ref sid, sizeof(uint)))
                return;

            // Best-effort UIAccess token flag (may be rejected on some configurations; SYSTEM token still bypasses UIPI).
            uint uiAccess = 1;
            _ = SetTokenInformation(primaryToken, TokenUIAccess, ref uiAccess, sizeof(uint));

            var si = new STARTUPINFOW
            {
                cb = Marshal.SizeOf<STARTUPINFOW>(),
                lpDesktop = @"winsta0\default"
            };
            string cmdLine = $"\"{exePath}\" --elevation-helper --session {sessionId} --parent-pid {parentPid}";
            string? workDir = System.IO.Path.GetDirectoryName(exePath);

            if (CreateProcessAsUserW(
                primaryToken,
                exePath,
                cmdLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
                IntPtr.Zero,
                workDir,
                ref si,
                out var pi))
            {
                if (pi.hThread != IntPtr.Zero)
                    CloseHandle(pi.hThread);
                _helperProcessHandle = pi.hProcess;
                _helperSessionId = sessionId;
            }
        }
        catch { }
        finally
        {
            if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
            if (selfToken != IntPtr.Zero) CloseHandle(selfToken);
        }
    }

    private void TerminateActiveHelper()
    {
        IntPtr h = _helperProcessHandle;
        _helperProcessHandle = IntPtr.Zero;
        _helperSessionId = INVALID_SESSION_ID;
        if (h == IntPtr.Zero)
            return;

        try
        {
            TerminateProcess(h, 0);
            WaitForSingleObject(h, 1500);
        }
        catch { }
        finally
        {
            CloseHandle(h);
        }
    }
}
