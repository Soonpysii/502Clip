using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Per-session SYSTEM elevation helper process (`502Clip.exe --elevation-helper --session N --parent-pid P`).
/// Runs with zero WPF/SQLite initialization, authenticates incoming Named Pipe clients strictly by session ID
/// and canonical executable path, switches its worker thread to the active input desktop (Default or Winlogon),
/// and serves input injection / cursor probing / UAC frame capture over an ACL-restricted Named Pipe.
/// </summary>
public static class ElevationHelperHost
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int MaxServerInstances = 4;

    private sealed class HelperCaptureState : IDisposable
    {
        public DxgiDesktopDuplicator? Dxgi;
        public int Left;
        public int Top;
        public int Width;
        public int Height;
        public string? DesktopName;
        public byte[]? DxgiBaseBuf;
        public byte[]? OutputBuf;
        public bool HasValidDxgiBase;
        public long NextDxgiCreateAttemptMs;
        public int TransientAccessLostCount;
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public readonly List<Rectangle> DirtyRects = new(64);

        public void ResetDxgi(bool clearBase)
        {
            try { Dxgi?.Dispose(); } catch { }
            Dxgi = null;
            if (clearBase)
                HasValidDxgiBase = false;
        }

        public void Dispose() => ResetDxgi(clearBase: true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    public static bool IsAllowedClientPath(string selfExePath, string clientExePath)
    {
        if (string.IsNullOrWhiteSpace(selfExePath) || string.IsNullOrWhiteSpace(clientExePath))
            return false;
        try
        {
            string a = Path.GetFullPath(selfExePath.Trim());
            string b = Path.GetFullPath(clientExePath.Trim());
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static int Run(string[] args)
    {
        TryEnablePerMonitorDpiV2();

        uint sessionId = ParseSessionArg(args);
        int parentPid = ParseIntArg(args, "--parent-pid", 0);
        string selfPath = Net48Compat.CurrentProcessPath ?? string.Empty;
        uint selfPid = unchecked((uint)Process.GetCurrentProcess().Id);
        string pipeName = ElevationHelperProtocol.GetPipeNameForSession(sessionId);

        using var cts = new CancellationTokenSource();
        if (parentPid > 0)
        {
            var watchdog = new Thread(() => WatchParentProcess(parentPid, cts))
            {
                IsBackground = true,
                Name = "502Clip-ElevParentWatch"
            };
            watchdog.Start();
        }

        var pipeSecurity = BuildPipeSecurity(sessionId);

        while (!cts.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    MaxServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    64 * 1024,
                    64 * 1024,
                    pipeSecurity);

                var waitTask = server.WaitForConnectionAsync(cts.Token);
                waitTask.GetAwaiter().GetResult();

                if (!VerifyConnectedClient(server, sessionId, selfPid, selfPath))
                {
                    try { server.Dispose(); } catch { }
                    continue;
                }

                // Dedicated non-UI worker thread per client so input/KVM pipe NEVER blocks behind
                // 20 MB Winlogon DXGI/GDI frame capture or desktop-switch DWM transitions.
                var connectedPipe = server;
                server = null;
                var worker = new Thread(() =>
                {
                    string? currentDesktop = null;
                    using var captureState = new HelperCaptureState();
                    try
                    {
                        using (connectedPipe)
                        {
                            ServeStream(connectedPipe, (op, r, w) =>
                                ExecuteCommand(op, r, w, ref currentDesktop, captureState, cts),
                                cts.Token);
                        }
                    }
                    catch { }
                })
                {
                    IsBackground = true,
                    Name = "502Clip-ElevPipeWorker"
                };
                worker.SetApartmentState(ApartmentState.MTA);
                worker.Start();
            }
            catch (OperationCanceledException)
            {
                try { server?.Dispose(); } catch { }
                break;
            }
            catch
            {
                try { server?.Dispose(); } catch { }
                if (cts.IsCancellationRequested)
                    break;
                Thread.Sleep(150);
            }
        }

        return 0;
    }

    /// <summary>
    /// Runs the framed binary command loop over any bidirectional stream (Named Pipe or loopback test stream).
    /// </summary>
    public static void ServeStream(
        Stream stream,
        Func<ElevationOpCode, BinaryReader, BinaryWriter, bool> handler,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[]? req = ElevationHelperProtocol.TryReadMessage(stream);
            if (req is null || req.Length == 0)
                break;

            using var reader = ElevationHelperProtocol.CreateReader(req, req.Length);
            var op = (ElevationOpCode)reader.ReadByte();
            bool keepAlive;
            byte[] respBytes;

            using (var ms = new MemoryStream(64))
            using (var writer = ElevationHelperProtocol.CreateWriter(ms))
            {
                keepAlive = handler(op, reader, writer);
                writer.Flush();
                respBytes = ms.ToArray();
            }

            ElevationHelperProtocol.WriteMessage(stream, respBytes);
            if (!keepAlive)
                break;
        }
    }

    private static bool ExecuteCommand(
        ElevationOpCode op,
        BinaryReader r,
        BinaryWriter w,
        ref string? currentDesktop,
        HelperCaptureState captureState,
        CancellationTokenSource cts)
    {
        // Release desktop-bound D3D11/DXGI resources BEFORE SetThreadDesktop switches between Default and Winlogon.
        if (captureState.Dxgi is not null &&
            Win32DesktopElevation.TryPeekActiveInputDesktop(out string? activeDesk, out _) &&
            !string.IsNullOrEmpty(activeDesk) &&
            !string.Equals(activeDesk, currentDesktop, StringComparison.OrdinalIgnoreCase))
        {
            captureState.ResetDxgi(clearBase: true);
        }

        Win32DesktopElevation.TrySwitchThreadToActiveInputDesktop(ref currentDesktop, out bool isSecure, out bool desktopSwitched);
        if (desktopSwitched)
            captureState.ResetDxgi(clearBase: true);
        bool isElevated = !isSecure && Win32DesktopElevation.IsForegroundWindowElevated(isSelfElevated: false);

        switch (op)
        {
            case ElevationOpCode.Ping:
                w.Write(true);
                w.Write(isSecure);
                w.Write(isElevated);
                return true;

            case ElevationOpCode.InjectMouse:
            {
                int dx = r.ReadInt32();
                int dy = r.ReadInt32();
                uint data = r.ReadUInt32();
                uint flags = r.ReadUInt32();
                var inp = new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags, dwExtraInfo = Win32RemoteInputInjector.RemoteInjectedInputTag } }
                };
                uint sent = SendInput(1, new[] { inp }, Marshal.SizeOf<INPUT>());
                w.Write(sent == 1);
                return true;
            }

            case ElevationOpCode.InjectMouseRelative:
            {
                int dx = r.ReadInt32();
                int dy = r.ReadInt32();
                bool ok = true;
                if (dx != 0 || dy != 0)
                {
                    var inp = new INPUT
                    {
                        type = INPUT_MOUSE,
                        u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = MOUSEEVENTF_MOVE, dwExtraInfo = Win32RemoteInputInjector.RemoteInjectedInputTag } }
                    };
                    ok = SendInput(1, new[] { inp }, Marshal.SizeOf<INPUT>()) == 1;
                }
                bool curOk = GetCursorPos(out var pt);
                w.Write(ok);
                w.Write(curOk);
                w.Write(curOk ? pt.X : 0);
                w.Write(curOk ? pt.Y : 0);
                w.Write(isSecure);
                return true;
            }

            case ElevationOpCode.InjectKey:
            {
                ushort vk = r.ReadUInt16();
                ushort scan = r.ReadUInt16();
                uint flags = r.ReadUInt32();
                var inp = new INPUT
                {
                    type = INPUT_KEYBOARD,
                    u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } }
                };
                uint sent = SendInput(1, new[] { inp }, Marshal.SizeOf<INPUT>());
                w.Write(sent == 1);
                return true;
            }

            case ElevationOpCode.InjectInputBatch:
            {
                int count = r.ReadInt32();
                if (count < 0 || count > ElevationHelperProtocol.MaxBatchInputs)
                {
                    w.Write(false);
                    return true;
                }
                var arr = new INPUT[count];
                for (int i = 0; i < count; i++)
                {
                    var e = ElevationHelperProtocol.ReadInputEntry(r);
                    arr[i] = e.Type == INPUT_MOUSE
                        ? new INPUT
                        {
                            type = INPUT_MOUSE,
                            u = new InputUnion { mi = new MOUSEINPUT { dx = e.Dx, dy = e.Dy, mouseData = e.MouseData, dwFlags = e.Flags, dwExtraInfo = Win32RemoteInputInjector.RemoteInjectedInputTag } }
                        }
                        : new INPUT
                        {
                            type = INPUT_KEYBOARD,
                            u = new InputUnion { ki = new KEYBDINPUT { wVk = e.Vk, wScan = e.Scan, dwFlags = e.Flags } }
                        };
                }
                uint sent = count == 0 ? 0 : SendInput((uint)count, arr, Marshal.SizeOf<INPUT>());
                w.Write(count == 0 || sent > 0);
                return true;
            }

            case ElevationOpCode.QueryCursorAndDesktop:
            {
                bool curOk = GetCursorPos(out var pt);
                w.Write(true);
                w.Write(curOk);
                w.Write(curOk ? pt.X : 0);
                w.Write(curOk ? pt.Y : 0);
                w.Write(isSecure);
                w.Write(isElevated);
                return true;
            }

            case ElevationOpCode.CaptureDesktopFrame:
            {
                int left = r.ReadInt32();
                int top = r.ReadInt32();
                int width = r.ReadInt32();
                int height = r.ReadInt32();
                bool drawCursor = r.ReadBoolean();
                long neededLong = (long)width * 4L * height;
                if (width <= 0 || height <= 0 || neededLong <= 0 || neededLong > ElevationHelperProtocol.MaxFrameBytes - 16)
                {
                    w.Write(false);
                    return true;
                }

                int needed = (int)neededLong;
                if (captureState.OutputBuf is null || captureState.OutputBuf.Length != needed)
                    captureState.OutputBuf = new byte[needed];

                bool ok = CaptureBestActiveDesktopFrame(captureState, currentDesktop, left, top, width, height, needed, drawCursor);
                w.Write(ok);
                if (ok)
                {
                    w.Write(needed);
                    w.Write(captureState.OutputBuf, 0, needed);
                }
                return true;
            }

            case ElevationOpCode.Shutdown:
                w.Write(true);
                cts.Cancel();
                return false;

            default:
                w.Write(false);
                return true;
        }
    }

    /// <summary>
    /// Captures the active input desktop (Winlogon Lock/Login/LogonUI, Ctrl+Alt+Del SAS, UAC, Screen-saver, or Default)
    /// using Tier-1 DXGI Desktop Duplication inside this SYSTEM worker thread so DirectComposition / XAML LogonUI
    /// (username, PIN/password box, Windows Hello) is captured faithfully, with automatic CAPTUREBLT GDI fallback.
    /// </summary>
    private static bool CaptureBestActiveDesktopFrame(
        HelperCaptureState state,
        string? desktopName,
        int left,
        int top,
        int width,
        int height,
        int neededBytes,
        bool drawCursor)
    {
        bool boundsChanged = state.Left != left || state.Top != top || state.Width != width || state.Height != height ||
                             !string.Equals(state.DesktopName, desktopName, StringComparison.OrdinalIgnoreCase);
        if (boundsChanged)
        {
            state.ResetDxgi(clearBase: true);
            state.Left = left;
            state.Top = top;
            state.Width = width;
            state.Height = height;
            state.DesktopName = desktopName;
            state.NextDxgiCreateAttemptMs = 0;
            state.TransientAccessLostCount = 0;
        }

        if (state.DxgiBaseBuf is null || state.DxgiBaseBuf.Length != neededBytes)
        {
            state.DxgiBaseBuf = new byte[neededBytes];
            state.HasValidDxgiBase = false;
        }

        // Tier-1: DXGI Desktop Duplication on the active desktop (sees DirectComposition LogonUI & UAC!).
        // Never permanently give up on DXGI: retry on a short time-based backoff so Lock->Login / monitor-wake
        // DWM transitions always recover cleanly instead of getting stuck on wallpaper-only GDI.
        long nowMs = state.Clock.ElapsedMilliseconds;
        if (state.Dxgi is null && nowMs >= state.NextDxgiCreateAttemptMs)
        {
            var disp = new RemoteDisplayInfo
            {
                Left = left,
                Top = top,
                Width = width,
                Height = height,
                IsPrimary = left == 0 && top == 0
            };
            state.Dxgi = DxgiDesktopDuplicator.TryCreate(disp);
            state.NextDxgiCreateAttemptMs = state.Dxgi is null ? nowMs + 350 : 0;
        }

        if (state.Dxgi is not null)
        {
            state.DirtyRects.Clear();
            int dxgiTimeoutMs = state.HasValidDxgiBase ? 20 : 120;
            var status = state.Dxgi.TryCaptureFrame(dxgiTimeoutMs, state.DxgiBaseBuf, state.DirtyRects, out _);
            if (status == CaptureFrameStatus.Updated)
            {
                state.HasValidDxgiBase = true;
                state.TransientAccessLostCount = 0;
                Buffer.BlockCopy(state.DxgiBaseBuf, 0, state.OutputBuf!, 0, neededBytes);
                if (drawCursor)
                    Win32DesktopElevation.CompositeCursorOntoBgra(state.OutputBuf!, left, top, width, height);
                return true;
            }
            if (status == CaptureFrameStatus.NoChange && state.HasValidDxgiBase)
            {
                // Static Login/UAC screen: keep crisp DXGI framebuffer + refresh live cursor without trails!
                Buffer.BlockCopy(state.DxgiBaseBuf, 0, state.OutputBuf!, 0, neededBytes);
                if (drawCursor)
                    Win32DesktopElevation.CompositeCursorOntoBgra(state.OutputBuf!, left, top, width, height);
                return true;
            }
            if (status is CaptureFrameStatus.AccessLost or CaptureFrameStatus.FatalError)
            {
                state.ResetDxgi(clearBase: false);
                state.NextDxgiCreateAttemptMs = nowMs + 80;
                state.TransientAccessLostCount++;
                // Hold crisp DXGI frame briefly across DWM Lock->Login transition glitches instead of flashing wallpaper-only GDI
                if (state.HasValidDxgiBase && state.TransientAccessLostCount <= 8)
                {
                    Buffer.BlockCopy(state.DxgiBaseBuf, 0, state.OutputBuf!, 0, neededBytes);
                    if (drawCursor)
                        Win32DesktopElevation.CompositeCursorOntoBgra(state.OutputBuf!, left, top, width, height);
                    return true;
                }
            }
        }

        // Tier-2: GDI BitBlt (SRCCOPY | CAPTUREBLT) fallback when DXGI is unavailable
        return Win32DesktopElevation.CaptureActiveDesktopBgra(left, top, width, height, state.OutputBuf!, drawCursor);
    }

    private static PipeSecurity BuildPipeSecurity(uint sessionId)
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        SecurityIdentifier? userSid = TryGetSessionUserSid(sessionId);
        ps.AddAccessRule(new PipeAccessRule(
            userSid ?? new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        return ps;
    }

    private static SecurityIdentifier? TryGetSessionUserSid(uint sessionId)
    {
        IntPtr hToken = IntPtr.Zero;
        try
        {
            if (WTSQueryUserToken(sessionId, out hToken) && hToken != IntPtr.Zero)
            {
                using var id = new WindowsIdentity(hToken);
                return id.User;
            }
        }
        catch { }
        finally
        {
            if (hToken != IntPtr.Zero)
                CloseHandle(hToken);
        }
        return null;
    }

    private static bool VerifyConnectedClient(NamedPipeServerStream server, uint expectedSessionId, uint selfPid, string selfPath)
    {
        try
        {
            IntPtr handle = server.SafePipeHandle.DangerousGetHandle();
            if (!GetNamedPipeClientProcessId(handle, out uint clientPid) || clientPid == 0)
                return false;
            if (clientPid == selfPid)
                return true;
            if (!ProcessIdToSessionId(clientPid, out uint clientSession) || clientSession != expectedSessionId)
                return false;

            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, clientPid);
            if (hProc == IntPtr.Zero)
                return false;
            try
            {
                var sb = new StringBuilder(1024);
                uint size = (uint)sb.Capacity;
                if (!QueryFullProcessImageNameW(hProc, 0, sb, ref size))
                    return false;
                return IsAllowedClientPath(selfPath, sb.ToString());
            }
            finally
            {
                CloseHandle(hProc);
            }
        }
        catch
        {
            return false;
        }
    }

    private static void WatchParentProcess(int parentPid, CancellationTokenSource cts)
    {
        try
        {
            using var proc = Process.GetProcessById(parentPid);
            while (!cts.IsCancellationRequested && !proc.WaitForExit(1000)) { }
        }
        catch { }
        finally
        {
            cts.Cancel();
        }
    }

    private static uint ParseSessionArg(string[] args)
    {
        int parsed = ParseIntArg(args, "--session", -1);
        if (parsed >= 0)
            return unchecked((uint)parsed);
        ProcessIdToSessionId(unchecked((uint)Process.GetCurrentProcess().Id), out uint sid);
        return sid;
    }

    private static int ParseIntArg(string[] args, string key, int defaultValue)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out int value))
            {
                return value;
            }
        }
        return defaultValue;
    }

    private static void TryEnablePerMonitorDpiV2()
    {
        try
        {
            if (SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                return;
        }
        catch { }
        try { SetProcessDPIAware(); } catch { }
    }
}
