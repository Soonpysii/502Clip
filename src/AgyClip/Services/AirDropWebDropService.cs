using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AgyClip.Services;

public sealed class WebDropSharedFile
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public long Size { get; set; }
    public long AddedAtUnixMs { get; set; }
    public int DownloadedCount { get; set; }
    public long LastDownloadedAtUnixMs { get; set; }
}

public sealed class WebDropTransferProgress
{
    public bool IsUploadFromPhone { get; set; }
    public string FileName { get; set; } = string.Empty;
    public long BytesTransferred { get; set; }
    public long TotalBytes { get; set; }
    public double SpeedBytesPerSec { get; set; }
    public bool IsCompleted { get; set; }
    public bool IsFailed { get; set; }
    public double Progress => TotalBytes <= 0
        ? (IsCompleted ? 1.0 : 0.0)
        : Math.Min(1.0, (double)BytesTransferred / TotalBytes);
}

public sealed class WebDropReceivedItem
{
    public string Id { get; set; } = string.Empty;
    public bool IsText { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? FilePath { get; set; }
    public string? TextContent { get; set; }
    public long Size { get; set; }
    public string TimeText { get; set; } = string.Empty;
}

/// <summary>
/// Lightweight raw-TCP HTTP/1.1 server for zero-app phone QR Web Drop over LAN.
/// Requires no HttpListener URLACL reservations, no admin rights, and no external packages.
/// </summary>
public sealed class AirDropWebDropService : IDisposable
{
    private const int IoBufferSize = 128 * 1024;
    private const int MaxHeaderBytes = 32 * 1024;
    private const int MaxTextBytes = 1024 * 1024;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailable,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    private readonly object _lifecycleLock = new();
    private readonly object _sharedLock = new();
    private readonly List<WebDropSharedFile> _sharedFiles = new();
    private readonly List<WebDropReceivedItem> _receivedItems = new();
    private readonly ConcurrentDictionary<Socket, byte> _activeClients = new();
    private Socket? _listener;
    private Thread? _acceptThread;
    private CancellationTokenSource? _cts;
    private int _listeningPort;
    private int _activeTransfers;
    private int _wasTransferActive;
    private bool _disposed;

    private string _deviceName = Environment.MachineName;
    private string _saveDirectory = string.Empty;
    private string _token = string.Empty;
    private string _sharedClipboardText = string.Empty;
    private long _clipboardUpdatedAtUnixMs;

    public bool IsRunning => _cts is not null;
    public int ListeningPort => _listeningPort;
    public string Token => _token;
    public bool HasActiveTransfer => Volatile.Read(ref _activeTransfers) > 0;

    public string SharedClipboardText
    {
        get { lock (_sharedLock) return _sharedClipboardText; }
    }

    public event Action<bool>? TransferActivityChanged;
    public event Action<WebDropTransferProgress>? TransferProgressChanged;
    public event Action<string, long>? FileReceived;
    public event Action<string>? ClipboardTextReceived;
    public event Action<string, long>? FileDownloaded;
    public event Action? SharedItemsChanged;
    public event Action? ReceivedItemsChanged;

    public Func<IReadOnlyList<AgyClip.Models.AirDropEndpointInfo>>? LocalEndpointsProvider { get; set; }

    public void UpdateConfig(string? deviceName, string? saveDirectory)
    {
        if (!string.IsNullOrWhiteSpace(deviceName))
            _deviceName = deviceName!.Trim();
        if (!string.IsNullOrWhiteSpace(saveDirectory))
            _saveDirectory = saveDirectory!.Trim();
    }

    public int Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(AirDropWebDropService));
            if (_cts is not null) return _listeningPort;

