using System.ServiceProcess;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;

namespace AgyClip;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is { Length: > 0 })
        {
            string mode = args[0];
            if (string.Equals(mode, "--service", StringComparison.OrdinalIgnoreCase))
            {
                ServiceBase.Run(new ElevationWindowsService());
                return 0;
            }
            if (string.Equals(mode, "--elevation-helper", StringComparison.OrdinalIgnoreCase))
            {
                return ElevationHelperHost.Run(args);
            }
            if (string.Equals(mode, "--install-service", StringComparison.OrdinalIgnoreCase))
            {
                return ElevationServiceInstaller.InstallAndStart(Net48Compat.CurrentProcessPath ?? string.Empty) ? 0 : 1;
            }
            if (string.Equals(mode, "--uninstall-service", StringComparison.OrdinalIgnoreCase))
            {
                return ElevationServiceInstaller.UninstallAndStop() ? 0 : 1;
            }
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
