using System.IO;
using AgyClip.Models;

namespace AgyClip.Services.RemoteDesktop;

public sealed class RemoteClipboardSourceFile
{
    public int Index { get; set; }
    public string FullPath { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
}

public sealed class RemoteClipboardFileBatchPlan
{
    public string BatchId { get; set; } = string.Empty;
    public string OriginNonce { get; set; } = string.Empty;
    public List<string> RootEntryNames { get; set; } = new();
    public List<string> Directories { get; set; } = new();
    public List<RemoteClipboardSourceFile> SourceFiles { get; set; } = new();
    public long TotalBytes { get; set; }
    public bool TooLarge { get; set; }

    public RemoteClipboardFileBatchStartPayload ToStartPayload() => new()
    {
        BatchId = BatchId,
        OriginNonce = OriginNonce,
        RootEntryNames = RootEntryNames.ToList(),
        Directories = Directories.ToList(),
        Files = SourceFiles.Select(f => new RemoteClipboardFileEntry
        {
            Index = f.Index,
            RelativePath = f.RelativePath,
            SizeBytes = f.SizeBytes
        }).ToList()
    };
}

/// <summary>
/// Chunked bidirectional clipboard file/folder transfer helper over the encrypted Control channel.
/// Strictly isolated in Services/ with zero UI dependencies.
/// </summary>
public static class RemoteClipboardFileTransfer
{
    public const long MaxClipboardFileBatchBytes = 512L * 1024 * 1024; // 512 MB
    public const long FastSyncFileBytesThreshold = 1024L * 1024L; // 1 MB high-priority cutoff
    public const long PrePasteSyncStartMaxBytes = 4L * 1024L * 1024L; // 4 MB synchronous start cutoff
    public const int ChunkSize = 64 * 1024; // 64 KB

    public static RemoteClipboardFileBatchPlan? TryBuildFastSmallFileBatch(
        IReadOnlyList<string> localPaths,
        long maxTotalBytes = PrePasteSyncStartMaxBytes,
        int maxFileCount = 32)
    {
        if (localPaths is null || localPaths.Count == 0 || localPaths.Count > maxFileCount)
            return null;

        long totalBytes = 0;
        int validFiles = 0;
        for (int i = 0; i < localPaths.Count; i++)
        {
            string raw = localPaths[i];
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string fullPath;
            try { fullPath = Path.GetFullPath(raw); }
            catch { continue; }

            if (Directory.Exists(fullPath))
                return null;

            if (!File.Exists(fullPath))
                continue;

            try
            {
                long len = new FileInfo(fullPath).Length;
                totalBytes += len;
                if (totalBytes > maxTotalBytes)
                    return null;
                validFiles++;
            }
            catch
            {
                return null;
            }
        }

        if (validFiles == 0)
            return null;

        var plan = BuildBatchFromPaths(localPaths, maxTotalBytes);
        return plan.TooLarge || plan.RootEntryNames.Count == 0 ? null : plan;
    }

    public static RemoteClipboardFileBatchPlan BuildBatchFromPaths(
        IReadOnlyList<string> localPaths,
        long maxTotalBytes = MaxClipboardFileBatchBytes)
    {
        var plan = new RemoteClipboardFileBatchPlan
        {
            BatchId = Guid.NewGuid().ToString("N").Substring(0, 12),
            OriginNonce = Guid.NewGuid().ToString("N").Substring(0, 8)
        };

        if (localPaths is null || localPaths.Count == 0)
            return plan;

        var usedRootNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPath in localPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            string fullPath;
            try { fullPath = Path.GetFullPath(rawPath); }
            catch { continue; }

            if (File.Exists(fullPath))
            {
                var info = new FileInfo(fullPath);
                string rootName = MakeUniqueRootName(info.Name, usedRootNames);
                plan.RootEntryNames.Add(rootName);
                plan.TotalBytes += info.Length;
                if (plan.TotalBytes > maxTotalBytes)
                {
                    plan.TooLarge = true;
                    return plan;
                }

                plan.SourceFiles.Add(new RemoteClipboardSourceFile
                {
                    Index = plan.SourceFiles.Count,
                    FullPath = fullPath,
                    RelativePath = rootName,
                    SizeBytes = info.Length
                });
            }
            else if (Directory.Exists(fullPath))
            {
                var dirInfo = new DirectoryInfo(fullPath);
                string rootName = MakeUniqueRootName(dirInfo.Name, usedRootNames);
                plan.RootEntryNames.Add(rootName);
                plan.Directories.Add(rootName);

                WalkDirectory(dirInfo, rootName, plan, maxTotalBytes);
                if (plan.TooLarge)
                    return plan;
            }
        }