            if (string.IsNullOrWhiteSpace(_saveDirectory))
            {
                _saveDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Downloads",
                    "502Clip");
            }

            _token = Guid.NewGuid().ToString("N").Substring(0, 12);
            _cts = new CancellationTokenSource();

            Socket? bound = null;
            int chosenPort = 0;
            for (int port = AirDropConstants.WebDropDefaultPort; port <= AirDropConstants.WebDropMaxPort; port++)
            {
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    sock.ExclusiveAddressUse = true;
                    sock.Bind(new IPEndPoint(IPAddress.Any, port));
                    sock.Listen(32);
                    bound = sock;
                    chosenPort = port;
                    break;
                }
                catch (SocketException)
                {
                    try { sock.Close(); } catch { }
                }
            }

            if (bound is null)
            {
                _cts.Dispose();
                _cts = null;
                throw new InvalidOperationException($"No available TCP port in range {AirDropConstants.WebDropDefaultPort}-{AirDropConstants.WebDropMaxPort}.");
            }

            _listener = bound;
            _listeningPort = chosenPort;
            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "502ClipWebDropHttp" };
            _acceptThread.Start();
            return chosenPort;
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Socket? listener;
        lock (_lifecycleLock)
        {
            cts = _cts;
            listener = _listener;
            _cts = null;
            _listener = null;
            _listeningPort = 0;
            _token = string.Empty;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }
        if (listener is not null)
        {
            try { listener.Close(); } catch { }
            try { listener.Dispose(); } catch { }
        }

        foreach (var kv in _activeClients)
        {
            try { kv.Key.Close(); } catch { }
            _activeClients.TryRemove(kv.Key, out _);
        }

        cts?.Dispose();
        lock (_sharedLock) _receivedItems.Clear();
        Interlocked.Exchange(ref _activeTransfers, 0);
        NotifyTransferActivity();
        ReceivedItemsChanged?.Invoke();
    }

    public IReadOnlyList<WebDropReceivedItem> GetReceivedItems()
    {
        lock (_sharedLock) return _receivedItems.ToList();
    }

    private void RecordReceivedItem(WebDropReceivedItem item)
    {
        lock (_sharedLock)
        {
            _receivedItems.Insert(0, item);
            if (_receivedItems.Count > 20)
                _receivedItems.RemoveAt(_receivedItems.Count - 1);
        }
        try { ReceivedItemsChanged?.Invoke(); } catch { }
    }

    private void RaiseTransferProgress(WebDropTransferProgress progress)
    {
        try { TransferProgressChanged?.Invoke(progress); } catch { }
    }

    public string BuildUrl(string ip)
    {
        string host = string.IsNullOrWhiteSpace(ip) ? "127.0.0.1" : ip.Trim();
        return $"http://{host}:{_listeningPort}/?t={_token}";
    }

    public IReadOnlyList<WebDropSharedFile> GetSharedFiles()
    {
        lock (_sharedLock) return _sharedFiles.ToList();
    }

    public int AddSharedFiles(IEnumerable<string>? paths)
    {
        if (paths is null) return 0;
        int added = 0;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_sharedLock)
        {
            foreach (var raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string full;
                try { full = Path.GetFullPath(raw); } catch { continue; }
                if (!File.Exists(full)) continue;
                try
                {
                    var fi = new FileInfo(full);
                    var existing = _sharedFiles.FirstOrDefault(f => string.Equals(f.FilePath, full, StringComparison.OrdinalIgnoreCase));
                    if (existing is not null)
                    {
                        existing.Size = fi.Length;
                        existing.AddedAtUnixMs = now;
                        added++;
                        continue;
                    }
                    _sharedFiles.Add(new WebDropSharedFile
                    {
                        Id = Guid.NewGuid().ToString("N").Substring(0, 10),
                        Name = fi.Name,
                        FilePath = full,
                        Size = fi.Length,
                        AddedAtUnixMs = now
                    });
                    added++;
                }
                catch { }
            }
        }
        if (added > 0) SharedItemsChanged?.Invoke();
        return added;
    }

    public bool RemoveSharedItem(string id)
    {
        bool removed;
        lock (_sharedLock)
        {
            removed = _sharedFiles.RemoveAll(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase)) > 0;
        }
        if (removed) SharedItemsChanged?.Invoke();
        return removed;
    }

    public void ClearSharedFiles()
    {
        bool hadAny;
        lock (_sharedLock)
        {
            hadAny = _sharedFiles.Count > 0;
            _sharedFiles.Clear();
        }
        if (hadAny) SharedItemsChanged?.Invoke();
    }

    public void SetSharedClipboardText(string? text)
    {
        lock (_sharedLock)
        {
            _sharedClipboardText = text ?? string.Empty;
            _clipboardUpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        SharedItemsChanged?.Invoke();
    }

    private void BeginTransfer()
    {
        Interlocked.Increment(ref _activeTransfers);
        NotifyTransferActivity();
    }

    private void EndTransfer()
    {
        if (Interlocked.Decrement(ref _activeTransfers) < 0)
            Interlocked.Exchange(ref _activeTransfers, 0);
        NotifyTransferActivity();
    }

    private void NotifyTransferActivity()
    {
        int cur = HasActiveTransfer ? 1 : 0;
        if (Interlocked.Exchange(ref _wasTransferActive, cur) != cur)
        {
            try { TransferActivityChanged?.Invoke(cur != 0); } catch { }
        }
    }

    private void AcceptLoop()
    {
        while (true)
        {
            var listener = _listener;
            var cts = _cts;
            if (listener is null || cts is null || cts.IsCancellationRequested) break;

            Socket? client = null;
            try
            {
                client = listener.Accept();
            }
            catch (SocketException)
            {
                if (cts.IsCancellationRequested) break;
                continue;
            }
            catch
            {
                break;
            }

            if (client is null) continue;
            var captured = client;
            _ = Task.Run(() => HandleConnectionAsync(captured, cts.Token));
        }
    }

    private async Task HandleConnectionAsync(Socket socket, CancellationToken ct)
    {
        _activeClients[socket] = 1;
        try
        {
            var localAddr = (socket.LocalEndPoint as IPEndPoint)?.Address;
            if (localAddr is not null && !IPAddress.IsLoopback(localAddr))
            {
                if (AirDropDiscoveryService.IsNonLanIpv4(localAddr))
                {
                    try { socket.Close(); } catch { }
                    return;
                }
                int ifIndex = AirDropDiscoveryService.ResolveInterfaceIndexForLocalIp(localAddr, LocalEndpointsProvider?.Invoke());
                AirDropFraming.TryPinSocketToInterface(socket, ifIndex);
            }

            try { socket.NoDelay = true; } catch { }
            try { socket.SendBufferSize = IoBufferSize; } catch { }
            try { socket.ReceiveBufferSize = IoBufferSize; } catch { }
            try { socket.SendTimeout = 60000; } catch { }
            try { socket.ReceiveTimeout = 60000; } catch { }

            using (socket)
            using (AirDropFraming.BindSocketCancellation(socket, ct))
            using (var stream = new NetworkStream(socket, ownsSocket: false))
            {
                var req = await ReadHttpRequestHeadAsync(stream, ct).ConfigureAwait(false);
                if (req is null) return;

                SplitTarget(req.Target, out string path, out var query);
                if (string.Equals(path, "/favicon.ico", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(stream, 204, "No Content", "text/plain", Array.Empty<byte>(), null, ct).ConfigureAwait(false);
                    return;
                }

                string expectedToken = _token;
                string? providedToken = null;
                if (!req.Headers.TryGetValue("X-502Clip-Token", out providedToken) || string.IsNullOrEmpty(providedToken))
                    query.TryGetValue("t", out providedToken);

                if (string.IsNullOrEmpty(expectedToken) || !string.Equals(expectedToken, providedToken, StringComparison.Ordinal))
                {
                    await WriteTextResponseAsync(stream, 403, "Forbidden", "Forbidden", ct).ConfigureAwait(false);
                    return;
                }

                if (req.Method == "GET" && path == "/")
                {
                    bool isEn = string.Equals(AppLocalization.CurrentLanguage, AppLocalization.EnUs, StringComparison.OrdinalIgnoreCase);
                    byte[] html = AirDropConstants.Utf8NoBom.GetBytes(BuildMobileHtml(expectedToken, _deviceName, isEn));
                    await WriteResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", html,
                        new[] { "Cache-Control: no-store" }, ct).ConfigureAwait(false);
                    return;
                }

                if (req.Method == "GET" && string.Equals(path, "/api/state", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleGetStateAsync(stream, ct).ConfigureAwait(false);
                    return;
                }

                if (req.Method == "POST" && string.Equals(path, "/api/upload", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleUploadAsync(stream, req, query, ct).ConfigureAwait(false);
                    return;
                }

                if (req.Method == "POST" && string.Equals(path, "/api/text", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleTextAsync(stream, req, ct).ConfigureAwait(false);
                    return;
                }

                if ((req.Method == "GET" || req.Method == "HEAD") &&
                    path.StartsWith("/api/download/", StringComparison.OrdinalIgnoreCase))
                {
                    string id = path.Substring("/api/download/".Length).Trim('/');
                    await HandleDownloadAsync(stream, req, id, req.Method == "HEAD", ct).ConfigureAwait(false);
                    return;
                }

                await WriteTextResponseAsync(stream, 404, "Not Found", "Not Found", ct).ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            _activeClients.TryRemove(socket, out _);
        }
    }

    private async Task HandleGetStateAsync(NetworkStream stream, CancellationToken ct)
    {
        object payload;
        lock (_sharedLock)
        {
            payload = new
            {
                deviceName = _deviceName,
                files = _sharedFiles.Select(f => new
                {
                    id = f.Id,
                    name = f.Name,
                    size = f.Size,
                    addedAt = f.AddedAtUnixMs,
                    downloadedCount = f.DownloadedCount,
                    lastDownloadedAt = f.LastDownloadedAtUnixMs
                }).ToList(),
                clipboardText = _sharedClipboardText,
                clipboardUpdatedAt = _clipboardUpdatedAtUnixMs
            };
        }
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload);
        await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json,
            new[] { "Cache-Control: no-store" }, ct).ConfigureAwait(false);
    }

    private async Task HandleUploadAsync(
        NetworkStream stream,
        HttpRequestHead req,
        Dictionary<string, string> query,
        CancellationToken ct)
    {
        if (req.Headers.TryGetValue("Transfer-Encoding", out var te) &&
            te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            await WriteTextResponseAsync(stream, 411, "Length Required", "Content-Length required", ct).ConfigureAwait(false);
            return;
        }

        if (!req.Headers.TryGetValue("Content-Length", out var lenStr) ||
            !long.TryParse(lenStr.Trim(), out long contentLength) ||
            contentLength < 0)
        {
            await WriteTextResponseAsync(stream, 411, "Length Required", "Invalid Content-Length", ct).ConfigureAwait(false);
            return;
        }

        string rawName = "upload.bin";
        if (query.TryGetValue("name", out var qName) && !string.IsNullOrWhiteSpace(qName))
            rawName = qName;
        else if (req.Headers.TryGetValue("X-File-Name", out var hName) && !string.IsNullOrWhiteSpace(hName))
            rawName = Uri.UnescapeDataString(hName);

        string saveDir = string.IsNullOrWhiteSpace(_saveDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "502Clip")
            : _saveDirectory;
        Directory.CreateDirectory(saveDir);

        if (contentLength > 0 && !HasSufficientDiskSpace(saveDir, contentLength))
        {
            await WriteTextResponseAsync(stream, 507, "Insufficient Storage", "Insufficient disk space", ct).ConfigureAwait(false);
            return;
        }

        if (req.Headers.TryGetValue("Expect", out var expect) &&
            expect.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            byte[] cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await stream.WriteAsync(cont, 0, cont.Length, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        string target = SafePathSanitizer.ResolveSafePath(saveDir, rawName);
        target = SafePathSanitizer.EnsureUniquePath(target);
        string displayName = Path.GetFileName(target);
        string partPath = $"{target}.{Guid.NewGuid():N}{AirDropConstants.PartFileExtension}";
        byte[] buffer = new byte[IoBufferSize];
        long written = 0;
        var sw = Stopwatch.StartNew();
        var estimator = new AirDropSpeedEstimator();
        long lastEmitTick = Stopwatch.GetTimestamp();

        BeginTransfer();
        RaiseTransferProgress(new WebDropTransferProgress
        {
            IsUploadFromPhone = true,
            FileName = displayName,
            BytesTransferred = 0,
            TotalBytes = contentLength
        });
        try
        {
            using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, IoBufferSize, FileOptions.None))
            {
                int leftoverOffset = req.LeftoverOffset;
                int leftoverCount = req.LeftoverLength;
                while (written < contentLength)
                {
                    ct.ThrowIfCancellationRequested();
                    long remaining = contentLength - written;
                    if (leftoverCount > 0)
                    {
                        int take = (int)Math.Min(remaining, leftoverCount);
                        fs.Write(req.LeftoverBuffer, leftoverOffset, take);
                        leftoverOffset += take;
                        leftoverCount -= take;
                        written += take;
                    }
                    else
                    {
                        int want = (int)Math.Min(buffer.Length, remaining);
                        int n = await stream.ReadAsync(buffer, 0, want, ct).ConfigureAwait(false);
                        if (n <= 0) throw new EndOfStreamException("Upload disconnected before completion.");
                        fs.Write(buffer, 0, n);
                        written += n;
                    }

                    long nowTick = Stopwatch.GetTimestamp();
                    if ((nowTick - lastEmitTick) / (double)Stopwatch.Frequency >= 0.15)
                    {
                        lastEmitTick = nowTick;
                        RaiseTransferProgress(new WebDropTransferProgress
                        {
                            IsUploadFromPhone = true,
                            FileName = displayName,
                            BytesTransferred = written,
                            TotalBytes = contentLength,
                            SpeedBytesPerSec = estimator.Update(sw.Elapsed.TotalSeconds, written)
                        });
                    }
                }
                fs.Flush();
            }

            lock (AirDropTransferServer.FinalizeSync)
            {
                if (File.Exists(target) || Directory.Exists(target))
                    target = SafePathSanitizer.EnsureUniquePath(target);
                File.Move(partPath, target);
            }

            displayName = Path.GetFileName(target);
            sw.Stop();
            double avgSpeed = sw.Elapsed.TotalSeconds > 0.001 ? written / sw.Elapsed.TotalSeconds : 0;
            RaiseTransferProgress(new WebDropTransferProgress
            {
                IsUploadFromPhone = true,
                FileName = displayName,
                BytesTransferred = written,
                TotalBytes = Math.Max(written, contentLength),
                SpeedBytesPerSec = avgSpeed,
                IsCompleted = true
            });
            RecordReceivedItem(new WebDropReceivedItem
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 10),
                IsText = false,
                Title = displayName,
                FilePath = target,
                Size = written,
                TimeText = DateTime.Now.ToString("HH:mm")
            });
            FileReceived?.Invoke(target, written);
            byte[] resp = JsonSerializer.SerializeToUtf8Bytes(new
            {
                ok = true,
                name = displayName,
                size = written
            });
            await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", resp, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TryDeleteFile(partPath);
            RaiseTransferProgress(new WebDropTransferProgress
            {
                IsUploadFromPhone = true,
                FileName = displayName,
                BytesTransferred = written,
                TotalBytes = contentLength,
                IsFailed = true
            });
            try { await WriteTextResponseAsync(stream, 500, "Internal Server Error", ex.Message, ct).ConfigureAwait(false); } catch { }
        }
        finally
        {
            EndTransfer();
        }
    }

    private async Task HandleTextAsync(NetworkStream stream, HttpRequestHead req, CancellationToken ct)
    {
        if (!req.Headers.TryGetValue("Content-Length", out var lenStr) ||
            !int.TryParse(lenStr.Trim(), out int contentLength) ||
            contentLength < 0)
        {
            await WriteTextResponseAsync(stream, 411, "Length Required", "Invalid Content-Length", ct).ConfigureAwait(false);
            return;
        }
        if (contentLength > MaxTextBytes)
        {
            await WriteTextResponseAsync(stream, 413, "Payload Too Large", "Text exceeds 1 MB", ct).ConfigureAwait(false);
            return;
        }

        if (req.Headers.TryGetValue("Expect", out var expect) &&
            expect.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            byte[] cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await stream.WriteAsync(cont, 0, cont.Length, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        byte[] body = new byte[contentLength];
        int read = 0;
        if (req.LeftoverLength > 0)
        {
            int take = Math.Min(contentLength, req.LeftoverLength);
            Buffer.BlockCopy(req.LeftoverBuffer, req.LeftoverOffset, body, 0, take);
            read = take;
        }
        while (read < contentLength)
        {
            int n = await stream.ReadAsync(body, read, contentLength - read, ct).ConfigureAwait(false);
            if (n <= 0) throw new EndOfStreamException("Connection closed while reading text.");
            read += n;
        }

        string text = AirDropConstants.Utf8NoBom.GetString(body);
        string preview = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (preview.Length > 40) preview = preview.Substring(0, 40) + "…";
        RecordReceivedItem(new WebDropReceivedItem
        {
            Id = Guid.NewGuid().ToString("N").Substring(0, 10),
            IsText = true,
            Title = preview,
            TextContent = text,
            Size = text.Length,
            TimeText = DateTime.Now.ToString("HH:mm")
        });
        ClipboardTextReceived?.Invoke(text);
        byte[] resp = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, length = text.Length });
        await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", resp, null, ct).ConfigureAwait(false);
    }

    private async Task HandleDownloadAsync(NetworkStream stream, HttpRequestHead req, string id, bool headOnly, CancellationToken ct)
    {
        WebDropSharedFile? entry;
        lock (_sharedLock)
            entry = _sharedFiles.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));

        if (entry is null || !File.Exists(entry.FilePath))
        {
            await WriteTextResponseAsync(stream, 404, "Not Found", "File not found", ct).ConfigureAwait(false);
            return;
        }

        var fi = new FileInfo(entry.FilePath);
        long total = fi.Length;
        long start = 0;
        long end = total > 0 ? total - 1 : 0;
        bool isPartial = false;

        if (total > 0 && req.Headers.TryGetValue("Range", out var rangeHeader) &&
            !TryParseSingleRange(rangeHeader, total, out start, out end, out isPartial))
        {
            await WriteResponseAsync(stream, 416, "Range Not Satisfiable", "text/plain", Array.Empty<byte>(),
                new[] { $"Content-Range: bytes */{total}" }, ct).ConfigureAwait(false);
            return;
        }

        long length = total == 0 ? 0 : (end - start + 1);
        string asciiName = BuildAsciiFallbackName(entry.Name);
        string utf8Name = Uri.EscapeDataString(entry.Name);
        var extra = new List<string>
        {
            "Accept-Ranges: bytes",
            $"Content-Disposition: attachment; filename=\"{asciiName}\"; filename*=UTF-8''{utf8Name}",
            "Cache-Control: no-store"
        };
        if (isPartial)
            extra.Add($"Content-Range: bytes {start}-{end}/{total}");

        int statusCode = isPartial ? 206 : 200;
        string reason = isPartial ? "Partial Content" : "OK";
        byte[] head = BuildResponseHeader(statusCode, reason, "application/octet-stream", length, extra);
        await stream.WriteAsync(head, 0, head.Length, ct).ConfigureAwait(false);
        if (headOnly || length == 0)
        {
            await stream.FlushAsync(ct).ConfigureAwait(false);
            if (!headOnly && length == 0 && (!isPartial || total == 0))
                MarkDownloadCompleted(entry, total);
            return;
        }

        BeginTransfer();
        long sent = 0;
        var sw = Stopwatch.StartNew();
        var estimator = new AirDropSpeedEstimator();
        long lastEmitTick = Stopwatch.GetTimestamp();
        try
        {
            byte[] buffer = new byte[IoBufferSize];
            long remaining = length;
            using (var fs = new FileStream(entry.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, IoBufferSize, FileOptions.SequentialScan))
            {
                if (start > 0) fs.Seek(start, SeekOrigin.Begin);
                while (remaining > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int want = (int)Math.Min(buffer.Length, remaining);
                    int n = fs.Read(buffer, 0, want);
                    if (n <= 0) break;
                    await stream.WriteAsync(buffer, 0, n, ct).ConfigureAwait(false);
                    remaining -= n;
                    sent += n;

                    long nowTick = Stopwatch.GetTimestamp();
                    if ((nowTick - lastEmitTick) / (double)Stopwatch.Frequency >= 0.15)
                    {
                        lastEmitTick = nowTick;
                        RaiseTransferProgress(new WebDropTransferProgress
                        {
                            IsUploadFromPhone = false,
                            FileName = entry.Name,
                            BytesTransferred = sent,
                            TotalBytes = length,
                            SpeedBytesPerSec = estimator.Update(sw.Elapsed.TotalSeconds, sent)
                        });
                    }
                }
            }
            await stream.FlushAsync(ct).ConfigureAwait(false);
            if (remaining == 0 && (!isPartial || end == total - 1))
            {
                sw.Stop();
                double avgSpeed = sw.Elapsed.TotalSeconds > 0.001 ? sent / sw.Elapsed.TotalSeconds : 0;
                RaiseTransferProgress(new WebDropTransferProgress
                {
                    IsUploadFromPhone = false,
                    FileName = entry.Name,
                    BytesTransferred = sent,
                    TotalBytes = length,
                    SpeedBytesPerSec = avgSpeed,
                    IsCompleted = true
                });
                MarkDownloadCompleted(entry, total);
            }
        }
        catch
        {
            RaiseTransferProgress(new WebDropTransferProgress
            {
                IsUploadFromPhone = false,
                FileName = entry.Name,
                BytesTransferred = sent,
                TotalBytes = length,
                IsFailed = true
            });
            throw;
        }
        finally
        {
            EndTransfer();
        }
    }

    private void MarkDownloadCompleted(WebDropSharedFile entry, long total)
    {
        bool notify = false;
        lock (_sharedLock)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - entry.LastDownloadedAtUnixMs >= 1500)
            {
                entry.DownloadedCount++;
                entry.LastDownloadedAtUnixMs = now;
                notify = true;
            }
        }
        if (notify)
        {
            SharedItemsChanged?.Invoke();
            FileDownloaded?.Invoke(entry.FilePath, total);
        }
    }

    private static bool TryParseSingleRange(string header, long total, out long start, out long end, out bool isPartial)
    {
        start = 0;
        end = total - 1;
        isPartial = false;

        if (string.IsNullOrWhiteSpace(header)) return true;
        string h = header.Trim();
        if (!h.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return true;
        string spec = h.Substring(6).Trim();
        int comma = spec.IndexOf(',');
        if (comma >= 0) spec = spec.Substring(0, comma).Trim();
        int dash = spec.IndexOf('-');
        if (dash < 0) return false;

        string sPart = spec.Substring(0, dash).Trim();
        string ePart = spec.Substring(dash + 1).Trim();

        if (sPart.Length == 0 && ePart.Length == 0) return false;
        if (sPart.Length == 0)
        {
            if (!long.TryParse(ePart, out long suffix) || suffix <= 0) return false;
            start = Math.Max(0, total - suffix);
            end = total - 1;
            isPartial = true;
            return true;
        }
        if (!long.TryParse(sPart, out start) || start < 0 || start >= total) return false;
        if (ePart.Length == 0)
        {
            end = total - 1;
        }
        else
        {
            if (!long.TryParse(ePart, out end) || end < start) return false;
            if (end >= total) end = total - 1;
        }
        isPartial = true;
        return true;
    }

    private sealed class HttpRequestHead
    {
        public string Method = string.Empty;
        public string Target = string.Empty;
        public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
        public byte[] LeftoverBuffer = Array.Empty<byte>();
        public int LeftoverOffset;
        public int LeftoverLength;
    }

    private static async Task<HttpRequestHead?> ReadHttpRequestHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buf = new byte[MaxHeaderBytes];
        int total = 0;
        int headerEnd = -1;

        while (total < buf.Length)
        {
            int n = await stream.ReadAsync(buf, total, buf.Length - total, ct).ConfigureAwait(false);
            if (n <= 0) return null;
            int searchFrom = Math.Max(0, total - 3);
            total += n;
            headerEnd = IndexOfHeaderEnd(buf, searchFrom, total);
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return null;

        string headStr = Encoding.ASCII.GetString(buf, 0, headerEnd);
        string[] lines = headStr.Split(new[] { "\r\n" }, StringSplitOptions.None);
        if (lines.Length == 0) return null;

        string[] reqLine = lines[0].Split(' ');
        if (reqLine.Length < 2) return null;

        var head = new HttpRequestHead
        {
            Method = reqLine[0].Trim().ToUpperInvariant(),
            Target = reqLine[1].Trim(),
            LeftoverBuffer = buf,
            LeftoverOffset = headerEnd + 4,
            LeftoverLength = total - (headerEnd + 4)
        };

        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string key = lines[i].Substring(0, colon).Trim();
            string val = lines[i].Substring(colon + 1).Trim();
            head.Headers[key] = val;
        }
        return head;
    }

    private static int IndexOfHeaderEnd(byte[] buf, int start, int length)
    {
        for (int i = start; i <= length - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static void SplitTarget(string target, out string path, out Dictionary<string, string> query)
    {
        query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int q = target.IndexOf('?');
        if (q < 0)
        {
            path = target;
            return;
        }
        path = target.Substring(0, q);
        string qs = target.Substring(q + 1);
        foreach (var pair in qs.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq < 0) continue;
            string k = Uri.UnescapeDataString(pair.Substring(0, eq).Replace('+', ' '));
            string v = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
            query[k] = v;
        }
    }

    private static byte[] BuildResponseHeader(
        int statusCode,
        string reason,
        string contentType,
        long contentLength,
        IEnumerable<string>? extraHeaders)
    {
        var sb = new StringBuilder(256);
        sb.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(reason).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(contentLength).Append("\r\n");
        if (extraHeaders is not null)
        {
            foreach (var h in extraHeaders)
                sb.Append(h).Append("\r\n");
        }
        sb.Append("Connection: close\r\n\r\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        byte[] body,
        IEnumerable<string>? extraHeaders,
        CancellationToken ct)
    {
        byte[] head = BuildResponseHeader(statusCode, reason, contentType, body.Length, extraHeaders);
        await stream.WriteAsync(head, 0, head.Length, ct).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body, 0, body.Length, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static Task WriteTextResponseAsync(NetworkStream stream, int statusCode, string reason, string text, CancellationToken ct) =>
        WriteResponseAsync(stream, statusCode, reason, "text/plain; charset=utf-8", AirDropConstants.Utf8NoBom.GetBytes(text), null, ct);

    private static string BuildAsciiFallbackName(string fileName)
    {
        var sb = new StringBuilder(fileName.Length);
        foreach (char c in fileName)
        {
            if (c >= 32 && c <= 126 && c != '"' && c != '\\' && c != ';') sb.Append(c);
            else sb.Append('_');
        }
        return sb.Length == 0 ? "file.bin" : sb.ToString();
    }

    private static bool HasSufficientDiskSpace(string directory, long requiredBytes)
    {
        try
        {
            if (GetDiskFreeSpaceEx(directory, out ulong freeBytes, out _, out _))
                return freeBytes >= (ulong)requiredBytes;
        }
        catch { }
        return true;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string BuildMobileHtml(string token, string deviceName, bool isEn)
    {
        string safeName = WebUtility.HtmlEncode(deviceName);
        string safeTok = WebUtility.HtmlEncode(token);
        string tSub = isEn ? "LAN Direct Transfer · No App Required" : "局域网直连互传 · 无需安装 App";
        string tSendTitle = isEn ? "Send Files / Photos to PC" : "发文件 / 照片给电脑";
        string tPick = isEn ? "Choose Files" : "选择文件 / 相册";
        string tTextTitle = isEn ? "Send Text to PC Clipboard" : "发文字到电脑剪贴板";
        string tTextPh = isEn ? "Paste or type text…" : "输入或粘贴要发送到电脑的文字…";
        string tSendText = isEn ? "Send Text" : "发送到电脑";
        string tRecvTitle = isEn ? "Shared from PC" : "电脑共享给你";
        string tEmpty = isEn ? "No files shared yet" : "电脑暂未共享文件";
        string tClipLabel = isEn ? "Shared Clipboard" : "电脑剪贴板";
        string tCopy = isEn ? "Copy" : "复制";
        string tCopyNow = isEn ? "Copy Now" : "一键复制";
        string tCopied = isEn ? "Copied" : "已复制";
        string tSent = isEn ? "Sent to PC" : "已发送到电脑";
        string tDone = isEn ? "Done" : "完成";
        string tFail = isEn ? "Failed" : "失败";
        string tUploading = isEn ? "Uploading" : "上传中";
        string tDownload = isEn ? "Download" : "下载";
        string tDownloading = isEn ? "Downloading…" : "下载中…";
        string tDownloaded = isEn ? "✓ Downloaded" : "✓ 已下载";
        string tNewFileTag = isEn ? "NEW" : "新";
        string tGoDownload = isEn ? "View" : "去下载";
        string tArrivedOne = isEn ? "New file from PC" : "电脑发来 1 个新文件";
        string tArrivedMany = isEn ? "New files from PC" : "电脑发来新文件";
        string tArrivedClip = isEn ? "New clipboard text from PC" : "电脑发来新剪贴板文本";
        string tDlDoneTitle = isEn ? "✓ Download Complete" : "✓ 下载完成";
        string tDlDoneSub = isEn ? "Saved to your phone" : "已保存到手机";
        string tUpDoneTitle = isEn ? "✓ Sent to PC" : "✓ 已发送到电脑";
        string tFilesUnit = isEn ? " file(s)" : " 个文件";

        return $$"""
<!doctype html>
<html lang="{{(isEn ? "en" : "zh-CN")}}">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no">
<title>502Clip · {{safeName}}</title>
<style>
:root{--bg:#f4f5f7;--card:#fff;--text:#18181b;--muted:#71717a;--line:#e4e4e7;--accent:#f97316;--ok:#16a34a}
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
body{margin:0;padding:16px;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif;background:var(--bg);color:var(--text)}
.wrap{max-width:520px;margin:0 auto}
.hd{padding:6px 2px 14px}
.hd h1{margin:0;font-size:20px;font-weight:700;display:flex;align-items:center;gap:8px}
.dot{width:10px;height:10px;border-radius:50%;background:var(--accent);display:inline-block}
.hd p{margin:4px 0 0;font-size:12.5px;color:var(--muted)}
.card{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:14px;margin-bottom:12px;transition:box-shadow .25s,border-color .25s}
.card.flash{border-color:var(--accent);box-shadow:0 0 0 4px rgba(249,115,22,.18);animation:pulseCard 1.1s ease 2}
@keyframes pulseCard{0%,100%{box-shadow:0 0 0 0 rgba(249,115,22,.08)}50%{box-shadow:0 0 0 6px rgba(249,115,22,.24)} }
.ct{font-size:13.5px;font-weight:600;margin:0 0 10px;display:flex;align-items:center;justify-content:space-between;gap:8px}
.badge{display:none;padding:2px 8px;border-radius:999px;font-size:11px;font-weight:600;background:#fff7ed;color:var(--accent);border:1px solid #fed7aa}
.badge.show{display:inline-block}
.btn{display:flex;align-items:center;justify-content:center;width:100%;height:42px;border:none;border-radius:10px;background:var(--accent);color:#fff;font-size:14px;font-weight:600;cursor:pointer}
.btn.sec{background:#18181b}
.btn.ghost{background:#f4f4f5;color:var(--text);height:32px;width:auto;padding:0 12px;font-size:12.5px}
.btn.dl{background:var(--accent);color:#fff;height:34px;width:auto;min-width:68px;padding:0 14px;font-size:12.5px;border-radius:9px;text-decoration:none;flex-shrink:0}
.btn.dl.busy{background:#fb923c}
.btn.dl.done{background:#16a34a}
input[type=file]{display:none}
textarea{width:100%;min-height:76px;border:1px solid var(--line);border-radius:10px;padding:9px 10px;font-size:14px;font-family:inherit;resize:vertical;margin-bottom:8px;outline:none}
textarea:focus{border-color:var(--accent)}
.qitem{padding:8px 0;border-top:1px solid #f1f1f3;font-size:12.5px}
.qrow{display:flex;justify-content:space-between;gap:8px;margin-bottom:5px;align-items:center}
.qname{overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-weight:500}
.bar{height:5px;border-radius:4px;background:#f4f4f5;overflow:hidden}
.fill{height:100%;width:0;background:var(--accent);transition:width .12s linear}
.fitem{display:flex;align-items:center;justify-content:space-between;gap:10px;padding:10px 6px;margin:0 -6px;border-top:1px solid #f1f1f3;border-radius:8px}
.fitem.isnew{background:#fff7ed}
.finfo{min-width:0;flex:1}
.fname{font-size:13px;font-weight:600;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;display:flex;align-items:center;gap:6px}
.fmeta{font-size:11.5px;color:var(--muted);margin-top:3px;display:flex;align-items:center;gap:8px;flex-wrap:wrap}
.tag-new{display:inline-block;padding:1px 5px;border-radius:4px;font-size:10px;font-weight:700;background:var(--accent);color:#fff;flex-shrink:0}
.tag-ok{display:inline-block;padding:1px 6px;border-radius:999px;font-size:10.5px;font-weight:600;background:#dcfce7;color:#15803d}
.tag-busy{display:inline-block;padding:1px 6px;border-radius:999px;font-size:10.5px;font-weight:600;background:#ffedd5;color:#c2410c}
.clip{background:#fafafa;border:1px solid var(--line);border-radius:10px;padding:9px;margin-bottom:8px;transition:border-color .25s,box-shadow .25s}
.clip.flash{border-color:var(--accent);box-shadow:0 0 0 3px rgba(249,115,22,.18)}
.cliptxt{font-size:12.5px;white-space:pre-wrap;word-break:break-word;max-height:110px;overflow:auto;margin-bottom:6px}
.toast{position:fixed;left:50%;bottom:22px;transform:translateX(-50%);background:#18181b;color:#fff;padding:8px 14px;border-radius:999px;font-size:12.5px;opacity:0;pointer-events:none;transition:opacity .18s;z-index:990}
.toast.show{opacity:1}
.banner{position:fixed;top:12px;left:12px;right:12px;max-width:520px;margin:0 auto;border-radius:14px;padding:12px 13px;color:#fff;display:flex;align-items:center;gap:10px;z-index:999;box-shadow:0 12px 30px rgba(0,0,0,.22);transform:translateY(-140%);opacity:0;pointer-events:none;transition:transform .28s cubic-bezier(.22,1,.36,1),opacity .22s ease}
.banner.show{transform:translateY(0);opacity:1;pointer-events:auto}
.banner.arrived{background:#f97316}
.banner.ok{background:#16a34a}
.bbody{min-width:0;flex:1}
.btitle{font-size:13.5px;font-weight:700;line-height:1.25}
.bsub{font-size:12px;opacity:.92;margin-top:2px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.bact{border:none;border-radius:8px;background:rgba(255,255,255,.24);color:#fff;font-size:12px;font-weight:600;padding:6px 10px;cursor:pointer;white-space:nowrap;flex-shrink:0}
.bclose{border:none;background:transparent;color:#fff;font-size:20px;line-height:1;padding:0 2px;cursor:pointer;opacity:.88;flex-shrink:0}
.empty{font-size:12.5px;color:var(--muted);text-align:center;padding:10px 0}
</style>
</head>
<body>
<div id="banner" class="banner">
  <div class="bbody">
    <div id="btitle" class="btitle"></div>
    <div id="bsub" class="bsub"></div>
  </div>
  <button id="bact" class="bact" style="display:none"></button>
  <button class="bclose" onclick="hideBanner()" aria-label="Close">×</button>
</div>
<div class="wrap">
  <div class="hd">
    <h1><span class="dot"></span>{{safeName}}</h1>
    <p>{{tSub}}</p>
  </div>
  <div class="card">
    <div class="ct"><span>{{tSendTitle}}</span></div>
    <label class="btn" for="fileInput">{{tPick}}</label>
    <input id="fileInput" type="file" multiple>
    <div id="queue"></div>
  </div>
  <div class="card">
    <div class="ct"><span>{{tTextTitle}}</span></div>
    <textarea id="txt" placeholder="{{tTextPh}}"></textarea>
    <button class="btn sec" onclick="sendText()">{{tSendText}}</button>
  </div>
  <div id="recvCard" class="card">
    <div class="ct">
      <span>{{tRecvTitle}}</span>
      <span id="recvBadge" class="badge"></span>
    </div>
    <div id="clipBox"></div>
    <div id="filesBox" class="empty">{{tEmpty}}</div>
  </div>
</div>
<div id="toast" class="toast"></div>
<script>
const TOKEN={{JsonSerializer.Serialize(safeTok)}};
const T={
  copied: {{JsonSerializer.Serialize(tCopied)}},
  sent: {{JsonSerializer.Serialize(tSent)}},
  done: {{JsonSerializer.Serialize(tDone)}},
  fail: {{JsonSerializer.Serialize(tFail)}},
  uploading: {{JsonSerializer.Serialize(tUploading)}},
  empty: {{JsonSerializer.Serialize(tEmpty)}},
  clipLabel: {{JsonSerializer.Serialize(tClipLabel)}},
  copy: {{JsonSerializer.Serialize(tCopy)}},
  copyNow: {{JsonSerializer.Serialize(tCopyNow)}},
  download: {{JsonSerializer.Serialize(tDownload)}},
  downloading: {{JsonSerializer.Serialize(tDownloading)}},
  downloaded: {{JsonSerializer.Serialize(tDownloaded)}},
  newTag: {{JsonSerializer.Serialize(tNewFileTag)}},
  goDownload: {{JsonSerializer.Serialize(tGoDownload)}},
  arrivedOne: {{JsonSerializer.Serialize(tArrivedOne)}},
  arrivedMany: {{JsonSerializer.Serialize(tArrivedMany)}},
  arrivedClip: {{JsonSerializer.Serialize(tArrivedClip)}},
  dlDoneTitle: {{JsonSerializer.Serialize(tDlDoneTitle)}},
  dlDoneSub: {{JsonSerializer.Serialize(tDlDoneSub)}},
  upDoneTitle: {{JsonSerializer.Serialize(tUpDoneTitle)}},
  filesUnit: {{JsonSerializer.Serialize(tFilesUnit)}}
};
let lastClip='';
let lastClipAt=0;
let initialized=false;
const knownFiles=new Map();
const downloadingIds=new Set();
const newIds=new Set();
let lastStateSig='';
let lastData=null;
let bannerTimer=null;
let pollTimer=null;

function toast(m){const e=document.getElementById('toast');e.textContent=m;e.classList.add('show');clearTimeout(window._tt);window._tt=setTimeout(()=>e.classList.remove('show'),2000)}
function vibrate(){try{if(navigator.vibrate)navigator.vibrate([40,40,40]);}catch(e){} }
function showBanner(kind,title,sub,actionLabel,onAction){
  const el=document.getElementById('banner');
  el.className='banner '+kind+' show';
  document.getElementById('btitle').textContent=title||'';
  document.getElementById('bsub').textContent=sub||'';
  const btn=document.getElementById('bact');
  if(actionLabel&&onAction){
    btn.style.display='inline-block';
    btn.textContent=actionLabel;
    btn.onclick=()=>{hideBanner();onAction();};
  }else{
    btn.style.display='none';
    btn.onclick=null;
  }
  clearTimeout(bannerTimer);
  bannerTimer=setTimeout(hideBanner,7000);
  vibrate();
}
function hideBanner(){
  clearTimeout(bannerTimer);
  document.getElementById('banner').classList.remove('show');
}
function flashCard(id){
  const el=document.getElementById(id);
  if(!el)return;
  el.classList.remove('flash');
  void el.offsetWidth;
  el.classList.add('flash');
  try{el.scrollIntoView({behavior:'smooth',block:'start'});}catch{}
  setTimeout(()=>el.classList.remove('flash'),2400);
}
function fmtBytes(n){if(n<1024)return n+' B';if(n<1048576)return(n/1024).toFixed(1)+' KB';if(n<1073741824)return(n/1048576).toFixed(1)+' MB';return(n/1073741824).toFixed(2)+' GB'}
document.getElementById('fileInput').addEventListener('change',async e=>{
  const files=Array.from(e.target.files||[]);e.target.value='';
  for(const f of files)await uploadOne(f);
});
function uploadOne(file){
  return new Promise(resolve=>{
    const q=document.getElementById('queue');
    const row=document.createElement('div');row.className='qitem';
    const top=document.createElement('div');top.className='qrow';
    const nm=document.createElement('span');nm.className='qname';nm.textContent=file.name;
    const st=document.createElement('span');st.style.color='#71717a';st.style.whiteSpace='nowrap';st.textContent=T.uploading+'…';
    top.appendChild(nm);top.appendChild(st);
    const bar=document.createElement('div');bar.className='bar';
    const fill=document.createElement('div');fill.className='fill';bar.appendChild(fill);
    row.appendChild(top);row.appendChild(bar);q.prepend(row);
    const xhr=new XMLHttpRequest();const t0=Date.now();
    xhr.open('POST','/api/upload?t='+encodeURIComponent(TOKEN)+'&name='+encodeURIComponent(file.name),true);
    xhr.setRequestHeader('X-502Clip-Token',TOKEN);
    xhr.setRequestHeader('Content-Type','application/octet-stream');
    xhr.upload.onprogress=ev=>{
      if(!ev.lengthComputable)return;
      const pct=Math.min(100,Math.round(ev.loaded*100/ev.total));
      const dt=Math.max(0.2,(Date.now()-t0)/1000);
      const sp=ev.loaded/dt/1048576;
      fill.style.width=pct+'%';st.textContent=pct+'% · '+sp.toFixed(1)+' MB/s';
    };
    xhr.onload=()=>{
      if(xhr.status>=200&&xhr.status<300){
        fill.style.width='100%';fill.style.background='#16a34a';st.textContent=T.done;st.style.color='#16a34a';
        showBanner('ok',T.upDoneTitle,file.name);
      }else{st.textContent=T.fail;st.style.color='#dc2626';}
      resolve();
    };
    xhr.onerror=()=>{st.textContent=T.fail;st.style.color='#dc2626';resolve();};
    xhr.send(file);
  });
}
async function sendText(){
  const ta=document.getElementById('txt');const v=ta.value;if(!v)return;
  try{
    const r=await fetch('/api/text?t='+encodeURIComponent(TOKEN),{method:'POST',headers:{'X-502Clip-Token':TOKEN,'Content-Type':'text/plain; charset=utf-8'},body:v});
    if(r.ok){ta.value='';toast(T.sent);}else toast(T.fail);
  }catch{toast(T.fail);}
}
function copyClip(){
  if(!lastClip)return;
  if(navigator.clipboard&&navigator.clipboard.writeText){navigator.clipboard.writeText(lastClip).then(()=>toast(T.copied)).catch(()=>fallbackCopy(lastClip));}
  else fallbackCopy(lastClip);
}
function fallbackCopy(t){const ta=document.createElement('textarea');ta.value=t;document.body.appendChild(ta);ta.select();try{document.execCommand('copy');toast(T.copied);}catch{}ta.remove();}
function schedulePoll(){
  clearTimeout(pollTimer);
  pollTimer=setTimeout(poll,downloadingIds.size>0?1000:1500);
}
function computeSig(d){
  const fs=(d.files||[]).map(f=>[f.id,f.size,f.addedAt||0,f.downloadedCount||0,f.lastDownloadedAt||0,downloadingIds.has(f.id)?1:0,newIds.has(f.id)?1:0].join(':')).join('|');
  return (d.clipboardUpdatedAt||0)+'#'+(d.clipboardText||'')+'#'+fs;
}
function renderState(d){
  const files=d.files||[];
  const badge=document.getElementById('recvBadge');
  if(files.length>0){
    badge.className='badge show';
    badge.textContent=files.length+T.filesUnit;
  }else{
    badge.className='badge';
    badge.textContent='';
  }
  const cb=document.getElementById('clipBox');
  if(d.clipboardText){
    lastClip=d.clipboardText;
    cb.innerHTML='';
    const box=document.createElement('div');box.className='clip';box.id='clipInner';
    const hd=document.createElement('div');hd.className='qrow';
    const lb=document.createElement('span');lb.style.fontWeight='600';lb.textContent=T.clipLabel;
    const btn=document.createElement('button');btn.className='btn ghost';btn.textContent=T.copy;btn.onclick=copyClip;
    hd.appendChild(lb);hd.appendChild(btn);
    const tx=document.createElement('div');tx.className='cliptxt';tx.textContent=d.clipboardText;
    box.appendChild(hd);box.appendChild(tx);cb.appendChild(box);
  }else{lastClip='';cb.innerHTML='';}
  const fb=document.getElementById('filesBox');
  if(!files.length){fb.className='empty';fb.textContent=T.empty;return;}
  fb.className='';fb.innerHTML='';
  for(const f of files){
    const isBusy=downloadingIds.has(f.id);
    const isDone=(f.downloadedCount||0)>0;
    const isNew=newIds.has(f.id);
    const it=document.createElement('div');it.className='fitem'+(isNew?' isnew':'');
    const inf=document.createElement('div');inf.className='finfo';
    const nm=document.createElement('div');nm.className='fname';
    if(isNew){
      const nt=document.createElement('span');nt.className='tag-new';nt.textContent=T.newTag;
      nm.appendChild(nt);
    }
    const ntx=document.createElement('span');ntx.style.overflow='hidden';ntx.style.textOverflow='ellipsis';ntx.textContent=f.name;
    nm.appendChild(ntx);
    const mt=document.createElement('div');mt.className='fmeta';
    const sz=document.createElement('span');sz.textContent=fmtBytes(f.size);
    mt.appendChild(sz);
    if(isBusy){
      const st=document.createElement('span');st.className='tag-busy';st.textContent=T.downloading;
      mt.appendChild(st);
    }else if(isDone){
      const st=document.createElement('span');st.className='tag-ok';st.textContent=T.downloaded;
      mt.appendChild(st);
    }
    inf.appendChild(nm);inf.appendChild(mt);
    const a=document.createElement('a');
    a.className='btn dl'+(isBusy?' busy':(isDone?' done':''));
    a.textContent=isBusy?T.downloading:T.download;
    a.href='/api/download/'+encodeURIComponent(f.id)+'?t='+encodeURIComponent(TOKEN);
    a.onclick=()=>{
      downloadingIds.add(f.id);
      newIds.delete(f.id);
      if(lastData){lastStateSig=computeSig(lastData);renderState(lastData);}
      schedulePoll();
    };
    it.appendChild(inf);it.appendChild(a);fb.appendChild(it);
  }
}
async function poll(){
  try{
    const r=await fetch('/api/state?t='+encodeURIComponent(TOKEN),{headers:{'X-502Clip-Token':TOKEN},cache:'no-store'});
    if(r.ok){
      const d=await r.json();
      const files=d.files||[];
      const arrivedNames=[];
      const doneNames=[];
      const alive=new Set();
      for(const f of files){
        alive.add(f.id);
        const curAdd=f.addedAt||0;
        const curDl=f.lastDownloadedAt||0;
        if(!initialized){
          knownFiles.set(f.id,{addedAt:curAdd,lastDownloadedAt:curDl});
        }else{
          const prev=knownFiles.get(f.id);
          if(!prev||curAdd>prev.addedAt){
            newIds.add(f.id);
            arrivedNames.push(f.name);
          }
          if(prev&&curDl>prev.lastDownloadedAt){
            downloadingIds.delete(f.id);
            newIds.delete(f.id);
            doneNames.push(f.name);
          }else if(!prev&&curDl>0){
            downloadingIds.delete(f.id);
            newIds.delete(f.id);
            doneNames.push(f.name);
          }
          knownFiles.set(f.id,{addedAt:curAdd,lastDownloadedAt:curDl});
        }
      }
      for(const id of Array.from(knownFiles.keys())){
        if(!alive.has(id)){knownFiles.delete(id);downloadingIds.delete(id);newIds.delete(id);}
      }
      const curClipAt=d.clipboardUpdatedAt||0;
      const clipArrived=initialized&&d.clipboardText&&curClipAt>lastClipAt;
      lastClipAt=Math.max(lastClipAt,curClipAt);
      lastData=d;
      const sig=computeSig(d);
      if(sig!==lastStateSig){
        lastStateSig=sig;
        renderState(d);
      }
      if(doneNames.length>0){
        const nm=doneNames.length===1?doneNames[0]:doneNames.length+T.filesUnit+' · '+doneNames[0];
        showBanner('ok',T.dlDoneTitle,nm+'（'+T.dlDoneSub+'）');
      }else if(arrivedNames.length>0){
        const title=arrivedNames.length===1?T.arrivedOne:T.arrivedMany+' ('+arrivedNames.length+')';
        showBanner('arrived',title,arrivedNames[0],T.goDownload,()=>flashCard('recvCard'));
      }else if(clipArrived){
        const preview=d.clipboardText.length>40?d.clipboardText.slice(0,40)+'…':d.clipboardText;
        showBanner('arrived',T.arrivedClip,preview,T.copyNow,()=>{copyClip();flashCard('clipInner');});
      }
      initialized=true;
    }
  }catch{}
  schedulePoll();
}
poll();
</script>
</body>
</html>
""";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
