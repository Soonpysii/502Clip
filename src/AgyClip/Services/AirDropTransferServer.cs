using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using AgyClip.Infrastructure;
using AgyClip.Models;

namespace AgyClip.Services;

internal sealed class AirDropIncomingFilePlan
{
    public int FileId;
    public string RelativePath = string.Empty;
    public string FinalPath = string.Empty;
    public string PartPath = string.Empty;
    public long Size;
    public long LastWriteUtcTicks;
    public long ReceivedBytes;
    public int DoneFlag;
    public int TotalChunks;
    public int CompletedChunks;
    public int[]? ChunkFlags;
}

internal sealed class PendingDiskChunk
{
    public AirDropIncomingFilePlan Plan = null!;
    public long Offset;
    public int Length;
    public byte[] Buffer = null!;
}

internal sealed class AirDropIncomingSessionState
{
    private readonly AirDropTransferServer _server;
    private readonly ConcurrentDictionary<FileStream, byte> _openStreams = new();
    private readonly ConcurrentDictionary<Socket, byte> _workerSockets = new();
    private readonly Dictionary<int, AirDropIncomingFilePlan> _plans = new();
    private readonly List<string> _createdDirs = new();
    private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _ioCts = new();
    private readonly Stopwatch _stopwatch = new();
    private readonly AirDropSpeedEstimator _speedEstimator = new();
    private readonly object _progressLock = new();
    private readonly object _workerLock = new();
    private BlockingCollection<PendingDiskChunk>? _diskQueue;
    private Task? _diskWriterTask;
    private FixedBufferPool? _diskPool;
    private TaskCompletionSource<bool>? _workersDrained;
    private int _activeWorkers;
    private long _networkBytesReceived;
    private long _diskBytesWritten;
    private int _completedFiles;
    private long _lastEmitTick;
    private double _peakSpeed;
    private int _aborted;
    private int _finalizing;

    public AirDropIncomingSessionState(AirDropTransferServer server, AirDropOffer offer, string token, string saveDirectory)
    {
        _server = server;
        Offer = offer;
        Token = token;
        SaveDirectory = saveDirectory;
    }

    public AirDropOffer Offer { get; }
    public string Token { get; }
    public string SaveDirectory { get; }
    public string? Fault { get; private set; }
    public bool Canceled { get; private set; }
    public Task<bool> Completion => _completion.Task;
    public CancellationToken TokenIo => _ioCts.Token;
    public bool IsAborted => Volatile.Read(ref _aborted) != 0;
    public bool IsFinalizing => Volatile.Read(ref _finalizing) != 0;
    public bool IsActiveSession => !_completion.Task.IsCompleted;
    public int FileCount => _plans.Count;
    public long ExpectedBytes { get; private set; }
    public long ElapsedMs => _stopwatch.ElapsedMilliseconds;
    public double PeakSpeed { get { lock (_progressLock) return _peakSpeed; } }
    public IEnumerable<AirDropIncomingFilePlan> Plans => _plans.Values;

    public void BeginTransfer()
    {
        _stopwatch.Start();
        _speedEstimator.Reset();
    }

    public void AddNetworkBytes(int count)
    {
        if (count <= 0) return;
        Interlocked.Add(ref _networkBytesReceived, count);
    }

    public void StartDiskWriter(FixedBufferPool pool)
    {
        if (_diskQueue is not null) return;
        _diskPool = pool;
        _diskQueue = new BlockingCollection<PendingDiskChunk>(8);
        _diskWriterTask = Task.Run(DiskWriterLoop);
    }

    public async Task StopAndDrainDiskWriterAsync()
    {
        var queue = _diskQueue;
        var task = _diskWriterTask;
        if (queue is null) return;
        try { queue.CompleteAdding(); } catch { }
        if (task is not null)
            await Task.WhenAny(task, Task.Delay(15000)).ConfigureAwait(false);
        DrainLeftoverDiskQueue();
    }

    private void DrainLeftoverDiskQueue()
    {
        var queue = _diskQueue;
        if (queue is null) return;
        while (queue.TryTake(out var chunk))
            _diskPool?.Return(chunk.Buffer);
    }

    public void AddPlan(AirDropIncomingFilePlan plan)
    {
        _plans[plan.FileId] = plan;
        ExpectedBytes += plan.Size;
    }

    public void TrackCreatedDirectory(string? dir)
    {
        if (!string.IsNullOrEmpty(dir)) _createdDirs.Add(dir!);
    }

    public bool TryGetPlan(int fileId, out AirDropIncomingFilePlan? plan) => _plans.TryGetValue(fileId, out plan);
    public void RegisterStream(FileStream fs) => _openStreams[fs] = 1;
    public void UnregisterStream(FileStream fs) => _openStreams.TryRemove(fs, out _);

    public bool TryEnterWorker(Socket? socket)
    {
        lock (_workerLock)
        {
            if (IsAborted || IsFinalizing) return false;
            _activeWorkers++;
        }
        if (socket is not null) _workerSockets[socket] = 1;
        return true;
    }

    public void ExitWorker(Socket? socket)
    {
        if (socket is not null) _workerSockets.TryRemove(socket, out _);
        TaskCompletionSource<bool>? toComplete = null;
        lock (_workerLock)
        {
            _activeWorkers--;
            if (_activeWorkers <= 0)
            {
                _activeWorkers = 0;
                toComplete = _workersDrained;
            }
        }
        toComplete?.TrySetResult(true);
    }

    public void CloseWorkerSockets()
    {
        foreach (var kv in _workerSockets)
        {
            try { kv.Key.Close(); } catch { }
            _workerSockets.TryRemove(kv.Key, out _);
        }
    }

    public async Task DrainWorkersAsync(int timeoutMs, bool graceful = false)
    {
        Interlocked.Exchange(ref _finalizing, 1);
        Task? waitTask = null;
        lock (_workerLock)
        {
            if (_activeWorkers > 0)
            {
                _workersDrained ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _workersDrained.Task;
            }
        }
        if (graceful && waitTask is not null)
        {
            var finished = await Task.WhenAny(waitTask, Task.Delay(Math.Min(timeoutMs, 1500))).ConfigureAwait(false);
            if (finished == waitTask) return;
        }
        CancelWorkerIo();
        CloseWorkerSockets();
        if (waitTask is not null)
            await Task.WhenAny(waitTask, Task.Delay(timeoutMs)).ConfigureAwait(false);
    }

