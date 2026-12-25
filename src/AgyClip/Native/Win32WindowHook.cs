using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AgyClip.Models;

namespace AgyClip.Native;

public static class Win32WindowHook
{
    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    public const int OBJID_WINDOW = 0;
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint GA_ROOT = 2;
    private const uint GA_ROOTOWNER = 3;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private static readonly ConcurrentDictionary<string, byte[]?> IconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> DisplayNameCache = new(StringComparer.OrdinalIgnoreCase);

    public delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Win32WindowStyles.POINT point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hwndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static readonly HashSet<string> IgnoredShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "Windows.UI.Core.CoreWindow",
        "TaskListThumbnailWnd",
        "MultitaskingViewFrame",
        "XamlExplorerHostIslandWindow"
    };

    public static string GetWindowClassName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return string.Empty;
        var sb = new StringBuilder(128);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : string.Empty;
    }

    public static bool IsIgnoredSystemShellWindow(IntPtr hwnd)
    {
        var cls = GetWindowClassName(hwnd);
        return !string.IsNullOrEmpty(cls) && IgnoredShellClasses.Contains(cls);
    }

    public static IntPtr GetRootWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        var root = GetAncestor(hwnd, GA_ROOT);
        return root != IntPtr.Zero ? root : hwnd;
    }

    public static IntPtr GetRootOwnerWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        var rootOwner = GetAncestor(hwnd, GA_ROOTOWNER);
        return rootOwner != IntPtr.Zero ? rootOwner : GetRootWindow(hwnd);
    }

    public static IntPtr GetWindowFromPoint(int x, int y) =>
        WindowFromPoint(new Win32WindowStyles.POINT { X = x, Y = y });

    public static bool IsWindowFullScreenOrMaximized(IntPtr hwnd)
    {
        var root = GetRootWindow(hwnd);
        if (root == IntPtr.Zero || IsIgnoredSystemShellWindow(root))
            return false;

        if (IsIconic(root))
            return false;

        if (IsZoomed(root))
            return true;

        if (!GetWindowRect(root, out var winRect))
            return false;

        var hMon = MonitorFromWindow(root, MONITOR_DEFAULTTONEAREST);
        if (hMon == IntPtr.Zero)
            return false;

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hMon, ref mi))
            return false;

        return EvaluateFullScreenOrMaximized(
            isZoomed: false,
            isIconic: false,
            ToRectangle(winRect),
            ToRectangle(mi.rcMonitor),
            ToRectangle(mi.rcWork));
    }

    public static bool EvaluateFullScreenOrMaximized(
        bool isZoomed,
        bool isIconic,
        Rectangle windowRect,
        Rectangle monitorRect,
        Rectangle workRect)
    {
        if (isIconic) return false;
        if (isZoomed) return true;
        if (windowRect.Width <= 0 || windowRect.Height <= 0) return false;

        // True / borderless fullscreen covering full monitor bounds
        const int fullTol = 4;
        if (monitorRect.Width > 0 && monitorRect.Height > 0 &&
            windowRect.Left <= monitorRect.Left + fullTol &&
            windowRect.Top <= monitorRect.Top + fullTol &&
            windowRect.Right >= monitorRect.Right - fullTol &&
            windowRect.Bottom >= monitorRect.Bottom - fullTol)
        {
            return true;
        }

        // Pseudo-maximized custom-chrome apps covering monitor work area
        const int workTol = 6;
        if (workRect.Width > 0 && workRect.Height > 0 &&
            windowRect.Left <= workRect.Left + workTol &&
            windowRect.Top <= workRect.Top + workTol &&
            windowRect.Right >= workRect.Right - workTol &&
            windowRect.Bottom >= workRect.Bottom - workTol)
        {
            return true;
        }

        return false;
    }

    private static Rectangle ToRectangle(RECT r) => Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);

    public static AppProfile? ResolveAppFromWindow(IntPtr hwnd, int ownProcessId)
    {
        if (hwnd == IntPtr.Zero)
            return null;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)ownProcessId)
            return null;

        var exePath = QueryProcessPath(pid);
        if (string.IsNullOrEmpty(exePath))
            return null;

        var exeName = Path.GetFileName(exePath);

        // Unwrap UWP apps hosted inside ApplicationFrameHost.exe
        if (string.Equals(exeName, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            uint realPid = FindUwpChildProcessId(hwnd, pid);
            if (realPid != 0 && realPid != pid)
            {
                var realPath = QueryProcessPath(realPid);
                if (!string.IsNullOrEmpty(realPath))
                {
                    exePath = realPath;
                    exeName = Path.GetFileName(realPath);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(exeName))
            return null;

        var appKey = exeName.ToLowerInvariant();
        var displayName = ResolveFriendlyDisplayName(exePath, exeName);
        var iconPng = ExtractIconPngCached(exePath);

        return new AppProfile
        {
            AppKey = appKey,
            DisplayName = displayName,
            ExePath = exePath,
            IconPng = iconPng,
            ProfileKey = appKey,
            LastSeenAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
    }

    private static uint FindUwpChildProcessId(IntPtr parentHwnd, uint hostPid)
    {
        uint foundPid = 0;
        EnumChildWindows(parentHwnd, (childHwnd, _) =>
        {
            GetWindowThreadProcessId(childHwnd, out uint childPid);
            if (childPid != 0 && childPid != hostPid)
            {
                foundPid = childPid;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return foundPid;
    }

    private static string? QueryProcessPath(uint pid)
    {
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero)
            return null;

        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            if (QueryFullProcessImageName(hProc, 0, sb, ref size) && size > 0)
            {
                return sb.ToString(0, (int)size);
            }
            return null;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static string ResolveFriendlyDisplayName(string exePath, string fallbackExeName)
    {
        return DisplayNameCache.GetOrAdd(exePath, path =>
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                if (!string.IsNullOrWhiteSpace(info.FileDescription))
                    return info.FileDescription.Trim();
                if (!string.IsNullOrWhiteSpace(info.ProductName))
                    return info.ProductName.Trim();
            }
            catch
            {
                // Ignore metadata read errors
            }

            return Path.GetFileNameWithoutExtension(fallbackExeName);
        });
    }

    private static byte[]? ExtractIconPngCached(string exePath)
    {
        return IconCache.GetOrAdd(exePath, path =>
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var icon = Icon.ExtractAssociatedIcon(path);
                if (icon is null) return null;
                using var bmp = icon.ToBitmap();
                using var ms = new MemoryStream();
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
            catch
            {
                return null;
            }
        });
    }
}
