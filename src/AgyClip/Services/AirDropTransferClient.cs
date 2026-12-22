using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using AgyClip.Models;

namespace AgyClip.Services;

public sealed class AirDropTransferPlan
{
    public List<AirDropOfferFileEntry> Files { get; } = new();
    public long TotalBytes { get; set; }
    public int FileCount => Files.Count;
}

public sealed class AirDropTransferClient
{
    private sealed class PreparedStripeChunk
    {
        public int FileId;
        public long Offset;
        public int Length;
        public ulong Hash;
        public byte[] Buffer = null!;
    }

    private sealed class SendCounters
    {
        public long BytesSent;
        public double PeakSpeed;
    }

    private readonly FixedBufferPool _pool = new(24);
    private readonly string _instanceId;
    private readonly string _deviceId;
    private string _deviceName;
    private string _petId = "pixel-cat";
    private string _petHash = string.Empty;

    public Func<IReadOnlyList<AirDropEndpointInfo>>? LocalEndpointsProvider { get; set; }

    public AirDropTransferClient(string instanceId, string deviceName, string? deviceId = null)
    {
        _instanceId = instanceId;
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? instanceId : deviceId!.Trim();
        _deviceName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim();
    }

    public void UpdateLocalIdentity(string? deviceName, string? petId, string? petHash)
    {
        if (!string.IsNullOrWhiteSpace(deviceName)) _deviceName = deviceName!.Trim();
        if (!string.IsNullOrWhiteSpace(petId)) _petId = petId!.Trim();
        _petHash = petHash?.Trim() ?? string.Empty;
    }

    public static int ComputeAutoStreams(IEnumerable<AirDropOfferFileEntry>? files, bool isWifi = false)
    {
        if (files is null) return 1;
        long largeBytes = 0;
        bool hasLarge = false;
        foreach (var f in files)
        {
            if (f is not null && f.Size >= AirDropConstants.StripeThreshold)
            {
                hasLarge = true;
                largeBytes += f.Size;
            }
        }
        if (!hasLarge) return 1;
        if (isWifi) return 2;
        if (largeBytes < 32L * 1024 * 1024) return 2;
        if (largeBytes < 512L * 1024 * 1024) return 4;
        return 6;
    }