    public void EnqueueStripeWrite(int fileId, long offset, byte[] buffer, int length)
    {
        if (IsAborted || IsFinalizing) throw new OperationCanceledException();
        if (!_plans.TryGetValue(fileId, out var plan)) throw new InvalidDataException("Unknown file id.");
        if (plan.ChunkFlags is null || plan.TotalChunks <= 0) throw new InvalidDataException("File does not accept stripes.");
        if (offset < 0 || length <= 0 || offset + length > plan.Size) throw new InvalidDataException("Stripe offset out of bounds.");
        if (offset % AirDropConstants.ChunkSize != 0) throw new InvalidDataException("Stripe offset misaligned.");
        int expectedLength = (int)Math.Min(AirDropConstants.ChunkSize, plan.Size - offset);
        if (length != expectedLength) throw new InvalidDataException("Stripe chunk length mismatch.");
        int chunkIndex = checked((int)(offset / AirDropConstants.ChunkSize));
        if (chunkIndex < 0 || chunkIndex >= plan.ChunkFlags.Length) throw new InvalidDataException("Stripe index out of bounds.");
        if (Interlocked.CompareExchange(ref plan.ChunkFlags[chunkIndex], 1, 0) != 0)
            throw new InvalidDataException("Duplicate stripe chunk.");

        var queue = _diskQueue ?? throw new InvalidOperationException("Disk writer not started.");
        queue.Add(new PendingDiskChunk
        {
            Plan = plan,
            Offset = offset,
            Length = length,
            Buffer = buffer
        }, TokenIo);
    }

    private void DiskWriterLoop()
    {
        var queue = _diskQueue;
        if (queue is null) return;

        var handles = new Dictionary<int, FileStream>();
        var nextExpectedOffsets = new Dictionary<int, long>();
        var reorderBuffers = new Dictionary<int, SortedDictionary<long, PendingDiskChunk>>();
        var spilledOffsets = new Dictionary<int, HashSet<long>>();

        FileStream GetOrOpen(AirDropIncomingFilePlan plan)
        {
            if (!handles.TryGetValue(plan.FileId, out var fs))
            {
                fs = new FileStream(plan.PartPath, FileMode.Open, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.None);
                handles[plan.FileId] = fs;
                RegisterStream(fs);
            }
            return fs;
        }

        void FlushChunk(PendingDiskChunk c)
        {
            try
            {
                var fs = GetOrOpen(c.Plan);
                if (fs.Position != c.Offset)
                    fs.Seek(c.Offset, SeekOrigin.Begin);
                fs.Write(c.Buffer, 0, c.Length);
                OnStripeBytesWritten(c.Plan, c.Length);
            }
            finally
            {
                _diskPool?.Return(c.Buffer);
            }
        }

        try
        {
            foreach (var chunk in queue.GetConsumingEnumerable(TokenIo))
            {
                if (IsAborted)
                {
                    _diskPool?.Return(chunk.Buffer);
                    continue;
                }

                int fileId = chunk.Plan.FileId;
                if (!nextExpectedOffsets.TryGetValue(fileId, out long nextOffset))
                    nextOffset = 0;

                if (!reorderBuffers.TryGetValue(fileId, out var reorder))
                {
                    reorder = new SortedDictionary<long, PendingDiskChunk>();
                    reorderBuffers[fileId] = reorder;
                }

                if (chunk.Offset == nextOffset)
                {
                    FlushChunk(chunk);
                    nextOffset += chunk.Length;

                    while (true)
                    {
                        if (spilledOffsets.TryGetValue(fileId, out var spilled) && spilled.Remove(nextOffset))
                        {
                            nextOffset += AirDropConstants.ChunkSize;
                            continue;
                        }
                        if (reorder.TryGetValue(nextOffset, out var ready))
                        {
                            reorder.Remove(nextOffset);
                            FlushChunk(ready);
                            nextOffset += ready.Length;
                            continue;
                        }
                        break;
                    }
                    nextExpectedOffsets[fileId] = nextOffset;
                }
                else if (chunk.Offset > nextOffset)
                {
                    if (reorder.Count >= 4)
                    {
                        FlushChunk(chunk);
                        if (!spilledOffsets.TryGetValue(fileId, out var spilled))
                        {
                            spilled = new HashSet<long>();
                            spilledOffsets[fileId] = spilled;
                        }
                        spilled.Add(chunk.Offset);
                    }
                    else
                    {
                        reorder[chunk.Offset] = chunk;
                    }
                }
                else
                {
                    FlushChunk(chunk);
                }
            }

            if (!IsAborted)
            {
                foreach (var kv in reorderBuffers)
                {
                    foreach (var pending in kv.Value.Values)
                        FlushChunk(pending);
                    kv.Value.Clear();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!IsAborted && !IsFinalizing)
                Fail(ex.Message);
        }
        finally
        {
            foreach (var kv in reorderBuffers)
            {
                foreach (var pending in kv.Value.Values)
                    _diskPool?.Return(pending.Buffer);
                kv.Value.Clear();
            }
            DrainLeftoverDiskQueue();
            foreach (var kv in handles)
            {
                UnregisterStream(kv.Value);
                try { kv.Value.Flush(); } catch { }
                try { kv.Value.Dispose(); } catch { }
            }
        }
    }

    public void OnStripeBytesWritten(AirDropIncomingFilePlan plan, int length)
    {
        long now = Interlocked.Add(ref plan.ReceivedBytes, length);
        if (now > plan.Size) throw new InvalidDataException("Received bytes overflow.");
        int doneChunks = Interlocked.Increment(ref plan.CompletedChunks);
        Interlocked.Add(ref _diskBytesWritten, length);
        if (doneChunks == plan.TotalChunks && now == plan.Size && Interlocked.Exchange(ref plan.DoneFlag, 1) == 0)
            Interlocked.Increment(ref _completedFiles);
        TryComplete();
    }

    public bool MarkSmallFileCompleted(AirDropIncomingFilePlan plan, long size)
    {
        if (Interlocked.Exchange(ref plan.DoneFlag, 1) != 0) return false;
        Interlocked.Exchange(ref plan.ReceivedBytes, size);
        Interlocked.Add(ref _diskBytesWritten, size);
        Interlocked.Increment(ref _completedFiles);
        TryComplete();
        return true;
    }

    public void EmitPeriodicProgress() => UpdateProgressInternal(false, AirDropTransferState.Transferring, null);

    public void RaiseProgressForce(AirDropTransferState state, string? message) =>
        UpdateProgressInternal(true, state, message);

    private void TryComplete()
    {
        if (IsAborted) return;
        if (_completedFiles >= _plans.Count && Interlocked.Read(ref _diskBytesWritten) >= ExpectedBytes)
            _completion.TrySetResult(true);
    }

    public void Fail(string error)
    {
        Fault ??= string.IsNullOrWhiteSpace(error) ? "Transfer failed" : error;
        _completion.TrySetResult(false);
    }

    public void MarkCanceled(string reason)
    {
        Canceled = true;
        Fault ??= string.IsNullOrWhiteSpace(reason) ? "Canceled" : reason;
        _completion.TrySetResult(false);
    }

    public void CancelWorkerIo() { try { _ioCts.Cancel(); } catch { } }

    public void CloseAllStreams()
    {
        foreach (var kv in _openStreams)
        {
            try { kv.Key.Flush(); } catch { }
            try { kv.Key.Dispose(); } catch { }
            _openStreams.TryRemove(kv.Key, out _);
        }
    }

    public void AbortAndCleanup(string reason, bool canceled)
    {
        if (Interlocked.Exchange(ref _aborted, 1) != 0) return;
        if (canceled) Canceled = true;
        Fault ??= reason;
        CancelWorkerIo();
        CloseWorkerSockets();
        try { _diskQueue?.CompleteAdding(); } catch { }
        try { _diskWriterTask?.Wait(1500); } catch { }
        DrainLeftoverDiskQueue();
        CloseAllStreams();
        CleanupParts();
        _completion.TrySetResult(false);
    }

    public async Task AbortAndCleanupAsync(string reason, bool canceled)
    {
        if (Interlocked.Exchange(ref _aborted, 1) != 0) return;
        if (canceled) Canceled = true;
        Fault ??= reason;
        await DrainWorkersAsync(2000).ConfigureAwait(false);
        await StopAndDrainDiskWriterAsync().ConfigureAwait(false);
        CloseAllStreams();
        CleanupParts();
        _completion.TrySetResult(false);
    }

    public void CleanupParts()
    {
        foreach (var plan in _plans.Values)
        {
            if (string.IsNullOrEmpty(plan.PartPath)) continue;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (!File.Exists(plan.PartPath)) break;
                    File.Delete(plan.PartPath);
                    break;
                }
                catch
                {
                    if (attempt < 2) Thread.Sleep(30);
                }
            }
        }

