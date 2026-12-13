using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;

namespace AgyClip.Services;

public readonly record struct OcrEngineInstallation(
    bool IsInstalled,
    string EngineDirectory,
    string ExecutablePath,
    string ModelsDirectory,
    string DetModelFile,
    string ClsModelFile,
    string RecModelFile,
    string KeysFile,
    string ModelLabel,
    long InstalledBytes);

/// <summary>
/// Manages the optional high-precision offline OCR engine (RapidOCR + PaddleOCR PP-OCRv4).
/// Keeps the base 502Clip installer ultra-light (~1.8 MB) while enabling one-click offline upgrade
/// to 99%+ Chinese/complex-hanzi/symbol/% accuracy with zero cloud dependency.
/// </summary>
public static class OcrEngineManager
{
    public const string EnginePackageFileName = "502Clip-OcrEngine-PPOCRv4-win-x64.zip";
    public static readonly string[] DownloadMirrors =
    {
        $"https://502clip.com/downloads/{EnginePackageFileName}",
        $"https://github.com/Soonpysii/502Clip/releases/download/ocr-engine-v1/{EnginePackageFileName}"
    };

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    public static string GetPreferredInstallDirectory()
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        var portableEngineDir = Path.Combine(baseDir, "ocr-engine");

        // If already installed beside exe, or running in portable mode (502clip.db or settings.json beside exe), use portable folder
        if (Directory.Exists(portableEngineDir) ||
            File.Exists(Path.Combine(baseDir, "502clip.db")) ||
            File.Exists(Path.Combine(baseDir, "settings.json")))
        {
            if (CanWriteToDirectory(baseDir))
                return portableEngineDir;
        }