    public static AirDropTransferPlan CollectItems(IEnumerable<string>? paths)
    {
        var plan = new AirDropTransferPlan();
        if (paths is null) return plan;
        int nextId = 0;

        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            string fullPath;
            try { fullPath = Path.GetFullPath(rawPath); } catch { continue; }

            if (Directory.Exists(fullPath))
            {
                string rootName = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrEmpty(rootName)) rootName = "folder";
                CollectDirectory(fullPath, rootName, plan, ref nextId);
            }
            else if (File.Exists(fullPath))
            {
                try
                {
                    var fi = new FileInfo(fullPath);
                    plan.Files.Add(new AirDropOfferFileEntry
                    {
                        FileId = nextId++,
                        RelativePath = Path.GetFileName(fullPath),
                        Size = fi.Length,
                        LastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks,
                        SourcePath = fullPath
                    });
                }
                catch { }
            }
        }

        plan.TotalBytes = plan.Files.Sum(f => f.Size);
        return plan;
    }

    private static void CollectDirectory(string rootDir, string rootName, AirDropTransferPlan plan, ref int nextId)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            string[]? files = null;
            try { files = Directory.GetFiles(dir); } catch { }
            if (files is not null)
            {
                foreach (var file in files)
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        if (!fi.Exists) continue;
                        string rel = file.Substring(rootDir.Length)
                            .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                            .Replace('\\', '/');
                        plan.Files.Add(new AirDropOfferFileEntry
                        {
                            FileId = nextId++,
                            RelativePath = $"{rootName}/{rel}",
                            Size = fi.Length,
                            LastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks,
                            SourcePath = file
                        });
                    }
                    catch { }
                }
            }

            string[]? dirs = null;
            try { dirs = Directory.GetDirectories(dir); } catch { }
            if (dirs is not null)
            {
                foreach (var sub in dirs)
                {
                    try
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                        stack.Push(sub);
                    }
                    catch { }
                }
            }
        }
    }

    public async Task<byte[]?> FetchPeerAvatarAsync(AirDropPeerNode target, string petHash, CancellationToken ct)
    {
        if (target is null || string.IsNullOrWhiteSpace(petHash) || string.IsNullOrWhiteSpace(target.BestIp))
            return null;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(2500);
        try
        {
            using var socket = await ConnectAsync(target.BestIp, target.TcpPort, linked.Token).ConfigureAwait(false);
            using (AirDropFraming.BindSocketCancellation(socket, linked.Token))
            using (var stream = new NetworkStream(socket, ownsSocket: false))
            {
                await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.AvatarRequest,
                    new AirDropAvatarRequest { PetHash = petHash }, linked.Token).ConfigureAwait(false);

                var header = new byte[AirDropConstants.HeaderSize];
                if (!await AirDropFraming.ReadFrameHeaderAsync(stream, header, linked.Token).ConfigureAwait(false))
                    return null;
                if (AirDropFraming.GetCommand(header) != AirDropCommand.AvatarResponse)
                    return null;

                int len = AirDropFraming.GetPayloadLength(header);
                if (len <= 0 || len > AirDropConstants.MaxAvatarPayloadBytes)
                    return null;

                return await AirDropFraming.ReadPayloadAsync(stream, len, linked.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            return null;
        }
    }

    public static List<AirDropClipboardFormatPayload> PrepareClipboardFormatsForTransfer(
        IReadOnlyList<ClipFormatData>? formats,
        int maxTotalBytes = 10 * 1024 * 1024)
    {
        var result = new List<AirDropClipboardFormatPayload>();
        if (formats is null || formats.Count == 0 || maxTotalBytes <= 0)
            return result;

        static int GetPriority(ClipFormatData f)
        {
            if (!f.IsCustom && f.FormatId == ClipboardFormatIds.UnicodeText) return 0;
            if (string.Equals(f.FormatName, "PNG", StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(f.FormatName, "HTML Format", StringComparison.OrdinalIgnoreCase)) return 2;
            if (string.Equals(f.FormatName, "Rich Text Format", StringComparison.OrdinalIgnoreCase)) return 3;
            if (!f.IsCustom && f.FormatId == ClipboardFormatIds.Text) return 4;
            if (!f.IsCustom && f.FormatId == ClipboardFormatIds.DibV5) return 5;
            if (!f.IsCustom && f.FormatId == ClipboardFormatIds.Dib) return 6;
            return 7;
        }

        long used = 0;
        foreach (var f in formats.OrderBy(GetPriority))
        {
            if (f is null || f.RawData is null || f.RawData.Length == 0) continue;
            if (!f.IsCustom && f.FormatId == ClipboardFormatIds.HDrop) continue;
            if (used + f.RawData.Length > maxTotalBytes) continue;

            used += f.RawData.Length;
            result.Add(new AirDropClipboardFormatPayload
            {
                FormatId = f.FormatId,
                FormatName = f.FormatName ?? string.Empty,
                IsCustom = f.IsCustom,
                RawData = f.RawData
            });
        }

        return result;
    }

    public Task<AirDropTransferResult> SendClipboardTextAsync(
        AirDropPeerNode target,
        string text,
        Action<AirDropTransferProgress>? onProgress,
        CancellationToken ct) =>
        SendClipboardItemAsync(target, title: null, plainText: text, formats: null, onProgress, ct);

    public async Task<AirDropTransferResult> SendClipboardItemAsync(
        AirDropPeerNode target,
        string? title,
        string? plainText,
        IReadOnlyList<AirDropClipboardFormatPayload>? formats,
        Action<AirDropTransferProgress>? onProgress,
        CancellationToken ct)
    {
        if (target is null) throw new ArgumentNullException(nameof(target));
        string sessionId = Guid.NewGuid().ToString("N");
        var payloadList = formats is { Count: > 0 } ? formats.ToList() : null;
        string effectiveText = plainText ?? string.Empty;
        long totalBytes = payloadList is not null
            ? payloadList.Sum(f => (long)f.RawData.Length)
            : AirDropConstants.Utf8NoBom.GetByteCount(effectiveText);

        var offer = new AirDropOffer
        {
            SessionId = sessionId,
            SenderInstanceId = _instanceId,
            SenderDeviceId = _deviceId,
            SenderName = _deviceName,
            SenderPetId = _petId,
            SenderPetHash = _petHash,
            TotalBytes = totalBytes,
            FileCount = 0,
            RecommendedStreams = 1,
            IsClipboard = true,
            ClipboardTitle = title,
            ClipboardText = effectiveText,
            ClipboardFormats = payloadList
        };

        var sw = Stopwatch.StartNew();
        Socket? controlSocket = null;
        NetworkStream? controlStream = null;
        try
        {
            controlSocket = await ConnectAsync(target.BestIp, target.TcpPort, ct).ConfigureAwait(false);
            controlStream = new NetworkStream(controlSocket, ownsSocket: true);

            ReportProgress(onProgress, new AirDropTransferProgress
            {
                SessionId = sessionId,
                PeerInstanceId = target.InstanceId,
                PeerName = target.DeviceName,
                IsSending = true,
                TotalBytes = totalBytes,
                State = AirDropTransferState.WaitingForAccept
            });

            using (AirDropFraming.BindSocketCancellation(controlSocket, ct))
            {
                await AirDropFraming.WriteJsonFrameAsync(controlStream, AirDropCommand.Offer, offer, ct).ConfigureAwait(false);
                var header = new byte[AirDropConstants.HeaderSize];
                if (!await AirDropFraming.ReadFrameHeaderAsync(controlStream, header, ct).ConfigureAwait(false))
                    return FailResult(sessionId, target, "Disconnected", rejected: false);

                var cmd = AirDropFraming.GetCommand(header);
                int len = AirDropFraming.GetPayloadLength(header);
                if (cmd == AirDropCommand.Reject)
                {
                    var reject = await AirDropFraming.ReadJsonPayloadAsync<AirDropReject>(controlStream, len, ct).ConfigureAwait(false);
                    string reason = reject?.Reason ?? "Rejected";
                    ReportProgress(onProgress, new AirDropTransferProgress
                    {
                        SessionId = sessionId,
                        PeerInstanceId = target.InstanceId,
                        PeerName = target.DeviceName,
                        IsSending = true,
                        TotalBytes = totalBytes,
                        State = AirDropTransferState.Rejected,
                        Message = reason
                    });
                    return FailResult(sessionId, target, reason, rejected: true);
                }
                if (cmd != AirDropCommand.Accept)
                    return FailResult(sessionId, target, "Unexpected response", rejected: false);

                _ = await AirDropFraming.ReadJsonPayloadAsync<AirDropAccept>(controlStream, len, ct).ConfigureAwait(false);

                if (!await AirDropFraming.ReadFrameHeaderAsync(controlStream, header, ct).ConfigureAwait(false))
                    return FailResult(sessionId, target, "Missing confirmation", rejected: false);
                var done = await AirDropFraming.ReadJsonPayloadAsync<AirDropDone>(
                    controlStream, AirDropFraming.GetPayloadLength(header), ct).ConfigureAwait(false);

                sw.Stop();
                bool ok = done?.Success == true;
                ReportProgress(onProgress, new AirDropTransferProgress
                {
                    SessionId = sessionId,
                    PeerInstanceId = target.InstanceId,
                    PeerName = target.DeviceName,
                    IsSending = true,
                    BytesTransferred = ok ? totalBytes : 0,
                    TotalBytes = totalBytes,
                    State = ok ? AirDropTransferState.Completed : AirDropTransferState.Failed,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Message = done?.Error
                });
                return new AirDropTransferResult
                {
                    SessionId = sessionId,
                    PeerInstanceId = target.InstanceId,
                    PeerName = target.DeviceName,
                    IsSending = true,
                    Success = ok,
                    TotalBytes = totalBytes,
                    IsClipboard = true,
                    ClipboardTitle = title,
                    ClipboardText = effectiveText,
                    ClipboardFormats = payloadList,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Error = done?.Error
                };
            }
        }
        catch (OperationCanceledException)
        {
            await TrySendCancelAsync(controlStream, sessionId, "Canceled").ConfigureAwait(false);
            return new AirDropTransferResult
            {
                SessionId = sessionId,
                PeerInstanceId = target.InstanceId,
                PeerName = target.DeviceName,
                IsSending = true,
                Canceled = true,
                IsClipboard = true,
                Error = "Canceled"
            };
        }
        catch (Exception ex)
        {
            return FailResult(sessionId, target, ex.Message, rejected: false);
        }
        finally
        {
            try { controlStream?.Dispose(); } catch { }
            try { controlSocket?.Dispose(); } catch { }
        }
    }

    public async Task<AirDropTransferResult> SendPathsAsync(
        AirDropPeerNode target,
        IEnumerable<string> paths,
        int maxStreams,
        Action<AirDropTransferProgress>? onProgress,
        CancellationToken ct)
    {
        if (target is null) throw new ArgumentNullException(nameof(target));
        ReportProgress(onProgress, new AirDropTransferProgress
        {
            PeerInstanceId = target.InstanceId,
            PeerName = target.DeviceName,
            IsSending = true,
            State = AirDropTransferState.Preparing
        });

        var plan = await Task.Run(() => CollectItems(paths), ct).ConfigureAwait(false);
        if (plan.Files.Count == 0)
            return FailResult(null, target, "No valid files to send.", rejected: false);

        return await SendPlanAsync(target, plan, maxStreams, onProgress, ct).ConfigureAwait(false);
    }

    private async Task<AirDropTransferResult> SendPlanAsync(
        AirDropPeerNode target,
        AirDropTransferPlan plan,
        int maxStreams,
        Action<AirDropTransferProgress>? onProgress,
        CancellationToken ct)
    {
        string sessionId = Guid.NewGuid().ToString("N");
        int recommended = Math.Max(1, Math.Min(8, maxStreams > 0 ? maxStreams : ComputeAutoStreams(plan.Files, target.IsWifi)));
        var offer = new AirDropOffer
        {
            SessionId = sessionId,
            SenderInstanceId = _instanceId,
            SenderDeviceId = _deviceId,
            SenderName = _deviceName,
            SenderPetId = _petId,
            SenderPetHash = _petHash,
            TotalBytes = plan.TotalBytes,
            FileCount = plan.Files.Count,
            RecommendedStreams = recommended,
            IsClipboard = false,
            Files = plan.Files
        };

        var sw = Stopwatch.StartNew();
        var counters = new SendCounters();
        double peak = 0;
        Socket? controlSocket = null;
        NetworkStream? controlStream = null;

        try
        {
            controlSocket = await ConnectAsync(target.BestIp, target.TcpPort, ct).ConfigureAwait(false);
            controlStream = new NetworkStream(controlSocket, ownsSocket: true);

            ReportProgress(onProgress, new AirDropTransferProgress
            {
                SessionId = sessionId,
                PeerInstanceId = target.InstanceId,
                PeerName = target.DeviceName,
                IsSending = true,
                TotalBytes = plan.TotalBytes,
                FilesTotal = plan.FileCount,
                State = AirDropTransferState.WaitingForAccept
            });

            AirDropAccept? accept;
            using (AirDropFraming.BindSocketCancellation(controlSocket, ct))
            {
                await AirDropFraming.WriteJsonFrameAsync(controlStream, AirDropCommand.Offer, offer, ct).ConfigureAwait(false);
                var header = new byte[AirDropConstants.HeaderSize];
                if (!await AirDropFraming.ReadFrameHeaderAsync(controlStream, header, ct).ConfigureAwait(false))
                    return FailResult(sessionId, target, "Disconnected", rejected: false);

                var cmd = AirDropFraming.GetCommand(header);
                int len = AirDropFraming.GetPayloadLength(header);
                if (cmd == AirDropCommand.Reject)
                {
                    var reject = await AirDropFraming.ReadJsonPayloadAsync<AirDropReject>(controlStream, len, ct).ConfigureAwait(false);
                    string reason = reject?.Reason ?? "Rejected";
                    ReportProgress(onProgress, new AirDropTransferProgress
                    {
                        SessionId = sessionId,
                        PeerInstanceId = target.InstanceId,
                        PeerName = target.DeviceName,
                        IsSending = true,
                        TotalBytes = plan.TotalBytes,
                        FilesTotal = plan.FileCount,
                        State = AirDropTransferState.Rejected,
                        Message = reason
                    });
                    var res = FailResult(sessionId, target, reason, rejected: true);
                    res.FileCount = plan.FileCount;
                    res.TotalBytes = plan.TotalBytes;
                    return res;
                }
                if (cmd != AirDropCommand.Accept)
                    return FailResult(sessionId, target, "Unexpected response", rejected: false);

                accept = await AirDropFraming.ReadJsonPayloadAsync<AirDropAccept>(controlStream, len, ct).ConfigureAwait(false);
                if (accept is null || string.IsNullOrEmpty(accept.Token) ||
                    !string.Equals(accept.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
                {
                    return FailResult(sessionId, target, "Invalid accept token", rejected: false);
                }
            }

            int chunkSize = accept.ChunkSize >= 64 * 1024
                ? Math.Min(accept.ChunkSize, FixedBufferPool.BlockSize)
                : AirDropConstants.ChunkSize;

            var bigFiles = plan.Files.Where(f => f.Size >= AirDropConstants.StripeThreshold).ToList();
            var smallFiles = plan.Files.Where(f => f.Size < AirDropConstants.StripeThreshold).ToList();

            int agreed = accept.AgreedStreams > 0 ? Math.Min(recommended, accept.AgreedStreams) : recommended;
            int stripeWorkers = bigFiles.Count > 0 ? Math.Max(1, Math.Min(8, agreed)) : 0;
            BlockingCollection<PreparedStripeChunk>? preparedQueue = bigFiles.Count > 0
                ? new BlockingCollection<PreparedStripeChunk>(Math.Min(6, stripeWorkers + 2))
                : null;

            using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var workerToken = workerCts.Token;
            var workers = new List<Task>();

            if (preparedQueue is not null)
            {
                workers.Add(Task.Run(() =>
                {
                    try { PrefetchStripes(bigFiles, chunkSize, preparedQueue, workerToken); }
                    catch { try { workerCts.Cancel(); } catch { } throw; }
                }, workerToken));

                for (int w = 0; w < stripeWorkers; w++)
                {
                    int idx = w;
                    workers.Add(Task.Run(async () =>
                    {
                        try { await StripeWorkerAsync(target, accept, idx, preparedQueue, counters, workerToken).ConfigureAwait(false); }
                        catch { try { workerCts.Cancel(); } catch { } throw; }
                    }, workerToken));
                }
            }

            if (smallFiles.Count > 0)
            {
                workers.Add(Task.Run(async () =>
                {
                    try { await SmallWorkerAsync(target, accept, smallFiles, counters, workerToken).ConfigureAwait(false); }
                    catch { try { workerCts.Cancel(); } catch { } throw; }
                }, workerToken));
            }

            bool finished = false;
            var progressTask = Task.Run(async () =>
            {
                var estimator = new AirDropSpeedEstimator();
                while (!Volatile.Read(ref finished))
                {
                    try { await Task.Delay(250, workerToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }

                    long bytes = Interlocked.Read(ref counters.BytesSent);
                    double elapsed = sw.Elapsed.TotalSeconds;
                    double speed = estimator.Update(elapsed, bytes);
                    peak = estimator.PeakBytesPerSec;
                    Volatile.Write(ref counters.PeakSpeed, peak);
                    double eta = speed > 1 ? Math.Max(0, (plan.TotalBytes - bytes) / speed) : 0;
                    ReportProgress(onProgress, new AirDropTransferProgress
                    {
                        SessionId = sessionId,
                        PeerInstanceId = target.InstanceId,
                        PeerName = target.DeviceName,
                        IsSending = true,
                        BytesTransferred = bytes,
                        TotalBytes = plan.TotalBytes,
                        SpeedBytesPerSec = speed,
                        PeakBytesPerSec = peak,
                        ElapsedMs = sw.ElapsedMilliseconds,
                        EtaSeconds = eta,
                        FilesTotal = plan.FileCount,
                        State = AirDropTransferState.Transferring
                    });
                }
            });

            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
                Volatile.Write(ref finished, true);
                try { workerCts.Cancel(); } catch { }
                try { await progressTask.ConfigureAwait(false); } catch { }
            }
            catch (Exception ex)
            {
                Volatile.Write(ref finished, true);
                try { workerCts.Cancel(); } catch { }
                try { await progressTask.ConfigureAwait(false); } catch { }
                try { await Task.WhenAll(workers).ConfigureAwait(false); } catch { }
                if (ct.IsCancellationRequested)
                {
                    await TrySendCancelAsync(controlStream, sessionId, "Canceled").ConfigureAwait(false);
                    return new AirDropTransferResult
                    {
                        SessionId = sessionId,
                        PeerInstanceId = target.InstanceId,
                        PeerName = target.DeviceName,
                        IsSending = true,
                        Canceled = true,
                        Error = "Canceled",
                        FileCount = plan.FileCount,
                        TotalBytes = plan.TotalBytes,
                        ElapsedMs = sw.ElapsedMilliseconds,
                        PeakSpeed = peak
                    };
                }
                await TrySendCancelAsync(controlStream, sessionId, ex.Message).ConfigureAwait(false);
                var failed = FailResult(sessionId, target, ex.Message, rejected: false);
                failed.FileCount = plan.FileCount;
                failed.TotalBytes = plan.TotalBytes;
                failed.ElapsedMs = sw.ElapsedMilliseconds;
                failed.PeakSpeed = peak;
                return failed;
            }
            finally
            {
                if (preparedQueue is not null)
                {
                    while (preparedQueue.TryTake(out var leftover))
                        _pool.Return(leftover.Buffer);
                    preparedQueue.Dispose();
                }
            }

            var doneHeader = new byte[AirDropConstants.HeaderSize];
            using var doneCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using (AirDropFraming.BindSocketCancellation(controlSocket, doneCts.Token))
            {
                doneCts.CancelAfter(180000);
                AirDropDone? done = null;
                if (await AirDropFraming.ReadFrameHeaderAsync(controlStream, doneHeader, doneCts.Token).ConfigureAwait(false))
                {
                    var doneCmd = AirDropFraming.GetCommand(doneHeader);
                    int doneLen = AirDropFraming.GetPayloadLength(doneHeader);
                    if (doneCmd == AirDropCommand.Done)
                        done = await AirDropFraming.ReadJsonPayloadAsync<AirDropDone>(controlStream, doneLen, doneCts.Token).ConfigureAwait(false);
                    else if (doneCmd == AirDropCommand.Cancel)
                    {
                        var cancel = await AirDropFraming.ReadJsonPayloadAsync<AirDropCancelPayload>(controlStream, doneLen, doneCts.Token).ConfigureAwait(false);
                        return FailResult(sessionId, target, cancel?.Reason ?? "Canceled", rejected: false);
                    }
                }

                sw.Stop();
                long elapsedMs = done is not null && done.ElapsedMs > 0 ? done.ElapsedMs : sw.ElapsedMilliseconds;
                double elapsedSec = Math.Max(0.001, elapsedMs / 1000.0);
                bool success = done?.Success == true;
                string? error = done?.Error ?? (done is null ? "Missing completion confirmation" : null);

                ReportProgress(onProgress, new AirDropTransferProgress
                {
                    SessionId = sessionId,
                    PeerInstanceId = target.InstanceId,
                    PeerName = target.DeviceName,
                    IsSending = true,
                    BytesTransferred = success ? plan.TotalBytes : Volatile.Read(ref counters.BytesSent),
                    TotalBytes = plan.TotalBytes,
                    SpeedBytesPerSec = plan.TotalBytes / elapsedSec,
                    PeakBytesPerSec = peak,
                    ElapsedMs = elapsedMs,
                    FilesTotal = plan.FileCount,
                    State = success ? AirDropTransferState.Completed : AirDropTransferState.Failed,
                    Message = error
                });

                return new AirDropTransferResult
                {
                    SessionId = sessionId,
                    PeerInstanceId = target.InstanceId,
                    PeerName = target.DeviceName,
                    IsSending = true,
                    Success = success,
                    Error = error,
                    FileCount = plan.FileCount,
                    TotalBytes = plan.TotalBytes,
                    ElapsedMs = elapsedMs,
                    AverageSpeed = plan.TotalBytes / elapsedSec,
                    PeakSpeed = peak
                };
            }
        }
        catch (OperationCanceledException)
        {
            await TrySendCancelAsync(controlStream, sessionId, "Canceled").ConfigureAwait(false);
            ReportProgress(onProgress, new AirDropTransferProgress
            {
                SessionId = sessionId,
                PeerInstanceId = target.InstanceId,
                PeerName = target.DeviceName,
                IsSending = true,
                BytesTransferred = Interlocked.Read(ref counters.BytesSent),
                TotalBytes = plan.TotalBytes,
                FilesTotal = plan.FileCount,
                ElapsedMs = sw.ElapsedMilliseconds,
                State = AirDropTransferState.Canceled
            });
            return new AirDropTransferResult
            {
                SessionId = sessionId,
                PeerInstanceId = target.InstanceId,
                PeerName = target.DeviceName,
                IsSending = true,
                Canceled = true,
                Error = "Canceled",
                FileCount = plan.FileCount,
                TotalBytes = plan.TotalBytes,
                ElapsedMs = sw.ElapsedMilliseconds,
                PeakSpeed = peak
            };
        }
        catch (Exception ex)
        {
            await TrySendCancelAsync(controlStream, sessionId, ex.Message).ConfigureAwait(false);
            ReportProgress(onProgress, new AirDropTransferProgress
            {
                SessionId = sessionId,
                PeerInstanceId = target.InstanceId,
                PeerName = target.DeviceName,
                IsSending = true,
                BytesTransferred = Interlocked.Read(ref counters.BytesSent),
                TotalBytes = plan.TotalBytes,
                FilesTotal = plan.FileCount,
                ElapsedMs = sw.ElapsedMilliseconds,
                State = AirDropTransferState.Failed,
                Message = ex.Message
            });
            var failed = FailResult(sessionId, target, ex.Message, rejected: false);
            failed.FileCount = plan.FileCount;
            failed.TotalBytes = plan.TotalBytes;
            failed.ElapsedMs = sw.ElapsedMilliseconds;
            failed.PeakSpeed = peak;
            return failed;
        }
        finally
        {
            try { controlStream?.Dispose(); } catch { }
            try { controlSocket?.Dispose(); } catch { }
        }
    }

    private void PrefetchStripes(
        List<AirDropOfferFileEntry> bigFiles,
        int chunkSize,
        BlockingCollection<PreparedStripeChunk> preparedQueue,
        CancellationToken ct)
    {
        try
        {
            foreach (var file in bigFiles)
            {
                ct.ThrowIfCancellationRequested();
                using var fs = new FileStream(
                    file.SourcePath!,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    256 * 1024,
                    FileOptions.SequentialScan);

                for (long offset = 0; offset < file.Size; offset += chunkSize)
                {
                    ct.ThrowIfCancellationRequested();
                    int length = (int)Math.Min(chunkSize, file.Size - offset);
                    byte[] buffer = _pool.Rent();
                    bool queued = false;
                    try
                    {
                        ReadFileExact(fs, buffer, length);
                        ulong hash = XxHash64.Compute(buffer, 0, length);
                        preparedQueue.Add(new PreparedStripeChunk
                        {
                            FileId = file.FileId,
                            Offset = offset,
                            Length = length,
                            Hash = hash,
                            Buffer = buffer
                        }, ct);
                        queued = true;
                    }
                    finally
                    {
                        if (!queued) _pool.Return(buffer);
                    }
                }
            }
        }
        finally
        {
            preparedQueue.CompleteAdding();
        }
    }

    private async Task StripeWorkerAsync(
        AirDropPeerNode target,
        AirDropAccept accept,
        int workerIndex,
        BlockingCollection<PreparedStripeChunk> queue,
        SendCounters counters,
        CancellationToken ct)
    {
        using var socket = await ConnectAsync(target.BestIp, target.TcpPort, ct).ConfigureAwait(false);
        using (AirDropFraming.BindSocketCancellation(socket, ct))
        using (var stream = new NetworkStream(socket, ownsSocket: false))
        {
            await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.StripeOpen, new AirDropStripeOpenAuth
            {
                SessionId = accept.SessionId,
                Token = accept.Token,
                WorkerIndex = workerIndex
            }, ct).ConfigureAwait(false);

            var combinedHeader = new byte[AirDropConstants.HeaderSize + AirDropConstants.StripeHeaderSize];
            Buffer.BlockCopy(AirDropConstants.FrameMagic, 0, combinedHeader, 0, 4);
            combinedHeader[4] = (byte)AirDropCommand.StripeChunk;

            foreach (var chunk in queue.GetConsumingEnumerable(ct))
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    AirDropFraming.WriteInt32(combinedHeader, 5, AirDropConstants.StripeHeaderSize + chunk.Length);
                    AirDropFraming.WriteInt32(combinedHeader, AirDropConstants.HeaderSize + 0, chunk.FileId);
                    AirDropFraming.WriteInt64(combinedHeader, AirDropConstants.HeaderSize + 4, chunk.Offset);
                    AirDropFraming.WriteInt32(combinedHeader, AirDropConstants.HeaderSize + 12, chunk.Length);
                    AirDropFraming.WriteUInt64(combinedHeader, AirDropConstants.HeaderSize + 16, chunk.Hash);
                    AirDropFraming.WriteInt32(combinedHeader, AirDropConstants.HeaderSize + 24, 0);
                    await stream.WriteAsync(combinedHeader, 0, combinedHeader.Length, ct).ConfigureAwait(false);
                    await AirDropFraming.WriteChunkedAsync(
                        stream,
                        chunk.Buffer,
                        0,
                        chunk.Length,
                        n => Interlocked.Add(ref counters.BytesSent, n),
                        ct).ConfigureAwait(false);
                }
                finally
                {
                    _pool.Return(chunk.Buffer);
                }
            }
            AirDropFraming.GracefulShutdown(socket);
        }
    }

    private async Task SmallWorkerAsync(
        AirDropPeerNode target,
        AirDropAccept accept,
        List<AirDropOfferFileEntry> smallFiles,
        SendCounters counters,
        CancellationToken ct)
    {
        using var socket = await ConnectAsync(target.BestIp, target.TcpPort, ct).ConfigureAwait(false);
        using (AirDropFraming.BindSocketCancellation(socket, ct))
        using (var stream = new NetworkStream(socket, ownsSocket: false))
        {
            await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.SmallStreamOpen, new AirDropSmallStreamOpenAuth
            {
                SessionId = accept.SessionId,
                Token = accept.Token
            }, ct).ConfigureAwait(false);

            const int coalesceLimit = 64 * 1024;
            const int headerLen = AirDropConstants.HeaderSize + AirDropConstants.SmallHeaderSize;
            var combinedHeader = new byte[headerLen];
            Buffer.BlockCopy(AirDropConstants.FrameMagic, 0, combinedHeader, 0, 4);
            combinedHeader[4] = (byte)AirDropCommand.SmallFileFrame;
            var coalesceBuffer = new byte[headerLen + coalesceLimit];
            Buffer.BlockCopy(AirDropConstants.FrameMagic, 0, coalesceBuffer, 0, 4);
            coalesceBuffer[4] = (byte)AirDropCommand.SmallFileFrame;

            byte[] buffer = _pool.Rent();
            try
            {
                foreach (var file in smallFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    int size = checked((int)file.Size);
                    if (size == 0)
                    {
                        ulong hash = XxHash64.Compute(buffer, 0, 0);
                        AirDropFraming.WriteInt32(combinedHeader, 5, AirDropConstants.SmallHeaderSize);
                        AirDropFraming.WriteInt32(combinedHeader, AirDropConstants.HeaderSize + 0, file.FileId);
                        AirDropFraming.WriteInt64(combinedHeader, AirDropConstants.HeaderSize + 4, 0);
                        AirDropFraming.WriteUInt64(combinedHeader, AirDropConstants.HeaderSize + 12, hash);
                        await stream.WriteAsync(combinedHeader, 0, headerLen, ct).ConfigureAwait(false);
                    }
                    else if (size <= coalesceLimit)
                    {
                        using (var fs = new FileStream(file.SourcePath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan))
                        {
                            int read = 0;
                            while (read < size)
                            {
                                int n = fs.Read(coalesceBuffer, headerLen + read, size - read);
                                if (n <= 0) throw new EndOfStreamException("Incomplete source file read.");
                                read += n;
                            }
                        }
                        ulong hash = XxHash64.Compute(coalesceBuffer, headerLen, size);
                        AirDropFraming.WriteInt32(coalesceBuffer, 5, AirDropConstants.SmallHeaderSize + size);
                        AirDropFraming.WriteInt32(coalesceBuffer, AirDropConstants.HeaderSize + 0, file.FileId);
                        AirDropFraming.WriteInt64(coalesceBuffer, AirDropConstants.HeaderSize + 4, size);
                        AirDropFraming.WriteUInt64(coalesceBuffer, AirDropConstants.HeaderSize + 12, hash);
                        await stream.WriteAsync(coalesceBuffer, 0, headerLen + size, ct).ConfigureAwait(false);
                        Interlocked.Add(ref counters.BytesSent, size);
                    }
                    else
                    {
                        using (var fs = new FileStream(file.SourcePath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan))
                        {
                            ReadFileExact(fs, buffer, size);
                        }
                        ulong hash = XxHash64.Compute(buffer, 0, size);
                        AirDropFraming.WriteInt32(combinedHeader, 5, AirDropConstants.SmallHeaderSize + size);
                        AirDropFraming.WriteInt32(combinedHeader, AirDropConstants.HeaderSize + 0, file.FileId);
                        AirDropFraming.WriteInt64(combinedHeader, AirDropConstants.HeaderSize + 4, size);
                        AirDropFraming.WriteUInt64(combinedHeader, AirDropConstants.HeaderSize + 12, hash);
                        await stream.WriteAsync(combinedHeader, 0, headerLen, ct).ConfigureAwait(false);
                        await AirDropFraming.WriteChunkedAsync(
                            stream,
                            buffer,
                            0,
                            size,
                            n => Interlocked.Add(ref counters.BytesSent, n),
                            ct).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _pool.Return(buffer);
            }
            AirDropFraming.GracefulShutdown(socket);
        }
    }

    private async Task<Socket> ConnectAsync(string host, int port, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("Target address is empty.");
        if (!IPAddress.TryParse(host, out var addr))
        {
            var resolved = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
            addr = resolved.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? throw new InvalidOperationException("Cannot resolve target address.");
        }

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        AirDropFraming.ConfigureHighThroughputSocket(socket);
        AirDropFraming.TryBindPhysicalLanInterface(socket, addr, LocalEndpointsProvider?.Invoke(), bindLocalEndpoint: true);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using (AirDropFraming.BindSocketCancellation(socket, timeoutCts.Token))
            {
                timeoutCts.CancelAfter(3000);
                var connectTask = Task.Run(() => socket.Connect(new IPEndPoint(addr, port)), timeoutCts.Token);
                var winner = await Task.WhenAny(connectTask, Task.Delay(3000, timeoutCts.Token)).ConfigureAwait(false);
                if (winner != connectTask)
                {
                    _ = connectTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    try { socket.Close(); } catch { }
                    ct.ThrowIfCancellationRequested();
                    throw new TimeoutException("Connection timed out.");
                }
                await connectTask.ConfigureAwait(false);
            }
            return socket;
        }
        catch
        {
            try { socket.Close(); } catch { }
            throw;
        }
    }

    private static void ReadFileExact(FileStream fs, byte[] buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = fs.Read(buffer, read, count - read);
            if (n <= 0) throw new EndOfStreamException("Incomplete source file read.");
            read += n;
        }
    }

    private static void ReportProgress(Action<AirDropTransferProgress>? callback, AirDropTransferProgress snapshot)
    {
        try { callback?.Invoke(snapshot); } catch { }
    }

    private static async Task TrySendCancelAsync(NetworkStream? stream, string sessionId, string reason)
    {
        if (stream is null) return;
        try
        {
            using var cts = new CancellationTokenSource(500);
            await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.Cancel,
                new AirDropCancelPayload { SessionId = sessionId, Reason = reason }, cts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private static AirDropTransferResult FailResult(string? sessionId, AirDropPeerNode target, string error, bool rejected) =>
        new()
        {
            SessionId = sessionId,
            PeerInstanceId = target.InstanceId,
            PeerName = target.DeviceName,
            IsSending = true,
            Success = false,
            Rejected = rejected,
            Reason = rejected ? error : null,
            Error = error
        };
}
