using Microsoft.Win32;

namespace AgyClip.Services;

public static class StartupService
{
    public const string AutoStartArg = "--autostart";
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "502Clip";
    private const string LegacyValueName = "AgyClip";

    public static bool IsAutoStartArgs(string[]? args)
    {
        if (args is null || args.Length == 0)
            return false;

        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i]?.Trim(), AutoStartArg, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string BuildStartupCommand(string exePath) =>
        $"\"{exePath.Trim().Trim('\"')}\" {AutoStartArg}";

    public static string? TryUpgradeLegacyStartupCommand(string? existingCommand)
    {
        if (string.IsNullOrWhiteSpace(existingCommand))
            return null;

        string trimmed = existingCommand!.Trim();
        if (trimmed.IndexOf(AutoStartArg, StringComparison.OrdinalIgnoreCase) >= 0)
            return null;

        return $"{trimmed} {AutoStartArg}";
    }

    public static void EnsureStartupArgumentMigrated()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
            if (key is null) return;

            var existing = key.GetValue(AppValueName) as string;
            var upgraded = TryUpgradeLegacyStartupCommand(existing);
            if (upgraded is not null)
                key.SetValue(AppValueName, upgraded);
        }
        catch
        {
            // Ignore registry permission errors
        }
    }

    public static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            var val = key?.GetValue(AppValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetStartupEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
            if (key is null) return;

            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);

            if (enabled)
            {
                var exePath = Net48Compat.CurrentProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(AppValueName, BuildStartupCommand(exePath));
                }
            }
            else
            {
                key.DeleteValue(AppValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry permission errors
        }
    }
}