        var localDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "502Clip",
            "ocr-engine");
        return localDir;
    }

    public static OcrEngineInstallation InspectInstallation(string? overrideRootDir = null)
    {
        var candidates = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(overrideRootDir))
        {
            candidates.Add(overrideRootDir!);
        }
        else
        {
            var portableDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ocr-engine");
            var localDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "502Clip",
                "ocr-engine");
            candidates.Add(portableDir);
            if (!string.Equals(portableDir, localDir, StringComparison.OrdinalIgnoreCase))
                candidates.Add(localDir);
        }

        foreach (var dir in candidates)
        {
            if (TryResolveInstallationInDirectory(dir, out var info))
                return info;
        }

        string target = overrideRootDir ?? GetPreferredInstallDirectory();
        return new OcrEngineInstallation(
            IsInstalled: false,
            EngineDirectory: target,
            ExecutablePath: string.Empty,
            ModelsDirectory: string.Empty,
            DetModelFile: string.Empty,
            ClsModelFile: string.Empty,
            RecModelFile: string.Empty,
            KeysFile: string.Empty,
            ModelLabel: "Windows OCR",
            InstalledBytes: 0);
    }

    public static bool TryResolveInstallationInDirectory(string dir, out OcrEngineInstallation info)
    {
        info = default;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return false;

        var exePath = FindExecutable(dir);
        if (string.IsNullOrEmpty(exePath))
            return false;

        var exeDir = Path.GetDirectoryName(exePath) ?? dir;
        var modelsDir = Path.Combine(exeDir, "models");
        if (!Directory.Exists(modelsDir))
            modelsDir = exeDir;

        var det = PickBestFile(modelsDir, new[] { "*PP-OCRv5*det*.onnx", "*det*PP-OCRv5*.onnx", "*PP-OCRv4*det*.onnx", "*det*PP-OCRv4*.onnx", "*PP-OCRv3*det*.onnx", "*det*.onnx" });
        var rec = PickBestFile(modelsDir, new[] { "*rec*PP-OCRv5*.onnx", "*PP-OCRv5*rec*.onnx", "*rec*PP-OCRv4*.onnx", "*PP-OCRv4*rec*.onnx", "*rec*PP-OCRv3*.onnx", "*PP-OCRv3*rec*.onnx", "*rec*.onnx" });
        var cls = PickBestFile(modelsDir, new[] { "*cls*.onnx" });
        var keys = PickBestFile(modelsDir, new[] { "dict_chinese.txt", "ppocr_keys_v1.txt", "*dict*chinese*.txt", "*keys*.txt", "*dict*.txt" });

        if (string.IsNullOrEmpty(det) || string.IsNullOrEmpty(rec) || string.IsNullOrEmpty(keys))
            return false;

        string label = rec.IndexOf("v5", StringComparison.OrdinalIgnoreCase) >= 0
            ? "RapidOCR PP-OCRv5"
            : rec.IndexOf("v4", StringComparison.OrdinalIgnoreCase) >= 0
                ? "RapidOCR PP-OCRv4"
                : "RapidOCR PP-OCRv3";

        long totalBytes = ComputeDirectoryBytes(dir);

        info = new OcrEngineInstallation(
            IsInstalled: true,
            EngineDirectory: dir,
            ExecutablePath: exePath,
            ModelsDirectory: modelsDir,
            DetModelFile: Path.GetFileName(det),
            ClsModelFile: string.IsNullOrEmpty(cls) ? string.Empty : Path.GetFileName(cls),
            RecModelFile: Path.GetFileName(rec),
            KeysFile: Path.GetFileName(keys),
            ModelLabel: label,
            InstalledBytes: totalBytes);
        return true;
    }

    public static async Task<(bool Success, string? ErrorMessage, OcrEngineInstallation Installation)> DownloadAndInstallAsync(
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var targetDir = GetPreferredInstallDirectory();
        var tempZip = Path.Combine(Path.GetTempPath(), $"502Clip-OcrEngine-{Guid.NewGuid():N}.zip");
        var stagingDir = Path.Combine(Path.GetTempPath(), $"502Clip-OcrStage-{Guid.NewGuid():N}");

        try
        {
            Exception? lastError = null;
            bool downloaded = false;

            foreach (var url in DownloadMirrors)
            {
                try
                {
                    await DownloadFileWithProgressAsync(url, tempZip, progress, cancellationToken).ConfigureAwait(false);
                    downloaded = true;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    TryDeleteFile(tempZip);
                }
            }

            if (!downloaded)
            {
                return (false, lastError?.Message ?? "Download failed", InspectInstallation());
            }

            Directory.CreateDirectory(stagingDir);
            ZipFile.ExtractToDirectory(tempZip, stagingDir);

            if (!TryResolveInstallationInDirectory(stagingDir, out var stagedInfo))
            {
                return (false, "Invalid OCR engine archive: missing RapidOCR-json.exe or models.", InspectInstallation());
            }

            // Copy from the folder containing RapidOCR-json.exe so nested root folders in zip are flattened cleanly
            var sourceRoot = Path.GetDirectoryName(stagedInfo.ExecutablePath) ?? stagingDir;

            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);

            CopyDirectoryRecursive(sourceRoot, targetDir);

            var installed = InspectInstallation(targetDir);
            if (!installed.IsInstalled)
                return (false, "OCR engine verification failed after extraction.", installed);

            progress?.Report(1.0);
            return (true, null, installed);
        }
        catch (OperationCanceledException)
        {
            return (false, "Cancelled", InspectInstallation());
        }
        catch (Exception ex)
        {
            return (false, ex.Message, InspectInstallation());
        }
        finally
        {
            TryDeleteFile(tempZip);
            TryDeleteDirectory(stagingDir);
        }
    }

    public static bool Uninstall(Action? shutdownRunningProcess = null)
    {
        shutdownRunningProcess?.Invoke();

        var info = InspectInstallation();
        if (!info.IsInstalled || string.IsNullOrWhiteSpace(info.EngineDirectory))
            return true;

        try
        {
            if (Directory.Exists(info.EngineDirectory))
                Directory.Delete(info.EngineDirectory, recursive: true);
            return !Directory.Exists(info.EngineDirectory);
        }
        catch
        {
            return false;
        }
    }

    private static async Task DownloadFileWithProgressAsync(
        string url,
        string destinationPath,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        using var resp = await SharedHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long? total = resp.Content.Headers.ContentLength;
        using var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

        var buffer = new byte[65536];
        long readTotal = 0;
        int read;
        while ((read = await src.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
            readTotal += read;
            if (total.HasValue && total.Value > 0)
                progress?.Report(Math.Min(0.96, (double)readTotal / total.Value));
        }
    }

    private static string FindExecutable(string dir)
    {
        var direct = Path.Combine(dir, "RapidOCR-json.exe");
        if (File.Exists(direct)) return direct;

        try
        {
            var found = Directory.GetFiles(dir, "RapidOCR-json*.exe", SearchOption.AllDirectories);
            return found.Length > 0 ? found[0] : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string PickBestFile(string dir, string[] patterns)
    {
        try
        {
            foreach (var pat in patterns)
            {
                var matches = Directory.GetFiles(dir, pat, SearchOption.TopDirectoryOnly);
                if (matches.Length > 0)
                {
                    Array.Sort(matches, StringComparer.OrdinalIgnoreCase);
                    return matches[0];
                }
            }
        }
        catch
        {
        }
        return string.Empty;
    }

    private static long ComputeDirectoryBytes(string dir)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                total += new FileInfo(file).Length;
        }
        catch
        {
        }
        return total;
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (var file in Directory.GetFiles(srcDir))
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: true);
        foreach (var sub in Directory.GetDirectories(srcDir))
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".502clip-write-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static HttpClient CreateHttpClient()
    {
        try
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        }
        catch { }

        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("502Clip-OcrEngineManager/1.0");
        return client;
    }
}
