using System.IO;

namespace AgyClip.Infrastructure;

public static class AppLogger
{
    private static readonly object WriteLock = new();

    public static void LogError(string context, Exception ex)
    {
        var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{context}] {ex}{Environment.NewLine}{Environment.NewLine}";
        lock (WriteLock)
        {
            try
            {
                var logPath = Path.Combine(AppContext.BaseDirectory, "502clip-error.log");
                File.AppendAllText(logPath, entry);
            }
            catch
            {
                try
                {
                    var localDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "502Clip");
                    Directory.CreateDirectory(localDir);
                    File.AppendAllText(Path.Combine(localDir, "502clip-error.log"), entry);
                }
                catch
                {
                    // Logging must never crash the application
                }
            }
        }
    }
}
