using System.IO;

namespace AgyClip.Infrastructure;

public static class AppLogger
{
    private static readonly object WriteLock = new();

    public static void LogError(string context, Exception ex)
    {
        try
        {
            var logPath = Path.Combine(AppContext.BaseDirectory, "502clip-error.log");
            var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{context}] {ex}{Environment.NewLine}{Environment.NewLine}";
            lock (WriteLock)
            {
                File.AppendAllText(logPath, entry);
            }
        }
        catch
        {
            // Logging must never crash the application
        }
    }
}
