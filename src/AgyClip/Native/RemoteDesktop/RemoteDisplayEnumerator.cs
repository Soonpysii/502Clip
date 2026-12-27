using System.Runtime.InteropServices;
using AgyClip.Models;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Enumerates physical Windows monitors with exact virtual-desktop pixel coordinates (supporting negative coordinates)
/// and per-monitor DPI scale factors.
/// </summary>
public static class RemoteDisplayEnumerator
{
    private const uint MONITORINFOF_PRIMARY = 0x00000001;
    private const int MDT_EFFECTIVE_DPI = 0;

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    public static List<RemoteDisplayInfo> EnumerateDisplays()
    {
        var list = new List<RemoteDisplayInfo>();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
            {
                var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfo(hMon, ref info))
                {
                    int w = Math.Max(1, info.rcMonitor.Right - info.rcMonitor.Left);
                    int h = Math.Max(1, info.rcMonitor.Bottom - info.rcMonitor.Top);
                    double dpiScale = 1.0;
                    try
                    {
                        if (GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX >= 72)
                            dpiScale = Math.Round(dpiX / 96.0, 2);
                    }
                    catch { }

                    list.Add(new RemoteDisplayInfo
                    {
                        DeviceName = string.IsNullOrWhiteSpace(info.szDevice) ? $"DISPLAY{list.Count + 1}" : info.szDevice.Trim(),
                        Left = info.rcMonitor.Left,
                        Top = info.rcMonitor.Top,
                        Width = w,
                        Height = h,
                        IsPrimary = (info.dwFlags & MONITORINFOF_PRIMARY) != 0,
                        DpiScale = dpiScale
                    });
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }

        if (list.Count == 0)
        {
            var primary = System.Windows.Forms.Screen.PrimaryScreen;
            list.Add(new RemoteDisplayInfo
            {
                Index = 0,
                DeviceName = primary?.DeviceName ?? "DISPLAY1",
                Left = primary?.Bounds.Left ?? 0,
                Top = primary?.Bounds.Top ?? 0,
                Width = Math.Max(1, primary?.Bounds.Width ?? 1920),
                Height = Math.Max(1, primary?.Bounds.Height ?? 1080),
                IsPrimary = true,
                DpiScale = 1.0
            });
        }

        // Canonical order: Primary first, then left-to-right, top-to-bottom
        list.Sort((a, b) =>
        {
            if (a.IsPrimary != b.IsPrimary) return a.IsPrimary ? -1 : 1;
            int cmpX = a.Left.CompareTo(b.Left);
            return cmpX != 0 ? cmpX : a.Top.CompareTo(b.Top);
        });

        for (int i = 0; i < list.Count; i++)
            list[i].Index = i;

        return list;
    }
}
