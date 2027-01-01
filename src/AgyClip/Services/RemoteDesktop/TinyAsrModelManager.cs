using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using AgyClip.Native.RemoteDesktop;

namespace AgyClip.Services.RemoteDesktop;

public readonly record struct TinyAsrModelInstallation(
    bool IsReady,
    bool HasNativeDll,
    bool HasAsrModel,
    bool HasVadModel,
    string ModelsDirectory,
    string AsrModelPath,
    string VadModelPath,
    string NativeDllPath,
    long TotalBytes);

/// <summary>
/// Manages on-demand download, mirror fallback, local file import, inspection, and removal
/// of the lightweight TinyASR Chinese model pack (zh.tzf ~47.5 MB + silero_vad.onnx ~2.1 MB).
/// </summary>
public static class TinyAsrModelManager
{
    public const string AsrFileName = "zh.tzf";
    public const string AsrGzFileName = "zh.tzf.gz";
    public const string VadFileName = "silero_vad.onnx";
    public const string VadGzFileName = "silero_vad.onnx.gz";

    private static readonly string[] MirrorTemplates =
    {
        "https://502clip.com/downloads/tinyasr/{0}",
        "https://hf-mirror.com/TelegramMessenger/TinyASR/resolve/main/models/{0}",
        "https://huggingface.co/TelegramMessenger/TinyASR/resolve/main/models/{0}"
    };

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    public static string GetPreferredModelsDirectory()
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        var portableDir = Path.Combine(baseDir, "models", "tinyasr");
        if (HasCompleteModelPair(portableDir) ||
            ((File.Exists(Path.Combine(baseDir, "502clip.db")) ||
              File.Exists(Path.Combine(baseDir, "settings.json"))) &&
             CanWriteToDirectory(baseDir)))
        {
            return portableDir;
        }