        return plan;
    }

    private static void WalkDirectory(
        DirectoryInfo dir,
        string relPrefix,
        RemoteClipboardFileBatchPlan plan,
        long maxTotalBytes)
    {
        try
        {
            foreach (var subDir in dir.EnumerateDirectories())
            {
                string rel = relPrefix + "/" + subDir.Name;
                plan.Directories.Add(rel);
                WalkDirectory(subDir, rel, plan, maxTotalBytes);
                if (plan.TooLarge) return;
            }
        }
        catch { }

        try
        {
            foreach (var file in dir.EnumerateFiles())
            {
                plan.TotalBytes += file.Length;
                if (plan.TotalBytes > maxTotalBytes)
                {
                    plan.TooLarge = true;
                    return;
                }

                plan.SourceFiles.Add(new RemoteClipboardSourceFile
                {
                    Index = plan.SourceFiles.Count,
                    FullPath = file.FullName,
                    RelativePath = relPrefix + "/" + file.Name,
                    SizeBytes = file.Length
                });
            }
        }
        catch { }
    }

    private static string MakeUniqueRootName(string name, HashSet<string> used)
    {
        string safe = string.IsNullOrWhiteSpace(name) ? "item" : name.Trim();
        if (used.Add(safe)) return safe;

        string stem = Path.GetFileNameWithoutExtension(safe);
        string ext = Path.GetExtension(safe);
        for (int i = 2; i < 10_000; i++)
        {
            string cand = $"{stem} ({i}){ext}";
            if (used.Add(cand)) return cand;
        }
        string fallback = safe + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
        used.Add(fallback);
        return fallback;
    }

    public static async Task SendBatchAsync(
        Func<RemoteFrameType, byte[], CancellationToken, Task> sendAsync,
        RemoteClipboardFileBatchPlan plan,
        CancellationToken ct,
        bool skipStartFrame = false)
    {
        if (plan is null || plan.RootEntryNames.Count == 0 || plan.TooLarge)
            return;

        if (!skipStartFrame)
        {
            byte[] startBytes = RemoteWireProtocol.SerializeJson(plan.ToStartPayload());
            await sendAsync(RemoteFrameType.ClipboardFileStart, startBytes, ct).ConfigureAwait(false);
        }

        bool succeeded = false;
        string? errMsg = null;
        try
        {
            var buf = new byte[ChunkSize];
            foreach (var file in plan.SourceFiles)
            {
                ct.ThrowIfCancellationRequested();
                using var fs = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, ChunkSize, useAsync: true);
                long offset = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = await fs.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                    if (read <= 0) break;

                    byte[] chunkPayload = RemoteWireProtocol.EncodeClipboardFileChunk(plan.BatchId, file.Index, offset, buf, read);
                    await sendAsync(RemoteFrameType.ClipboardFileChunk, chunkPayload, ct).ConfigureAwait(false);
                    offset += read;

                    // Yield after each 64 KB chunk so input/control frames never starve behind file copies
                    await Task.Yield();
                }
            }
            succeeded = true;
        }
        catch (OperationCanceledException)
        {
            errMsg = "Canceled";
        }
        catch (Exception ex)
        {
            errMsg = ex.Message;
        }
        finally
        {
            try
            {
                byte[] doneBytes = RemoteWireProtocol.SerializeJson(new RemoteClipboardFileBatchCompletePayload
                {
                    BatchId = plan.BatchId,
                    Success = succeeded,
                    Error = errMsg
                });
                await sendAsync(RemoteFrameType.ClipboardFileComplete, doneBytes, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        }
    }
}