        for (int i = _createdDirs.Count - 1; i >= 0; i--)
        {
            try
            {
                string dir = _createdDirs[i];
                if (Directory.Exists(dir) &&
                    Directory.GetFiles(dir).Length == 0 &&
                    Directory.GetDirectories(dir).Length == 0)
                {
                    Directory.Delete(dir, false);
                }
            }
            catch { }
        }
    }

    public bool FinalizeFiles(out string? error)
    {
        error = null;
        Interlocked.Exchange(ref _finalizing, 1);
        CloseAllStreams();
        try
        {
            foreach (var plan in _plans.Values)
            {
                if (!File.Exists(plan.PartPath))
                {
                    if (plan.Size == 0) File.WriteAllBytes(plan.PartPath, Array.Empty<byte>());
                    else throw new FileNotFoundException("Temporary part file missing.");
                }
                lock (AirDropTransferServer.FinalizeSync)
                {
                    string target = plan.FinalPath;
                    if (File.Exists(target) || Directory.Exists(target))
                        target = SafePathSanitizer.EnsureUniquePath(target);
                    File.Move(plan.PartPath, target);
                    plan.FinalPath = target;
                }
                if (plan.LastWriteUtcTicks > 0)
                {
                    try
                    {
                        long minTicks = DateTime.SpecifyKind(new DateTime(1601, 1, 1), DateTimeKind.Utc).Ticks;
                        if (plan.LastWriteUtcTicks >= minTicks && plan.LastWriteUtcTicks <= DateTime.MaxValue.Ticks)
                            File.SetLastWriteTimeUtc(plan.FinalPath, new DateTime(plan.LastWriteUtcTicks, DateTimeKind.Utc));
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            CleanupParts();
            return false;
        }
        _stopwatch.Stop();
        return true;
    }

    private void UpdateProgressInternal(bool force, AirDropTransferState state, string? message)
    {
        long nowTick = Stopwatch.GetTimestamp();
        if (force)
        {
            Interlocked.Exchange(ref _lastEmitTick, nowTick);
        }
        else
        {
            long prevEmit = Interlocked.Read(ref _lastEmitTick);
            if ((nowTick - prevEmit) / (double)Stopwatch.Frequency < 0.25) return;
            if (Interlocked.CompareExchange(ref _lastEmitTick, nowTick, prevEmit) != prevEmit) return;
        }

        AirDropTransferProgress snapshot;
        lock (_progressLock)
        {
            long netBytes = Math.Min(ExpectedBytes, Interlocked.Read(ref _networkBytesReceived));
            long bytes = state == AirDropTransferState.Completed ? ExpectedBytes : netBytes;
            double elapsed = _stopwatch.Elapsed.TotalSeconds;
            double avg = elapsed > 0.0001 ? bytes / elapsed : 0;
            double speed = state == AirDropTransferState.Completed ? avg : _speedEstimator.Update(elapsed, bytes);
            _peakSpeed = _speedEstimator.PeakBytesPerSec;
            double eta = speed > 1 ? Math.Max(0, (ExpectedBytes - bytes) / speed) : 0;
            snapshot = new AirDropTransferProgress
            {
                SessionId = Offer.SessionId,
                PeerInstanceId = Offer.SenderInstanceId,
                PeerName = Offer.SenderName,
                IsSending = false,
                BytesTransferred = bytes,
                TotalBytes = ExpectedBytes,
                SpeedBytesPerSec = speed,
                PeakBytesPerSec = _peakSpeed,
                ElapsedMs = _stopwatch.ElapsedMilliseconds,
                EtaSeconds = eta,
                FilesTotal = _plans.Count,
                State = state,
                Message = message
            };
        }
        _server.RaiseProgress(snapshot);
    }

    public List<string> GetFinalPaths() =>
        _plans.Values.OrderBy(p => p.FileId).Select(p => p.FinalPath).Where(p => !string.IsNullOrEmpty(p)).ToList();
}

public sealed class AirDropTransferServer : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailable,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    internal static readonly object FinalizeSync = new();
    private readonly FixedBufferPool _pool = new(32);
    private readonly ConcurrentDictionary<string, AirDropIncomingSessionState> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _instanceId;
    private string _deviceName;
    private Socket? _listener;
    private Thread? _acceptThread;
    private CancellationTokenSource? _cts;
    private int _listeningPort;
    private int _pendingOffers;
    private int _wasActiveFlag;
    private bool _disposed;

    public event Action<AirDropIncomingOfferEventArgs>? OfferReceived;
    public event Action<AirDropTransferProgress>? ProgressChanged;
    public event Action<AirDropTransferResult>? SessionCompleted;
    public event Action<bool>? ActiveTransfersChanged;

    public Func<AirDropBeacon>? BeaconProvider { get; set; }
    public Func<string, byte[]?>? AvatarProvider { get; set; }
    public Func<IReadOnlyList<AirDropEndpointInfo>>? LocalEndpointsProvider { get; set; }
    public Func<Socket, Stream, int, string, CancellationToken, Task>? RemoteControlRequestHandler { get; set; }
    public Func<Socket, Stream, int, string, CancellationToken, Task>? RemoteMediaOpenHandler { get; set; }
    public Func<Socket, Stream, int, string, CancellationToken, Task>? KvmConnectRequestHandler { get; set; }
    public int OfferTimeoutMs { get; set; } = 60000;
    public int ListeningPort => _listeningPort;
    public bool IsRunning => _cts is not null;
    public bool HasActiveTransfers => Volatile.Read(ref _pendingOffers) > 0 || _sessions.Values.Any(s => s.IsActiveSession);

    public AirDropTransferServer(string instanceId, string deviceName)
    {
        _instanceId = instanceId;
        _deviceName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim();
    }

    public void UpdateDeviceName(string? deviceName)
    {
        if (!string.IsNullOrWhiteSpace(deviceName))
            _deviceName = deviceName!.Trim();
    }

    public int Start()
    {
        if (_cts is not null) return _listeningPort;
        _disposed = false;
        _cts = new CancellationTokenSource();
        Socket? bound = null;
        int chosenPort = 0;

        for (int port = AirDropConstants.DefaultTransferPort; port <= AirDropConstants.MaxTransferPort; port++)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.ExclusiveAddressUse = true;
                socket.Bind(new IPEndPoint(IPAddress.Any, port));
                socket.Listen(64);
                bound = socket;
                chosenPort = port;
                break;
            }
            catch (SocketException)
            {
                try { socket.Close(); } catch { }
            }
        }

        if (bound is null)
        {
            _cts.Dispose();
            _cts = null;
            throw new InvalidOperationException($"No available TCP port in range {AirDropConstants.DefaultTransferPort}-{AirDropConstants.MaxTransferPort}.");
        }

        _listener = bound;
        _listeningPort = chosenPort;
        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "502ClipAirDropTcp" };
        _acceptThread.Start();
        return chosenPort;
    }

    public void Stop()
    {
        var cts = _cts;
        _cts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }
        var listener = _listener;
        _listener = null;
        if (listener is not null)
        {
            try { listener.Close(); } catch { }
            try { listener.Dispose(); } catch { }
        }
        foreach (var kv in _sessions)
        {
            try { kv.Value.AbortAndCleanup("Server stopped.", canceled: true); } catch { }
        }
        _sessions.Clear();
        NotifyActiveTransfersChanged();
        cts?.Dispose();
    }

    private void NotifyActiveTransfersChanged()
    {
        int cur = HasActiveTransfers ? 1 : 0;
        if (Interlocked.Exchange(ref _wasActiveFlag, cur) != cur)
        {
            try { ActiveTransfersChanged?.Invoke(cur != 0); } catch { }
        }
    }

    public void CancelAllTransfers(string reason = "Canceled")
    {
        foreach (var kv in _sessions)
        {
            try { kv.Value.MarkCanceled(reason); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private void AcceptLoop()
    {
        while (_cts is not null && !_cts.IsCancellationRequested)
        {
            Socket? client = null;
            try
            {
                client = _listener?.Accept();
            }
            catch (SocketException)
            {
                if (_cts is null || _cts.IsCancellationRequested) break;
                continue;
            }
            catch
            {
                break;
            }
            if (client is null) continue;
            var captured = client;
            _ = Task.Run(() => HandleClientAsync(captured));
        }
    }

    internal void RaiseProgress(AirDropTransferProgress snapshot)
    {
        try { ProgressChanged?.Invoke(snapshot); } catch { }
    }

    private void RaiseCompleted(AirDropTransferResult result)
    {
        try { SessionCompleted?.Invoke(result); } catch { }
    }

    private async Task HandleClientAsync(Socket socket)
    {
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

            AirDropFraming.ConfigureHighThroughputSocket(socket);
            string remoteIp = (socket.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "0.0.0.0";

            using (socket)
            using (var stream = new NetworkStream(socket, ownsSocket: true))
            {
                var header = new byte[AirDropConstants.HeaderSize];
                var ct = _cts?.Token ?? CancellationToken.None;
                using (AirDropFraming.BindSocketCancellation(socket, ct))
                {
                    if (!await AirDropFraming.ReadFrameHeaderAsync(stream, header, ct).ConfigureAwait(false)) return;
                    var cmd = AirDropFraming.GetCommand(header);
                    int len = AirDropFraming.GetPayloadLength(header);

                    switch (cmd)
                    {
                        case AirDropCommand.PingProbe:
                            if (len > 0) await AirDropFraming.ReadPayloadAsync(stream, len, ct).ConfigureAwait(false);
                            await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.PongProbe, BuildBeaconSafe(), ct).ConfigureAwait(false);
                            return;

                        case AirDropCommand.AvatarRequest:
                            var req = await AirDropFraming.ReadJsonPayloadAsync<AirDropAvatarRequest>(stream, len, ct).ConfigureAwait(false);
                            byte[]? png = !string.IsNullOrWhiteSpace(req?.PetHash) ? AvatarProvider?.Invoke(req!.PetHash) : null;
                            if (png is not null && png.Length > 0 && png.Length <= AirDropConstants.MaxAvatarPayloadBytes)
                                await AirDropFraming.WriteFrameAsync(stream, AirDropCommand.AvatarResponse, png, ct).ConfigureAwait(false);
                            else
                                await AirDropFraming.WriteFrameAsync(stream, AirDropCommand.AvatarResponse, Array.Empty<byte>(), ct).ConfigureAwait(false);
                            return;

                        case AirDropCommand.Offer:
                            var offer = await AirDropFraming.ReadJsonPayloadAsync<AirDropOffer>(stream, len, ct).ConfigureAwait(false);
                            await HandleOfferAsync(stream, offer, remoteIp, ct).ConfigureAwait(false);
                            return;

                        case AirDropCommand.StripeOpen:
                            var stripeAuth = await AirDropFraming.ReadJsonPayloadAsync<AirDropStripeOpenAuth>(stream, len, ct).ConfigureAwait(false);
                            await HandleStripeAsync(socket, stream, stripeAuth, ct).ConfigureAwait(false);
                            return;

                        case AirDropCommand.SmallStreamOpen:
                            var smallAuth = await AirDropFraming.ReadJsonPayloadAsync<AirDropSmallStreamOpenAuth>(stream, len, ct).ConfigureAwait(false);
                            await HandleSmallStreamAsync(socket, stream, smallAuth, ct).ConfigureAwait(false);
                            return;

                        case AirDropCommand.RemoteControlRequest:
                            if (RemoteControlRequestHandler is not null)
                            {
                                try
                                {
                                    await RemoteControlRequestHandler(socket, stream, len, remoteIp, ct).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) { }
                                catch (IOException) { }
                                catch (SocketException) { }
                                catch (Exception ex)
                                {
                                    AppLogger.LogError("AirDropTransferServer.RemoteControlRequest", ex);
                                }
                            }
                            return;

                        case AirDropCommand.RemoteMediaOpen:
                            if (RemoteMediaOpenHandler is not null)
                            {
                                try
                                {
                                    await RemoteMediaOpenHandler(socket, stream, len, remoteIp, ct).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) { }
                                catch (IOException) { }
                                catch (SocketException) { }
                                catch (Exception ex)
                                {
                                    AppLogger.LogError("AirDropTransferServer.RemoteMediaOpen", ex);
                                }
                            }
                            return;

                        case AirDropCommand.KvmConnectRequest:
                            if (KvmConnectRequestHandler is not null)
                            {
                                try
                                {
                                    await KvmConnectRequestHandler(socket, stream, len, remoteIp, ct).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) { }
                                catch (IOException) { }
                                catch (SocketException) { }
                                catch (Exception ex)
                                {
                                    AppLogger.LogError("AirDropTransferServer.KvmConnectRequest", ex);
                                }
                            }
                            return;
                    }
                }
            }
        }
        catch { }
    }

    private AirDropBeacon BuildBeaconSafe()
    {
        try
        {
            var b = BeaconProvider?.Invoke();
            if (b is not null) return b;
        }
        catch { }
        return new AirDropBeacon
        {
            InstanceId = _instanceId,
            DeviceName = _deviceName,
            OsLabel = "Windows",
            TcpPort = _listeningPort
        };
    }

    private async Task HandleOfferAsync(NetworkStream stream, AirDropOffer? offer, string remoteIp, CancellationToken ct)
    {
        if (offer is null || string.IsNullOrWhiteSpace(offer.SessionId))
        {
            await SafeWriteRejectAsync(stream, offer?.SessionId, "Invalid offer", ct).ConfigureAwait(false);
            return;
        }

        var args = new AirDropIncomingOfferEventArgs(offer, remoteIp);
        Interlocked.Increment(ref _pendingOffers);
        NotifyActiveTransfersChanged();
        AirDropOfferDecision decision;
        try
        {
            if (OfferReceived is null)
            {
                await SafeWriteRejectAsync(stream, offer.SessionId, "Receiver not ready", ct).ConfigureAwait(false);
                return;
            }
            OfferReceived.Invoke(args);
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            int waitMs = OfferTimeoutMs > 0 ? OfferTimeoutMs : 60000;
            var winnerDelay = await Task.WhenAny(args.Decision, Task.Delay(waitMs, delayCts.Token)).ConfigureAwait(false);
            if (winnerDelay != args.Decision)
            {
                args.MarkExpired("Timeout");
                decision = AirDropOfferDecision.Reject("Timeout");
            }
            else
            {
                decision = await args.Decision.ConfigureAwait(false);
                try { delayCts.Cancel(); } catch { }
            }
        }
        catch (OperationCanceledException)
        {
            decision = AirDropOfferDecision.Reject("Stopped");
        }
        finally
        {
            Interlocked.Decrement(ref _pendingOffers);
            NotifyActiveTransfersChanged();
        }

        if (!decision.Allow || string.IsNullOrWhiteSpace(decision.SaveDirectory))
        {
            await SafeWriteRejectAsync(stream, offer.SessionId, decision.Reason ?? "Rejected", ct).ConfigureAwait(false);
            return;
        }

        string saveDir = decision.SaveDirectory!;
        string token = Guid.NewGuid().ToString("N");
        string safeTag = token.Substring(0, 8);
        var session = new AirDropIncomingSessionState(this, offer, token, saveDir);

        try
        {
            string fullSaveDir = Path.GetFullPath(saveDir);
            Directory.CreateDirectory(fullSaveDir);

            if (!offer.IsClipboard)
            {
                long requiredBytes = offer.Files.Where(f => f is not null && f.Size > 0).Sum(f => f.Size);
                if (!HasSufficientDiskSpace(fullSaveDir, requiredBytes, out string? spaceErr))
                {
                    await SafeWriteRejectAsync(stream, offer.SessionId, spaceErr ?? "Insufficient disk space", ct).ConfigureAwait(false);
                    return;
                }

                if (offer.Files.Count == 0)
                {
                    await SafeWriteRejectAsync(stream, offer.SessionId, "Empty file list", ct).ConfigureAwait(false);
                    return;
                }

                var usedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in offer.Files)
                {
                    if (entry is null) continue;
                    if (entry.Size < 0) throw new InvalidDataException("Invalid file size.");
                    if (session.TryGetPlan(entry.FileId, out _)) throw new InvalidDataException("Duplicate file id.");

                    string target = SafePathSanitizer.ResolveSafePath(saveDir, entry.RelativePath);
                    target = MakeUniqueTarget(target, usedTargets);
                    string? parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent)) CreateDirectoriesTracked(parent!, fullSaveDir, session);

                    var plan = new AirDropIncomingFilePlan
                    {
                        FileId = entry.FileId,
                        RelativePath = entry.RelativePath,
                        FinalPath = target,
                        PartPath = $"{target}.{safeTag}{AirDropConstants.PartFileExtension}",
                        Size = entry.Size,
                        LastWriteUtcTicks = entry.LastWriteUtcTicks
                    };

                    if (plan.Size >= AirDropConstants.StripeThreshold)
                    {
                        int totalChunks = checked((int)((plan.Size + AirDropConstants.ChunkSize - 1) / AirDropConstants.ChunkSize));
                        plan.TotalChunks = totalChunks;
                        plan.ChunkFlags = new int[totalChunks];
                        using var pre = new FileStream(plan.PartPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 65536, FileOptions.None);
                        pre.SetLength(plan.Size);
                    }
                    session.AddPlan(plan);
                }

                if (session.FileCount == 0)
                {
                    await SafeWriteRejectAsync(stream, offer.SessionId, "Empty file list", ct).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            session.CleanupParts();
            await SafeWriteRejectAsync(stream, offer.SessionId, ex.Message, ct).ConfigureAwait(false);
            return;
        }

        if (!_sessions.TryAdd(offer.SessionId, session))
        {
            session.CleanupParts();
            await SafeWriteRejectAsync(stream, offer.SessionId, "Session conflict", ct).ConfigureAwait(false);
            return;
        }
        NotifyActiveTransfersChanged();

        bool hasBigFiles = !offer.IsClipboard && session.Plans.Any(p => p.Size >= AirDropConstants.StripeThreshold);
        int agreedStreams = Math.Max(2, Math.Min(8, offer.RecommendedStreams > 0 ? offer.RecommendedStreams : 2));
        if (!hasBigFiles)
            agreedStreams = 1;
        else
            session.StartDiskWriter(_pool);

        var accept = new AirDropAccept
        {
            SessionId = offer.SessionId,
            Token = token,
            AgreedStreams = agreedStreams,
            ChunkSize = AirDropConstants.ChunkSize
        };

        try
        {
            await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.Accept, accept, ct).ConfigureAwait(false);
        }
        catch
        {
            _sessions.TryRemove(offer.SessionId, out _);
            NotifyActiveTransfersChanged();
            await session.AbortAndCleanupAsync("Failed to send accept", canceled: false).ConfigureAwait(false);
            return;
        }

        session.BeginTransfer();

        if (offer.IsClipboard)
        {
            session.RaiseProgressForce(AirDropTransferState.Completed, null);
            _sessions.TryRemove(offer.SessionId, out _);
            NotifyActiveTransfersChanged();
            RaiseCompleted(new AirDropTransferResult
            {
                SessionId = offer.SessionId,
                PeerInstanceId = offer.SenderInstanceId,
                PeerName = offer.SenderName,
                IsSending = false,
                Success = true,
                SaveDirectory = saveDir,
                ElapsedMs = session.ElapsedMs,
                TotalBytes = offer.TotalBytes,
                IsClipboard = true,
                ClipboardTitle = offer.ClipboardTitle,
                ClipboardText = offer.ClipboardText,
                ClipboardFormats = offer.ClipboardFormats
            });
            try
            {
                await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.Done, new AirDropDone
                {
                    SessionId = offer.SessionId,
                    Success = true,
                    ElapsedMs = session.ElapsedMs
                }, ct).ConfigureAwait(false);
            }
            catch { }
            return;
        }

        session.RaiseProgressForce(AirDropTransferState.Transferring, null);

        using var tickerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tickerTask = Task.Run(async () =>
        {
            while (!tickerCts.Token.IsCancellationRequested)
            {
                try { await Task.Delay(250, tickerCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                session.EmitPeriodicProgress();
            }
        });

        var controlReadTask = ReadControlFrameAsync(stream, ct);
        var winner = await Task.WhenAny(session.Completion, controlReadTask).ConfigureAwait(false);
        try { tickerCts.Cancel(); } catch { }
        try { await tickerTask.ConfigureAwait(false); } catch { }

        if (winner == session.Completion)
        {
            bool ok = await session.Completion.ConfigureAwait(false);
            if (ok)
            {
                await session.DrainWorkersAsync(5000, graceful: true).ConfigureAwait(false);
                await session.StopAndDrainDiskWriterAsync().ConfigureAwait(false);
                bool finalized = session.FinalizeFiles(out string? finalError);
                try
                {
                    await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.Done, new AirDropDone
                    {
                        SessionId = offer.SessionId,
                        Success = finalized,
                        VerifiedFiles = finalized ? session.FileCount : 0,
                        ElapsedMs = session.ElapsedMs,
                        Error = finalError
                    }, ct).ConfigureAwait(false);
                }
                catch { }

                session.RaiseProgressForce(finalized ? AirDropTransferState.Completed : AirDropTransferState.Failed, finalError);
                _sessions.TryRemove(offer.SessionId, out _);
                NotifyActiveTransfersChanged();
                double sec = Math.Max(0.001, session.ElapsedMs / 1000.0);
                RaiseCompleted(new AirDropTransferResult
                {
                    SessionId = offer.SessionId,
                    PeerInstanceId = offer.SenderInstanceId,
                    PeerName = offer.SenderName,
                    IsSending = false,
                    Success = finalized,
                    Error = finalError,
                    SaveDirectory = saveDir,
                    FileCount = session.FileCount,
                    TotalBytes = session.ExpectedBytes,
                    ElapsedMs = session.ElapsedMs,
                    AverageSpeed = session.ExpectedBytes / sec,
                    PeakSpeed = session.PeakSpeed,
                    FilePaths = finalized ? session.GetFinalPaths() : new List<string>()
                });
                return;
            }
        }
        else
        {
            string? cancelReason = await controlReadTask.ConfigureAwait(false);
            session.MarkCanceled(cancelReason ?? "Sender canceled");
        }

        string failReason = session.Fault ?? (session.Canceled ? "Canceled" : "Transfer failed");
        await session.AbortAndCleanupAsync(failReason, session.Canceled).ConfigureAwait(false);
        try
        {
            if (session.Canceled)
            {
                await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.Cancel,
                    new AirDropCancelPayload { SessionId = offer.SessionId, Reason = failReason }, ct).ConfigureAwait(false);
            }
            else
            {
                await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.Done,
                    new AirDropDone { SessionId = offer.SessionId, Success = false, Error = failReason, ElapsedMs = session.ElapsedMs }, ct).ConfigureAwait(false);
            }
        }
        catch { }

        session.RaiseProgressForce(session.Canceled ? AirDropTransferState.Canceled : AirDropTransferState.Failed, failReason);
        _sessions.TryRemove(offer.SessionId, out _);
        NotifyActiveTransfersChanged();
        RaiseCompleted(new AirDropTransferResult
        {
            SessionId = offer.SessionId,
            PeerInstanceId = offer.SenderInstanceId,
            PeerName = offer.SenderName,
            IsSending = false,
            Success = false,
            Canceled = session.Canceled,
            Error = failReason,
            SaveDirectory = saveDir,
            FileCount = session.FileCount,
            TotalBytes = session.ExpectedBytes,
            ElapsedMs = session.ElapsedMs,
            PeakSpeed = session.PeakSpeed
        });
    }

    private async Task<string?> ReadControlFrameAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[AirDropConstants.HeaderSize];
        while (!ct.IsCancellationRequested)
        {
            if (!await AirDropFraming.ReadFrameHeaderAsync(stream, header, ct).ConfigureAwait(false))
                return "Disconnected";
            var cmd = AirDropFraming.GetCommand(header);
            int len = AirDropFraming.GetPayloadLength(header);
            if (cmd == AirDropCommand.Cancel)
            {
                var cancel = await AirDropFraming.ReadJsonPayloadAsync<AirDropCancelPayload>(stream, len, ct).ConfigureAwait(false);
                return cancel?.Reason ?? "Canceled";
            }
            if (len > 0) await AirDropFraming.ReadPayloadAsync(stream, len, ct).ConfigureAwait(false);
        }
        return "Stopped";
    }

    private async Task HandleStripeAsync(Socket socket, NetworkStream stream, AirDropStripeOpenAuth? auth, CancellationToken ct)
    {
        if (auth is null || string.IsNullOrWhiteSpace(auth.SessionId) || string.IsNullOrWhiteSpace(auth.Token)) return;
        if (!_sessions.TryGetValue(auth.SessionId, out var session)) return;
        if (!string.Equals(session.Token, auth.Token, StringComparison.Ordinal)) return;
        if (!session.TryEnterWorker(socket)) return;

        byte[]? buffer = null;
        var header = new byte[AirDropConstants.HeaderSize];
        var stripeMeta = new byte[AirDropConstants.StripeHeaderSize];

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, session.TokenIo);
            using (AirDropFraming.BindSocketCancellation(socket, linked.Token))
            {
                while (!linked.Token.IsCancellationRequested && !session.IsAborted && !session.IsFinalizing)
                {
                    if (!await AirDropFraming.ReadFrameHeaderAsync(stream, header, linked.Token).ConfigureAwait(false))
                        break;
                    var cmd = AirDropFraming.GetCommand(header);
                    int payloadLen = AirDropFraming.GetPayloadLength(header);
                    if (cmd == AirDropCommand.Cancel)
                    {
                        var c = await AirDropFraming.ReadJsonPayloadAsync<AirDropCancelPayload>(stream, payloadLen, linked.Token).ConfigureAwait(false);
                        session.MarkCanceled(c?.Reason ?? "Canceled");
                        break;
                    }
                    if (cmd != AirDropCommand.StripeChunk) throw new InvalidDataException("Unexpected frame in stripe stream.");
                    if (payloadLen < AirDropConstants.StripeHeaderSize) throw new InvalidDataException("Stripe frame too short.");

                    await AirDropFraming.ReadExactAsync(stream, stripeMeta, 0, AirDropConstants.StripeHeaderSize, linked.Token).ConfigureAwait(false);
                    int fileId = AirDropFraming.ReadInt32(stripeMeta, 0);
                    long offset = AirDropFraming.ReadInt64(stripeMeta, 4);
                    int length = AirDropFraming.ReadInt32(stripeMeta, 12);
                    ulong expectedHash = AirDropFraming.ReadUInt64(stripeMeta, 16);

                    if (length < 0 || length > FixedBufferPool.BlockSize || payloadLen != AirDropConstants.StripeHeaderSize + length)
                        throw new InvalidDataException("Invalid stripe payload length.");

                    buffer ??= _pool.Rent();
                    await AirDropFraming.ReadExactAsync(
                        stream,
                        buffer,
                        0,
                        length,
                        n => session.AddNetworkBytes(n),
                        linked.Token).ConfigureAwait(false);
                    ulong actualHash = XxHash64.Compute(buffer, 0, length);
                    if (actualHash != expectedHash) throw new InvalidDataException("Stripe checksum mismatch.");

                    session.EnqueueStripeWrite(fileId, offset, buffer, length);
                    buffer = null; // Ownership transferred to disk writer
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!session.IsAborted && !session.IsFinalizing)
                session.Fail(ex.Message);
        }
        finally
        {
            if (buffer is not null) _pool.Return(buffer);
            session.ExitWorker(socket);
        }
    }

    private async Task HandleSmallStreamAsync(Socket socket, NetworkStream stream, AirDropSmallStreamOpenAuth? auth, CancellationToken ct)
    {
        if (auth is null || string.IsNullOrWhiteSpace(auth.SessionId) || string.IsNullOrWhiteSpace(auth.Token)) return;
        if (!_sessions.TryGetValue(auth.SessionId, out var session)) return;
        if (!string.Equals(session.Token, auth.Token, StringComparison.Ordinal)) return;
        if (!session.TryEnterWorker(socket)) return;

        byte[] buffer = _pool.Rent();
        var header = new byte[AirDropConstants.HeaderSize];
        var meta = new byte[AirDropConstants.SmallHeaderSize];

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, session.TokenIo);
            using (AirDropFraming.BindSocketCancellation(socket, linked.Token))
            {
                while (!linked.Token.IsCancellationRequested && !session.IsAborted && !session.IsFinalizing)
                {
                    if (!await AirDropFraming.ReadFrameHeaderAsync(stream, header, linked.Token).ConfigureAwait(false))
                        break;
                    var cmd = AirDropFraming.GetCommand(header);
                    int payloadLen = AirDropFraming.GetPayloadLength(header);
                    if (cmd == AirDropCommand.Cancel)
                    {
                        var c = await AirDropFraming.ReadJsonPayloadAsync<AirDropCancelPayload>(stream, payloadLen, linked.Token).ConfigureAwait(false);
                        session.MarkCanceled(c?.Reason ?? "Canceled");
                        break;
                    }
                    if (cmd != AirDropCommand.SmallFileFrame) throw new InvalidDataException("Unexpected frame in small stream.");
                    if (payloadLen < AirDropConstants.SmallHeaderSize) throw new InvalidDataException("Small file frame too short.");

                    await AirDropFraming.ReadExactAsync(stream, meta, 0, AirDropConstants.SmallHeaderSize, linked.Token).ConfigureAwait(false);
                    int fileId = AirDropFraming.ReadInt32(meta, 0);
                    long size = AirDropFraming.ReadInt64(meta, 4);
                    ulong expectedHash = AirDropFraming.ReadUInt64(meta, 12);

                    if (!session.TryGetPlan(fileId, out var plan) || plan is null)
                        throw new InvalidDataException("Unknown file id.");
                    if (size != plan.Size || size < 0 || size > FixedBufferPool.BlockSize || payloadLen != AirDropConstants.SmallHeaderSize + size)
                        throw new InvalidDataException("Small file size mismatch.");

                    int intSize = (int)size;
                    if (intSize > 0)
                        await AirDropFraming.ReadExactAsync(
                            stream,
                            buffer,
                            0,
                            intSize,
                            n => session.AddNetworkBytes(n),
                            linked.Token).ConfigureAwait(false);

                    ulong actualHash = XxHash64.Compute(buffer, 0, intSize);
                    if (actualHash != expectedHash)
                        throw new InvalidDataException("Small file checksum mismatch.");

                    using (var fs = new FileStream(plan.PartPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.None))
                    {
                        session.RegisterStream(fs);
                        try
                        {
                            if (intSize > 0) fs.Write(buffer, 0, intSize);
                        }
                        finally
                        {
                            session.UnregisterStream(fs);
                        }
                    }

                    session.MarkSmallFileCompleted(plan, size);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!session.IsAborted && !session.IsFinalizing)
                session.Fail(ex.Message);
        }
        finally
        {
            _pool.Return(buffer);
            session.ExitWorker(socket);
        }
    }

    private static async Task SafeWriteRejectAsync(NetworkStream stream, string? sessionId, string reason, CancellationToken ct)
    {
        try
        {
            await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.Reject, new AirDropReject
            {
                SessionId = sessionId ?? string.Empty,
                Reason = reason
            }, ct).ConfigureAwait(false);
        }
        catch { }
    }

    private static bool HasSufficientDiskSpace(string directory, long requiredBytes, out string? error)
    {
        error = null;
        if (requiredBytes <= 0) return true;
        try
        {
            if (GetDiskFreeSpaceEx(directory, out ulong freeBytes, out _, out _))
            {
                if (freeBytes < (ulong)requiredBytes)
                {
                    error = $"Insufficient disk space (need {ClipContentHelper.FormatBytes(requiredBytes)}, free {ClipContentHelper.FormatBytes((long)Math.Min(long.MaxValue, freeBytes))}).";
                    return false;
                }
            }
        }
        catch { }
        return true;
    }

    private static string MakeUniqueTarget(string target, HashSet<string> usedTargets)
    {
        if (usedTargets.Add(target) && !File.Exists(target) && !Directory.Exists(target))
            return target;

        string dir = Path.GetDirectoryName(target) ?? AppContext.BaseDirectory;
        string name = Path.GetFileNameWithoutExtension(target);
        string ext = Path.GetExtension(target);
        for (int i = 1; i < 10000; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate) && usedTargets.Add(candidate))
                return candidate;
        }
        string fallback = Path.Combine(dir, $"{name}_{Guid.NewGuid():N}{ext}");
        usedTargets.Add(fallback);
        return fallback;
    }

    private static void CreateDirectoriesTracked(string dir, string root, AirDropIncomingSessionState session)
    {
        var toCreate = new Stack<string>();
        string? cur = Path.GetFullPath(dir);
        string normRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        while (!string.IsNullOrEmpty(cur) &&
               cur!.Length > normRoot.Length &&
               !Directory.Exists(cur))
        {
            toCreate.Push(cur);
            cur = Path.GetDirectoryName(cur);
        }
        while (toCreate.Count > 0)
        {
            string next = toCreate.Pop();
            Directory.CreateDirectory(next);
            session.TrackCreatedDirectory(next);
        }
    }
}
