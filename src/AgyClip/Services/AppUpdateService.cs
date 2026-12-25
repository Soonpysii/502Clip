using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgyClip.Services;

public sealed class UpdateManifestInfo
{
    public string Version { get; set; } = string.Empty;
    public string PublishedAt { get; set; } = string.Empty;
    public string InstallerUrl { get; set; } = string.Empty;
    public string PortableUrl { get; set; } = string.Empty;
    public string Sha256Installer { get; set; } = string.Empty;
    public string Sha256Portable { get; set; } = string.Empty;
    public string ReleasePageUrl { get; set; } = AppUpdateService.OfficialWebsiteUrl;
    public string NotesZh { get; set; } = string.Empty;
    public string NotesEn { get; set; } = string.Empty;
    public string SourceName { get; set; } = "502clip.com";
}

public sealed class UpdateCheckResult
{
    public bool Success { get; init; }
    public bool HasUpdate { get; init; }
    public string CurrentVersion { get; init; } = string.Empty;
    public UpdateManifestInfo? Latest { get; init; }
    public string? ErrorMessage { get; init; }
}

public readonly record struct UpdateDownloadProgress(long BytesReceived, long? TotalBytes, double Percent);

/// <summary>
/// Ultra-lightweight, zero-idle-cost update checker and downloader.
/// Uses built-in HttpClient + System.Text.Json only when triggered from Settings -> About.
/// Primary source: https://502clip.com/version.json; automatic fallback: GitHub Releases API.
/// </summary>
public sealed class AppUpdateService
{
    public const string OfficialWebsiteUrl = "https://502clip.com";
    public const string OfficialManifestUrl = "https://502clip.com/version.json";
    public const string GitHubLatestReleaseApiUrl = "https://api.github.com/repos/Soonpysii/502Clip/releases/latest";
    public const string GitHubReleasesPageUrl = "https://github.com/Soonpysii/502Clip/releases/latest";

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public static string GetCurrentVersionString()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.0.0";
    }

    public static bool DetectIsInstalledVersion(string? baseDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(baseDirectory) ? AppDomain.CurrentDomain.BaseDirectory : baseDirectory!;
        return File.Exists(Path.Combine(dir, "unins000.exe"));
    }

    public static int CompareVersions(string? remoteVersion, string? currentVersion)
    {
        var r = ParseVersionParts(remoteVersion);
        var c = ParseVersionParts(currentVersion);
        for (int i = 0; i < 4; i++)
        {
            if (r[i] != c[i])
                return r[i].CompareTo(c[i]);
        }
        return 0;
    }

    public static UpdateManifestInfo? ParseOfficialManifest(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var info = JsonSerializer.Deserialize<UpdateManifestInfo>(json, JsonOpts);
        if (info is null || string.IsNullOrWhiteSpace(info.Version))
            return null;

        info.Version = NormalizeVersionText(info.Version);
        if (string.IsNullOrWhiteSpace(info.ReleasePageUrl))
            info.ReleasePageUrl = OfficialWebsiteUrl;
        info.SourceName = "502clip.com";
        return info;
    }

    public static UpdateManifestInfo? ParseGitHubRelease(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("tag_name", out var tagProp))
            return null;

        var version = NormalizeVersionText(tagProp.GetString());
        if (string.IsNullOrWhiteSpace(version))
            return null;

        string installerUrl = string.Empty;
        string portableUrl = string.Empty;
        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsProp.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(url)) continue;

                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    name.IndexOf("Setup", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    installerUrl = url;
                }
                else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                         name.IndexOf("Portable", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    portableUrl = url;
                }
            }
        }

        string body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? string.Empty : string.Empty;
        string htmlUrl = root.TryGetProperty("html_url", out var htmlProp) ? htmlProp.GetString() ?? GitHubReleasesPageUrl : GitHubReleasesPageUrl;
        string published = root.TryGetProperty("published_at", out var pubProp) ? pubProp.GetString() ?? string.Empty : string.Empty;

        return new UpdateManifestInfo
        {
            Version = version,
            PublishedAt = published,
            InstallerUrl = installerUrl,
            PortableUrl = portableUrl,
            ReleasePageUrl = htmlUrl,
            NotesZh = body,
            NotesEn = body,
            SourceName = "GitHub"
        };
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(filePath);
        var hash = sha.ComputeHash(stream);
        var sb = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash)
            sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        string current = GetCurrentVersionString();
        using var http = CreateHttpClient(timeoutSeconds: 8);

        Exception? lastError = null;
        UpdateManifestInfo? manifest = null;

        // 1. Primary: Official Website (https://502clip.com/version.json)
        try
        {
            using var resp = await http.GetAsync(OfficialManifestUrl, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                manifest = ParseOfficialManifest(json);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            lastError = ex;
        }

        // 2. Fallback: GitHub Releases API
        if (manifest is null)
        {
            try
            {
                using var resp = await http.GetAsync(GitHubLatestReleaseApiUrl, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    manifest = ParseGitHubRelease(json);
                }
                else
                {
                    lastError = new HttpRequestException($"HTTP {(int)resp.StatusCode}");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        if (manifest is null)
        {
            return new UpdateCheckResult
            {
                Success = false,
                HasUpdate = false,
                CurrentVersion = current,
                ErrorMessage = lastError?.Message ?? "Unable to reach update server."
            };
        }

        return new UpdateCheckResult
        {
            Success = true,
            HasUpdate = CompareVersions(manifest.Version, current) > 0,
            CurrentVersion = current,
            Latest = manifest
        };
    }

    public static (string? DownloadUrl, string? ExpectedSha256, bool IsInstaller) ResolvePackageForCurrentInstall(UpdateManifestInfo manifest)
    {
        bool installed = DetectIsInstalledVersion();
        if (installed && !string.IsNullOrWhiteSpace(manifest.InstallerUrl))
            return (manifest.InstallerUrl, manifest.Sha256Installer, true);
        if (!installed && !string.IsNullOrWhiteSpace(manifest.PortableUrl))
            return (manifest.PortableUrl, manifest.Sha256Portable, false);

        if (!string.IsNullOrWhiteSpace(manifest.InstallerUrl))
            return (manifest.InstallerUrl, manifest.Sha256Installer, true);
        if (!string.IsNullOrWhiteSpace(manifest.PortableUrl))
            return (manifest.PortableUrl, manifest.Sha256Portable, false);

        return (null, null, installed);
    }

    public async Task<string> DownloadUpdatePackageAsync(
        UpdateManifestInfo manifest,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var (url, expectedSha256, isInstaller) = ResolvePackageForCurrentInstall(manifest);
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("No downloadable package URL found in update manifest.");

        var updateDir = Path.Combine(Path.GetTempPath(), "502Clip_Update");
        CleanupOldTempDirectory(updateDir);
        Directory.CreateDirectory(updateDir);

        string fileName = isInstaller
            ? $"502Clip-Setup-{manifest.Version}.exe"
            : $"502Clip-Portable-{manifest.Version}-win-x64.zip";
        string targetPath = Path.Combine(updateDir, fileName);

        using var http = CreateHttpClient(timeoutSeconds: 300);
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        long? totalBytes = response.Content.Headers.ContentLength;
        using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
        using (var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buffer = new byte[81920];
            long received = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                received += read;
                double pct = totalBytes.HasValue && totalBytes.Value > 0
                    ? Math.Min(100.0, received * 100.0 / totalBytes.Value)
                    : 0;
                progress?.Report(new UpdateDownloadProgress(received, totalBytes, pct));
            }
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var actual = ComputeFileSha256(targetPath);
            if (!string.Equals(actual, expectedSha256!.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(targetPath); } catch { }
                throw new InvalidDataException("SHA-256 verification failed.");
            }
        }

        return targetPath;
    }

    public static void LaunchDownloadedUpdateAndPrepareExit(string downloadedPath, bool isInstaller)
    {
        if (isInstaller || downloadedPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            Process.Start(new ProcessStartInfo(downloadedPath, "/CLOSEAPPLICATIONS /RESTARTAPPLICATIONS")
            {
                UseShellExecute = true
            });
            return;
        }

        // Portable ZIP safe swap script: waits for current process exit, replaces only app binaries,
        // strictly preserves 502clip.db*, settings.json, pets/, screenshot_cache/, and relaunches.
        var appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var updateDir = Path.GetDirectoryName(downloadedPath) ?? Path.Combine(Path.GetTempPath(), "502Clip_Update");
        var scriptPath = Path.Combine(updateDir, "apply_portable_update.ps1");
        int currentPid = Process.GetCurrentProcess().Id;

        var script = $@"
$ErrorActionPreference = 'SilentlyContinue'
$pidToWait = {currentPid}
for ($i = 0; $i -lt 40; $i++) {{
    if (-not (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue)) {{ break }}
    Start-Sleep -Milliseconds 250
}}
$zipPath = '{EscapePs(downloadedPath)}'
$appDir = '{EscapePs(appDir)}'
$stageDir = Join-Path '{EscapePs(updateDir)}' 'extracted'
if (Test-Path $stageDir) {{ Remove-Item $stageDir -Recurse -Force }}
Expand-Archive -Path $zipPath -DestinationPath $stageDir -Force
$preserve = @('502clip.db','502clip.db-wal','502clip.db-shm','settings.json','translation_history.json','pets','screenshot_cache','temp_recordings')
Get-ChildItem -Path $stageDir | ForEach-Object {{
    if ($preserve -contains $_.Name.ToLowerInvariant()) {{ return }}
    Copy-Item -Path $_.FullName -Destination $appDir -Recurse -Force
}}
$exePath = Join-Path $appDir '502Clip.exe'
if (Test-Path $exePath) {{ Start-Process -FilePath $exePath -WorkingDirectory $appDir }}
Start-Sleep -Milliseconds 600
Remove-Item '{EscapePs(updateDir)}' -Recurse -Force
";
        File.WriteAllText(scriptPath, script, Encoding.UTF8);

        Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    private static HttpClient CreateHttpClient(int timeoutSeconds)
    {
        try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"502Clip/{GetCurrentVersionString()}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    private static void CleanupOldTempDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    private static string NormalizeVersionText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = raw!.Trim();
        if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed.Substring(1);
        int dash = trimmed.IndexOf('-');
        if (dash > 0)
            trimmed = trimmed.Substring(0, dash);
        return trimmed.Trim();
    }

    private static int[] ParseVersionParts(string? raw)
    {
        var result = new int[4];
        var clean = NormalizeVersionText(raw);
        if (string.IsNullOrWhiteSpace(clean)) return result;
        var parts = clean.Split('.');
        for (int i = 0; i < Math.Min(4, parts.Length); i++)
        {
            if (int.TryParse(parts[i], out int val))
                result[i] = val;
        }
        return result;
    }

    private static string EscapePs(string s) => s.Replace("'", "''");
}