/// <summary>
/// Stages incoming remote clipboard files/folders safely inside %TEMP%\502Clip\RemoteClipboard\<batchId>\
/// with strict path-traversal rejection and automatic 24h stale cleanup.
/// </summary>
public sealed class RemoteClipboardFileReceiver : IDisposable
{
    public static string StagingRoot => Path.Combine(Path.GetTempPath(), "502Clip", "RemoteClipboard");

    private readonly object _lock = new();
    private readonly string _stagingRoot;
    private readonly Dictionary<int, FileStream> _openStreams = new();
    private readonly Dictionary<int, string> _filePaths = new();
    private readonly Dictionary<int, long> _expectedSizes = new();
    private string? _activeBatchId;
    private string? _activeBatchRootFull;
    private string _activeOriginNonce = string.Empty;
    private List<string> _activeRootNames = new();
    private bool _disposed;

    public RemoteClipboardFileReceiver(string? stagingRoot = null)
    {
        _stagingRoot = string.IsNullOrWhiteSpace(stagingRoot) ? StagingRoot : stagingRoot!;
    }

    public static void CleanupStaleCache(string? stagingRoot = null)
    {
        try
        {
            string root = string.IsNullOrWhiteSpace(stagingRoot) ? StagingRoot : stagingRoot!;
            if (!Directory.Exists(root)) return;

            var cutoff = DateTime.UtcNow.AddHours(-24);
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch { }
            }
        }
        catch { }
    }

    public void HandleStart(RemoteClipboardFileBatchStartPayload payload)
    {
        if (payload is null || string.IsNullOrWhiteSpace(payload.BatchId)) return;

        lock (_lock)
        {
            if (_disposed) return;
            CloseActiveStreamsLocked();

            string safeBatchId = SanitizeSegment(payload.BatchId);
            if (string.IsNullOrEmpty(safeBatchId)) return;

            string batchDir = Path.GetFullPath(Path.Combine(_stagingRoot, safeBatchId));
            string rootFull = Path.GetFullPath(_stagingRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!batchDir.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                if (Directory.Exists(batchDir))
                    Directory.Delete(batchDir, recursive: true);
                Directory.CreateDirectory(batchDir);
            }
            catch
            {
                return;
            }

            _activeBatchId = payload.BatchId;
            _activeBatchRootFull = batchDir;
            _activeOriginNonce = payload.OriginNonce ?? string.Empty;
            _activeRootNames = new List<string>();
            _filePaths.Clear();
            _expectedSizes.Clear();

            if (payload.Directories is not null)
            {
                foreach (var relDir in payload.Directories)
                {
                    string? target = ResolveSafePathLocked(relDir);
                    if (target is null) continue;
                    try { Directory.CreateDirectory(target); } catch { }
                }
            }

            if (payload.Files is not null)
            {
                foreach (var entry in payload.Files)
                {
                    string? target = ResolveSafePathLocked(entry.RelativePath);
                    if (target is null || entry.SizeBytes < 0) continue;

                    string? parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);

                    // Pre-create empty file so 0-byte files exist immediately even with no chunks
                    using (var fs = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.Read))
                    {
                    }
                    _filePaths[entry.Index] = target;
                    _expectedSizes[entry.Index] = entry.SizeBytes;
                }
            }

            if (payload.RootEntryNames is not null)
            {
                foreach (var rootName in payload.RootEntryNames)
                {
                    string? target = ResolveSafePathLocked(rootName);
                    if (target is not null && (File.Exists(target) || Directory.Exists(target)))
                        _activeRootNames.Add(target);
                }
            }
        }
    }

    public void HandleChunk(RemoteClipboardFileChunkMessage chunk)
    {
        if (string.IsNullOrWhiteSpace(chunk.BatchId) || chunk.DataLength <= 0 || chunk.Offset < 0)
            return;

        lock (_lock)
        {
            if (_disposed || !string.Equals(_activeBatchId, chunk.BatchId, StringComparison.Ordinal))
                return;
            if (!_filePaths.TryGetValue(chunk.FileIndex, out var targetPath))
                return;
            if (_expectedSizes.TryGetValue(chunk.FileIndex, out long expectedSize) &&
                chunk.Offset + chunk.DataLength > expectedSize)
                return;

            try
            {
                if (!_openStreams.TryGetValue(chunk.FileIndex, out var fs))
                {
                    fs = new FileStream(targetPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, RemoteClipboardFileTransfer.ChunkSize);
                    _openStreams[chunk.FileIndex] = fs;
                }
                fs.Position = chunk.Offset;
                fs.Write(chunk.Data, 0, chunk.DataLength);
            }
            catch { }
        }
    }

    public RemoteClipboardFilesReadyEventArgs? HandleComplete(RemoteClipboardFileBatchCompletePayload payload)
    {
        if (payload is null || string.IsNullOrWhiteSpace(payload.BatchId)) return null;

        lock (_lock)
        {
            if (_disposed || !string.Equals(_activeBatchId, payload.BatchId, StringComparison.Ordinal))
                return null;

            CloseActiveStreamsLocked();

            string? batchRoot = _activeBatchRootFull;
            string originNonce = _activeOriginNonce;
            var rootPaths = _activeRootNames
                .Where(p => File.Exists(p) || Directory.Exists(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            bool sizesOk = true;
            foreach (var kv in _expectedSizes)
            {
                if (!_filePaths.TryGetValue(kv.Key, out var path) || !File.Exists(path))
                {
                    sizesOk = false;
                    break;
                }
                if (new FileInfo(path).Length != kv.Value)
                {
                    sizesOk = false;
                    break;
                }
            }

            _activeBatchId = null;
            _activeBatchRootFull = null;
            _filePaths.Clear();
            _expectedSizes.Clear();
            _activeRootNames.Clear();

            if (!payload.Success || !sizesOk || rootPaths.Count == 0 || string.IsNullOrEmpty(batchRoot))
            {
                if (!string.IsNullOrEmpty(batchRoot))
                {
                    try { Directory.Delete(batchRoot, recursive: true); } catch { }
                }
                return null;
            }

            return new RemoteClipboardFilesReadyEventArgs(rootPaths, originNonce, batchRoot!);
        }
    }

    public static string? SanitizeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        string normalized = relativePath!.Replace('\\', '/').Trim();
        if (normalized.StartsWith("/", StringComparison.Ordinal) || normalized.Contains(":"))
            return null;

        var parts = normalized.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        var safeParts = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part == "." || part == "..") return null;
            string cleaned = SanitizeSegment(part);
            if (string.IsNullOrEmpty(cleaned) || cleaned == "." || cleaned == "..") return null;
            safeParts.Add(cleaned);
        }

        return string.Join(Path.DirectorySeparatorChar.ToString(), safeParts);
    }

    private static string SanitizeSegment(string segment)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = segment.Trim().ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0)
                chars[i] = '_';
        }
        return new string(chars).TrimEnd(' ', '.');
    }

    private string? ResolveSafePathLocked(string? relativePath)
    {
        if (string.IsNullOrEmpty(_activeBatchRootFull)) return null;
        string? sanitized = SanitizeRelativePath(relativePath);
        if (sanitized is null) return null;

        string candidate;
        try { candidate = Path.GetFullPath(Path.Combine(_activeBatchRootFull, sanitized)); }
        catch { return null; }

        string rootPrefix = _activeBatchRootFull!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ? candidate : null;
    }

    private void CloseActiveStreamsLocked()
    {
        foreach (var fs in _openStreams.Values)
        {
            try { fs.Flush(); } catch { }
            try { fs.Dispose(); } catch { }
        }
        _openStreams.Clear();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CloseActiveStreamsLocked();
        }
    }
}
