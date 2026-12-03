using System.Runtime;
using System.Runtime.InteropServices;

namespace AgyClip.Native;

/// <summary>
/// Reclaims unused managed & native working-set pages (especially after fullscreen screenshot
/// capture or startup) using standard Windows SetProcessWorkingSetSize.
/// </summary>
public static class Win32MemoryHelper
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    public static void TrimWorkingSet(bool compactLargeObjectHeap = false)
    {
        try
        {
            if (compactLargeObjectHeap)
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            else
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            }

            SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
        }
        catch
        {
            // Best-effort OS memory trim
        }
    }
}
