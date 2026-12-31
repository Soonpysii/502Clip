using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using AgyClip.Services;
using Microsoft.Win32;

namespace AgyClip.Native.RemoteDesktop;

public enum ElevationServiceStatus
{
    NotInstalled = 0,
    Stopped = 1,
    Running = 2
}

/// <summary>
/// Manages installation, startup, querying, and removal of the `502ClipService` Windows Service
/// directly through Win32 SCM APIs (zero `sc.exe` shell-out fragility).
/// </summary>
public static class ElevationServiceInstaller
{
    public const string ServiceName = "502ClipService";
    private const string ServiceRegistryKey = @"SYSTEM\CurrentControlSet\Services\" + ServiceName;
    private const string DisplayName = "502Clip Elevation Service";
    private const string Description = "Enables UAC Secure Desktop and elevated window interaction for 502Clip LAN Remote Desktop and Cross-Screen KVM.";

    private const uint SC_MANAGER_ALL_ACCESS = 0xF003F;
    private const uint SERVICE_ALL_ACCESS = 0xF01FF;
    private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const uint SERVICE_AUTO_START = 0x00000002;
    private const uint SERVICE_ERROR_NORMAL = 0x00000001;
    private const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
    private const int SERVICE_CONFIG_DESCRIPTION = 1;
    private const int SERVICE_CONFIG_FAILURE_ACTIONS = 2;
    private const int SC_ACTION_RESTART = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_DESCRIPTION
    {
        public string lpDescription;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SC_ACTION
    {
        public int Type;
        public uint Delay;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_FAILURE_ACTIONS
    {
        public uint dwResetPeriod;
        public string? lpRebootMsg;
        public string? lpCommand;
        public int cActions;
        public IntPtr lpsaActions;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint dwAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateServiceW(
        IntPtr hSCManager,
        string lpServiceName,
        string lpDisplayName,
        uint dwDesiredAccess,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string lpBinaryPathName,
        string? lpLoadOrderGroup,
        IntPtr lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(
        IntPtr hService,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string? lpBinaryPathName,
        string? lpLoadOrderGroup,
        IntPtr lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword,
        string? lpDisplayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2W(IntPtr hService, int dwInfoLevel, IntPtr lpInfo);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(IntPtr hService, int dwNumServiceArgs, string[]? lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(IntPtr hService);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    public static ElevationServiceStatus GetStatus()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            return sc.Status switch
            {
                ServiceControllerStatus.Running or ServiceControllerStatus.StartPending => ElevationServiceStatus.Running,
                _ => ElevationServiceStatus.Stopped
            };
        }
        catch
        {
            return ElevationServiceStatus.NotInstalled;
        }
    }

    public static string? ParseExecutablePathFromImagePath(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return null;

        string trimmed = imagePath!.Trim();
        if (trimmed[0] == '"')
        {
            int endQuote = trimmed.IndexOf('"', 1);
            return endQuote > 1 ? trimmed.Substring(1, endQuote - 1).Trim() : null;
        }

        int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
        {
            int endIdx = exeIdx + 4;
            if (endIdx == trimmed.Length || char.IsWhiteSpace(trimmed[endIdx]))
                return trimmed.Substring(0, endIdx).Trim();
        }

        int spaceIdx = trimmed.IndexOfAny(new[] { ' ', '\t' });
        return spaceIdx > 0 ? trimmed.Substring(0, spaceIdx).Trim() : trimmed;
    }

    public static string? TryGetRegisteredExecutablePath()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ServiceRegistryKey, writable: false);
            return ParseExecutablePathFromImagePath(key?.GetValue("ImagePath") as string);
        }
        catch
        {
            return null;
        }
    }

    public static bool IsRunningForExecutable(string? exePath)
    {
        if (GetStatus() != ElevationServiceStatus.Running)
            return false;
        if (string.IsNullOrWhiteSpace(exePath))
            return true;

        string? registered = TryGetRegisteredExecutablePath();
        if (string.IsNullOrWhiteSpace(registered))
            return true;

        return ElevationHelperHost.IsAllowedClientPath(registered!, exePath!);
    }

    public static bool InstallAndStart(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return false;

        string fullExe = Path.GetFullPath(exePath);
        string binPath = $"\"{fullExe}\" --service";

        IntPtr hScm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (hScm == IntPtr.Zero)
            return false;

        IntPtr hSvc = IntPtr.Zero;
        try
        {
            hSvc = OpenServiceW(hScm, ServiceName, SERVICE_ALL_ACCESS);
            if (hSvc == IntPtr.Zero)
            {
                hSvc = CreateServiceW(
                    hScm,
                    ServiceName,
                    DisplayName,
                    SERVICE_ALL_ACCESS,
                    SERVICE_WIN32_OWN_PROCESS,
                    SERVICE_AUTO_START,
                    SERVICE_ERROR_NORMAL,
                    binPath,
                    null,
                    IntPtr.Zero,
                    null,
                    "LocalSystem",
                    null);
                if (hSvc == IntPtr.Zero)
                    return false;
            }
            else
            {
                try
                {
                    using var oldSc = new ServiceController(ServiceName);
                    if (oldSc.Status != ServiceControllerStatus.Stopped)
                    {
                        if (oldSc.Status != ServiceControllerStatus.StopPending)
                            oldSc.Stop();
                        oldSc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(8));
                        Thread.Sleep(200);
                    }
                }
                catch { }

                if (!ChangeServiceConfigW(
                    hSvc,
                    SERVICE_WIN32_OWN_PROCESS,
                    SERVICE_AUTO_START,
                    SERVICE_NO_CHANGE,
                    binPath,
                    null,
                    IntPtr.Zero,
                    null,
                    "LocalSystem",
                    null,
                    DisplayName))
                {
                    return false;
                }
            }

            ConfigureDescriptionAndRecovery(hSvc);

            using var sc = new ServiceController(ServiceName);
            if (sc.Status != ServiceControllerStatus.Running && sc.Status != ServiceControllerStatus.StartPending)
            {
                _ = StartServiceW(hSvc, 0, null);
            }

            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(8));
            sc.Refresh();
            return sc.Status == ServiceControllerStatus.Running;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hSvc != IntPtr.Zero) CloseServiceHandle(hSvc);
            CloseServiceHandle(hScm);
        }
    }

    public static bool UninstallAndStop()
    {
        IntPtr hScm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (hScm == IntPtr.Zero)
            return false;

        IntPtr hSvc = IntPtr.Zero;
        try
        {
            hSvc = OpenServiceW(hScm, ServiceName, SERVICE_ALL_ACCESS);
            if (hSvc == IntPtr.Zero)
                return true;

            try
            {
                using var sc = new ServiceController(ServiceName);
                if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending)
                    sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(8));
                Thread.Sleep(200);
            }
            catch { }

            return DeleteService(hSvc);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hSvc != IntPtr.Zero) CloseServiceHandle(hSvc);
            CloseServiceHandle(hScm);
        }
    }

    public static Task<bool> RunElevatedInstallOrUninstallAsync(bool install)
    {
        return Task.Run(() =>
        {
            try
            {
                string exe = Net48Compat.CurrentProcessPath ?? string.Empty;
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                    return false;

                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = install ? "--install-service" : "--uninstall-service",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using var proc = Process.Start(psi);
                if (proc is null)
                    return false;
                if (!proc.WaitForExit(20_000))
                    return false;
                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        });
    }

    private static void ConfigureDescriptionAndRecovery(IntPtr hSvc)
    {
        IntPtr descPtr = IntPtr.Zero;
        IntPtr actionsPtr = IntPtr.Zero;
        IntPtr failPtr = IntPtr.Zero;
        try
        {
            var desc = new SERVICE_DESCRIPTION { lpDescription = Description };
            descPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_DESCRIPTION>());
            Marshal.StructureToPtr(desc, descPtr, false);
            _ = ChangeServiceConfig2W(hSvc, SERVICE_CONFIG_DESCRIPTION, descPtr);

            var actions = new[]
            {
                new SC_ACTION { Type = SC_ACTION_RESTART, Delay = 3000 },
                new SC_ACTION { Type = SC_ACTION_RESTART, Delay = 5000 }
            };
            int actionSize = Marshal.SizeOf<SC_ACTION>();
            actionsPtr = Marshal.AllocHGlobal(actionSize * actions.Length);
            for (int i = 0; i < actions.Length; i++)
                Marshal.StructureToPtr(actions[i], IntPtr.Add(actionsPtr, i * actionSize), false);

            var fail = new SERVICE_FAILURE_ACTIONS
            {
                dwResetPeriod = 86400,
                cActions = actions.Length,
                lpsaActions = actionsPtr
            };
            failPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_FAILURE_ACTIONS>());
            Marshal.StructureToPtr(fail, failPtr, false);
            _ = ChangeServiceConfig2W(hSvc, SERVICE_CONFIG_FAILURE_ACTIONS, failPtr);
        }
        catch { }
        finally
        {
            if (failPtr != IntPtr.Zero) Marshal.FreeHGlobal(failPtr);
            if (actionsPtr != IntPtr.Zero) Marshal.FreeHGlobal(actionsPtr);
            if (descPtr != IntPtr.Zero) Marshal.FreeHGlobal(descPtr);
        }
    }
}