        return GetLocalAppDataModelsDirectory();
    }

    public static string GetLocalAppDataModelsDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "502Clip",
            "models",
            "tinyasr");

    public static TinyAsrModelInstallation InspectInstallation(string? overrideModelsDir = null)
    {
        string dllPath = TinyAsrNative.ResolveDllPath();
        bool hasDll = File.Exists(dllPath);

        if (!string.IsNullOrWhiteSpace(overrideModelsDir))
            return BuildInstallation(overrideModelsDir!, dllPath, hasDll);

        string localDir = GetLocalAppDataModelsDirectory();
        string portableDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", "tinyasr");

        var localInfo = BuildInstallation(localDir, dllPath, hasDll);
        if (localInfo.HasAsrModel && localInfo.HasVadModel)
            return localInfo;

        if (!string.Equals(portableDir, localDir, StringComparison.OrdinalIgnoreCase))
        {
            var portableInfo = BuildInstallation(portableDir, dllPath, hasDll);
            if (portableInfo.HasAsrModel && portableInfo.HasVadModel)
                return portableInfo;
        }

        string preferred = GetPreferredModelsDirectory();
        return BuildInstallation(preferred, dllPath, hasDll);
    }

    public static async Task<(bool Success, string? ErrorMessage, TinyAsrModelInstallation Installation)> DownloadAndInstallAsync(
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        string? overrideModelsDir = null)
    {
        string targetDir = string.IsNullOrWhiteSpace(overrideModelsDir)
            ? GetPreferredModelsDirectory()
            : overrideModelsDir!;

        try
        {
            Directory.CreateDirectory(targetDir);

            // zh.tzf.gz is ~35.5 MiB (94%), silero_vad.onnx.gz is ~1.85 MiB (6%)
            var asrProgress = progress is null
                ? null
                : new Progress<double>(p => progress.Report(Math.Max(0, Math.Min(100, p * 0.94))));
            var vadProgress = progress is null
                ? null
                : new Progress<double>(p => progress.Report(Math.Max(0, Math.Min(100, 94.0 + p * 0.06))));

            string asrTarget = Path.Combine(targetDir, AsrFileName);
            if (!File.Exists(asrTarget) || new FileInfo(asrTarget).Length < 1_000_000)
            {
                var (ok, err) = await DownloadAndGunzipWithMirrorsAsync(AsrGzFileName, asrTarget, asrProgress, cancellationToken).ConfigureAwait(false);
                if (!ok)
                    return (false, err, InspectInstallation(overrideModelsDir));
            }
            else
            {
                progress?.Report(94.0);
            }

            string vadTarget = Path.Combine(targetDir, VadFileName);
            if (!File.Exists(vadTarget) || new FileInfo(vadTarget).Length < 100_000)
            {
                var (ok, err) = await DownloadAndGunzipWithMirrorsAsync(VadGzFileName, vadTarget, vadProgress, cancellationToken).ConfigureAwait(false);
                if (!ok)
                    return (false, err, InspectInstallation(overrideModelsDir));
            }

            progress?.Report(100.0);
            var info = InspectInstallation(overrideModelsDir);
            return (info.HasAsrModel && info.HasVadModel, null, info);
        }
        catch (OperationCanceledException)
        {
            return (false, "Cancelled", InspectInstallation(overrideModelsDir));
        }
        catch (Exception ex)
        {
            return (false, ex.Message, InspectInstallation(overrideModelsDir));
        }
    }

    public static (bool Success, string? ErrorMessage, TinyAsrModelInstallation Installation) ImportLocalFiles(
        IEnumerable<string> paths,
        string? overrideTargetDir = null)
    {
        if (paths is null)
            return (false, "No files selected", InspectInstallation(overrideTargetDir));

        string targetDir = string.IsNullOrWhiteSpace(overrideTargetDir)
            ? GetPreferredModelsDirectory()
            : overrideTargetDir!;

        try
        {
            var candidates = new List<string>();
            foreach (var raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (Directory.Exists(raw))
                    candidates.AddRange(Directory.GetFiles(raw, "*.*", SearchOption.AllDirectories));
                else if (File.Exists(raw))
                    candidates.Add(raw);
            }

            if (candidates.Count == 0)
                return (false, "No valid files found", InspectInstallation(overrideTargetDir));

            Directory.CreateDirectory(targetDir);
            int imported = 0;

            foreach (var src in candidates)
            {
                string name = Path.GetFileName(src);
                if (string.Equals(name, AsrFileName, StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".tzf", StringComparison.OrdinalIgnoreCase))
                {
                    CopyAtomic(src, Path.Combine(targetDir, AsrFileName));
                    imported++;
                }
                else if (string.Equals(name, AsrGzFileName, StringComparison.OrdinalIgnoreCase) ||
                         name.EndsWith(".tzf.gz", StringComparison.OrdinalIgnoreCase))
                {
                    GunzipAtomic(src, Path.Combine(targetDir, AsrFileName));
                    imported++;
                }
                else if (string.Equals(name, VadFileName, StringComparison.OrdinalIgnoreCase) ||
                         (name.IndexOf("vad", StringComparison.OrdinalIgnoreCase) >= 0 && name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)))
                {
                    CopyAtomic(src, Path.Combine(targetDir, VadFileName));
                    imported++;
                }
                else if (string.Equals(name, VadGzFileName, StringComparison.OrdinalIgnoreCase) ||
                         (name.IndexOf("vad", StringComparison.OrdinalIgnoreCase) >= 0 && name.EndsWith(".onnx.gz", StringComparison.OrdinalIgnoreCase)))
                {
                    GunzipAtomic(src, Path.Combine(targetDir, VadFileName));
                    imported++;
                }
            }

            if (imported == 0)
                return (false, "No recognized TinyASR model files (.tzf / .tzf.gz / silero_vad.onnx / .onnx.gz)", InspectInstallation(overrideTargetDir));

            var info = InspectInstallation(overrideTargetDir);
            return (true, null, info);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, InspectInstallation(overrideTargetDir));
        }
    }

    public static void UninstallModels(string? overrideTargetDir = null)
    {
        TinyAsrEngine.ReleaseIdleModels(deferIfBusy: true);

        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(overrideTargetDir))
        {
            dirs.Add(overrideTargetDir!);
        }
        else
        {
            dirs.Add(GetLocalAppDataModelsDirectory());
            dirs.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", "tinyasr"));
        }

        foreach (var dir in dirs)
        {
            TryDeleteFile(Path.Combine(dir, AsrFileName));
            TryDeleteFile(Path.Combine(dir, VadFileName));
        }
    }

    private static TinyAsrModelInstallation BuildInstallation(string dir, string dllPath, bool hasDll)
    {
        string asrPath = Path.Combine(dir, AsrFileName);
        string vadPath = Path.Combine(dir, VadFileName);
        bool hasAsr = File.Exists(asrPath) && new FileInfo(asrPath).Length > 0;
        bool hasVad = File.Exists(vadPath) && new FileInfo(vadPath).Length > 0;
        long bytes = 0;
        if (hasAsr) bytes += new FileInfo(asrPath).Length;
        if (hasVad) bytes += new FileInfo(vadPath).Length;

        return new TinyAsrModelInstallation(
            IsReady: hasDll && hasAsr && hasVad,
            HasNativeDll: hasDll,
            HasAsrModel: hasAsr,
            HasVadModel: hasVad,
            ModelsDirectory: dir,
            AsrModelPath: asrPath,
            VadModelPath: vadPath,
            NativeDllPath: dllPath,
            TotalBytes: bytes);
    }

    private static bool HasCompleteModelPair(string dir) =>
        Directory.Exists(dir) &&
        File.Exists(Path.Combine(dir, AsrFileName)) &&
        File.Exists(Path.Combine(dir, VadFileName));

    private static async Task<(bool Success, string? ErrorMessage)> DownloadAndGunzipWithMirrorsAsync(
        string gzFileName,
        string finalPath,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        Exception? lastErr = null;
        string tempGz = finalPath + ".gz.tmp";

        foreach (var template in MirrorTemplates)
        {
            string url = string.Format(template, gzFileName);
            try
            {
                await DownloadFileWithProgressAsync(url, tempGz, progress, ct).ConfigureAwait(false);
                GunzipAtomic(tempGz, finalPath);
                TryDeleteFile(tempGz);
                return (true, null);
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(tempGz);
                throw;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                TryDeleteFile(tempGz);
            }
        }

        return (false, lastErr?.Message ?? "All download mirrors failed.");
    }

    private static async Task DownloadFileWithProgressAsync(
        string url,
        string destinationPath,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(TimeSpan.FromSeconds(15));
        using var resp = await SharedHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long? totalLen = resp.Content.Headers.ContentLength;
        using var netStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var outFs = File.Create(destinationPath);

        var buffer = new byte[64 * 1024];
        long totalRead = 0;
        int read;
        while ((read = await netStream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
        {
            await outFs.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
            totalRead += read;
            if (totalLen is > 0 && progress is not null)
                progress.Report(Math.Min(99.0, totalRead * 100.0 / totalLen.Value));
        }
        await outFs.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void CopyAtomic(string srcPath, string dstPath)
    {
        string tmp = dstPath + ".tmp";
        File.Copy(srcPath, tmp, overwrite: true);
        ReplaceAtomic(tmp, dstPath);
    }

    private static void GunzipAtomic(string gzPath, string dstPath)
    {
        string tmp = dstPath + ".tmp";
        try
        {
            using (var inFs = File.OpenRead(gzPath))
            {
                if (inFs.Length < 2 || inFs.ReadByte() != 0x1F || inFs.ReadByte() != 0x8B)
                    throw new InvalidDataException("Downloaded file is not a valid GZip archive.");
                inFs.Position = 0;
                using var gz = new GZipStream(inFs, CompressionMode.Decompress);
                using var outFs = File.Create(tmp);
                gz.CopyTo(outFs);
                outFs.Flush();
            }
            ReplaceAtomic(tmp, dstPath);
        }
        catch
        {
            TryDeleteFile(tmp);
            throw;
        }
    }

    private static void ReplaceAtomic(string tmpPath, string finalPath)
    {
        if (File.Exists(finalPath))
            File.Delete(finalPath);
        File.Move(tmpPath, finalPath);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static HttpClient CreateHttpClient()
    {
        try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
        var handler = new HttpClientHandler
        {
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.None
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(6)
        };
    }
}
