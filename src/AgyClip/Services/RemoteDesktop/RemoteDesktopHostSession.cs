using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;

namespace AgyClip.Services.RemoteDesktop;

/// <summary>
/// Active Host-side LAN remote desktop session.
/// Runs the zero-copy GPU capture -> D3D11 VideoProcessor -> HW H.264 pipeline with timeBeginPeriod(1),
/// dedicated async media sender, prioritized FIFO control sender (so file chunks never block cursor/sync),
/// guaranteed Frame-0 keyframe delivery, and crash-free ordered teardown.
/// </summary>
public sealed class RemoteDesktopHostSession : IDisposable
{
    private const int HeartbeatTimeoutMs = 10_000;
    private const int MaxInFlightFrames = 6;

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeEndPeriod(uint uPeriod);

    private readonly Socket _controlSocket;
    private readonly RemoteCryptoChannel _controlChannel;
    private readonly IRemoteInputInjector _injector;
    private readonly Func<List<RemoteDisplayInfo>> _displayEnumerator;
    private readonly Func<RemoteDisplayInfo, IRemoteScreenCapturer> _capturerFactory;
    private readonly Func<RemoteDisplayInfo, byte[], bool> _helperFrameCapturer;
    private readonly Func<IntPtr, RemoteWindowBoundsSnapshot> _windowBoundsResolver;
    private readonly Func<IntPtr, uint, Rectangle, List<Rectangle>> _foreignOcclusionResolver;
    private readonly Func<int, int, uint, bool> _isPointInAllowedProcess;
    private readonly Func<uint, bool> _isForegroundAllowedProcess;
    private readonly bool _useDefaultPointAllowed;
    private readonly bool _useDefaultForegroundAllowed;
    private readonly Func<IntPtr, uint, IReadOnlyCollection<long>?, IReadOnlyList<RemoteDisplayInfo>, RemoteLockedWindowVisualSet> _lockedWindowVisualSetResolver;
    private readonly Func<IntPtr, bool> _isWindowInMoveSize;
    private readonly uint _selfProcessId;
    private readonly Func<int, int, uint, bool> _isProtectedHostUiAtPoint;
    private readonly Func<uint, bool> _isForegroundProtectedProcess;
    private readonly Func<uint, Rectangle, List<Rectangle>> _selfWindowOcclusionResolver;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<bool> _sessionEndedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<RemoteCryptoChannel> _mediaReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _stateLock = new();

    // Prioritized FIFO control send queues (never use unordered Task.Run)
    private readonly ConcurrentQueue<(RemoteFrameType Type, byte[] Payload)> _highCtrlQueue = new();
    private readonly ConcurrentQueue<(RemoteFrameType Type, byte[] Payload)> _lowCtrlQueue = new();
    private readonly object _cursorMoveLock = new();
    private bool _hasPendingCursorMove;
    private byte[]? _pendingCursorMoveBytes;
    private readonly SemaphoreSlim _ctrlSendSignal = new(0);

    // 6-slot overlapping FIFO media queue so Capture+Encode overlaps Encrypt+TCP-Send without blocking at 60 FPS
    private readonly ConcurrentQueue<(RemoteFrameType Type, byte[] Payload, uint Seq)> _mediaQueue = new();
    private const int MaxMediaQueueDepth = 6;
    private readonly AutoResetEvent _mediaSlotAvailable = new(true);
    private readonly AutoResetEvent _captureWakeEvent = new(false);
    private readonly SemaphoreSlim _mediaSendSignal = new(0);

    // Dedicated ordered FIFO input queue so clipboard commits / file chunks NEVER block RunAsync
    private enum HostInputKind : byte
    {
        MouseMove = 0,
        MouseButton = 1,
        MouseWheel = 2,
        KeyEvent = 3,
        ReleaseAllInputs = 4,
        SpecialShortcut = 5
    }

    private readonly struct HostInputWorkItem
    {
        public readonly HostInputKind Kind;
        public readonly RemoteDisplayInfo? Display;
        public readonly ushort NormX;
        public readonly ushort NormY;
        public readonly RemoteMouseButtonKind MouseButton;
        public readonly bool IsDown;
        public readonly short DeltaY;
        public readonly short DeltaX;
        public readonly ushort Vk;
        public readonly ushort Scan;
        public readonly RemoteKeyFlags KeyFlags;
        public readonly RemoteSpecialShortcut Shortcut;

        public HostInputWorkItem(
            HostInputKind kind,
            RemoteDisplayInfo? display = null,
            ushort normX = 0,
            ushort normY = 0,
            RemoteMouseButtonKind mouseButton = RemoteMouseButtonKind.Left,
            bool isDown = false,
            short deltaY = 0,
            short deltaX = 0,
            ushort vk = 0,
            ushort scan = 0,
            RemoteKeyFlags keyFlags = RemoteKeyFlags.None,
            RemoteSpecialShortcut shortcut = RemoteSpecialShortcut.CtrlShiftEsc)
        {
            Kind = kind;
            Display = display;
            NormX = normX;
            NormY = normY;
            MouseButton = mouseButton;
            IsDown = isDown;
            DeltaY = deltaY;
            DeltaX = deltaX;
            Vk = vk;
            Scan = scan;
            KeyFlags = keyFlags;
            Shortcut = shortcut;
        }
    }

    private readonly ConcurrentQueue<HostInputWorkItem> _inputQueue = new();
    private readonly SemaphoreSlim _inputSignal = new(0);
    private Thread? _inputThread;
    private bool _ctrlHeld;
    private bool _shiftHeld;
    private bool _altHeld;
    private bool _winHeld;
    private volatile Action<int, int>? _beforeRemotePointerHook;

    // OpenUU-style pending clipboard commit barrier (prevents Ctrl+V racing ahead of async UI clipboard write)
    private readonly object _clipCommitLock = new();
    private int _pendingTextImageCommits;
    private int _pendingFileCommits;
    private long _lastClipCommittedTickMs;
    private RemoteClipboardCommitToken? _activeFileBatchToken;

    private Socket? _mediaSocket;
    private RemoteCryptoChannel? _mediaChannel;
    private Thread? _captureThread;
    private Task? _controlSendTask;
    private Task? _mediaSendTask;
    private List<RemoteDisplayInfo> _displays;
    private RemoteShareScope _shareScope = RemoteShareScope.FullScreen;
    private RemoteDisplayInfo? _activeLockedDisplay;
    private Rectangle _activeCropRelPx;
    private volatile IReadOnlyCollection<uint>? _activeAllowedAuxiliaryPids;
    private volatile bool _scopeChangeRequested;
    private volatile bool _isScopePlaceholderActive;
    private volatile int _selectedDisplayIndex;
    private volatile RemoteQualityPreset _qualityPreset;
    private volatile int _preferredBitrateMbps;
    private volatile int _targetFps = 60;
    private volatile bool _forceKeyFrameRequested = true;
    private volatile bool _displaySwitchRequested;
    private volatile bool _presetChangeRequested;
    private volatile bool _bitrateChangeRequested;
    private volatile bool _isForegroundElevated;
    private volatile bool _isSecureDesktop;
    private volatile bool _isSystemServiceActive;
    private volatile bool _isPrivacyScreenActive;
    private readonly RemoteClipboardFileReceiver _clipFileReceiver = new();
    private CancellationTokenSource? _clipFileSendCts;
    private readonly long[] _sentTimestampBySeq = new long[64];
    private readonly Stopwatch _sessionClock = Stopwatch.StartNew();
    private int _lastE2eMs;
    private int _sentVideoSeq;
    private int _lastAckedVideoSeq;
    private long _lastPeerActivityTickMs;
    private int _endedFlag;
    private int _finalizedFlag;
    private bool _disposed;

    public string SessionId { get; }
    public string MediaToken { get; }
    public string ViewerDeviceId { get; }
    public string ViewerName { get; }
    public string ViewerIp { get; }
    public RemoteAccessPermission Permission { get; private set; }
    public RemoteSessionKeys MediaKeys { get; }
    public Task SessionEndedTask => _sessionEndedTcs.Task;

    public event EventHandler<RemoteHostSessionInfo>? SessionInfoUpdated;
    public event EventHandler<RemoteClipboardPayload>? ClipboardReceived;
    public event EventHandler<RemoteClipboardFilesReadyEventArgs>? ClipboardFilesReceived;
    public event EventHandler<RemoteClipboardReceivedEventArgs>? ClipboardCommitReceived;
    public event EventHandler<RemoteClipboardFilesCommitEventArgs>? ClipboardFilesCommitReceived;
    public event EventHandler<RemotePrivacyScreenRequestEventArgs>? PrivacyScreenRequested;
    public event EventHandler<RemoteLiveSubtitlePayload>? SubtitleReceived;
    public event EventHandler? RemoteCopyShortcutInjected;
    public event EventHandler<string>? Ended;

    public RemoteDesktopHostSession(
        string sessionId,
        string mediaToken,
        string viewerDeviceId,
        string viewerName,
        string viewerIp,
        RemoteAccessPermission permission,
        RemoteQualityPreset initialQuality,
        int initialBitrateMbps,
        Socket controlSocket,
        RemoteCryptoChannel controlChannel,
        RemoteSessionKeys mediaKeys,
        IRemoteInputInjector injector,
        List<RemoteDisplayInfo> initialDisplays,
        Func<List<RemoteDisplayInfo>>? displayEnumerator = null,
        Func<RemoteDisplayInfo, IRemoteScreenCapturer>? capturerFactory = null,
        Func<RemoteDisplayInfo, byte[], bool>? helperFrameCapturer = null,
        RemoteShareScope? initialShareScope = null,
        Func<IntPtr, RemoteWindowBoundsSnapshot>? windowBoundsResolver = null,
        Func<IntPtr, uint, Rectangle, List<Rectangle>>? foreignOcclusionResolver = null,
        Func<int, int, uint, bool>? isPointInAllowedProcess = null,
        Func<uint, bool>? isForegroundAllowedProcess = null,
        Func<IntPtr, bool>? isWindowInMoveSize = null,
        uint? selfProcessId = null,
        Func<int, int, uint, bool>? isProtectedHostUiAtPoint = null,
        Func<uint, bool>? isForegroundProtectedProcess = null,
        Func<uint, Rectangle, List<Rectangle>>? selfWindowOcclusionResolver = null,
        Func<IntPtr, uint, IReadOnlyCollection<long>?, IReadOnlyList<RemoteDisplayInfo>, RemoteLockedWindowVisualSet>? lockedWindowVisualSetResolver = null)
    {
        SessionId = sessionId;
        MediaToken = mediaToken;
        ViewerDeviceId = viewerDeviceId;
        ViewerName = viewerName;
        ViewerIp = viewerIp;
        Permission = permission;
        _qualityPreset = initialQuality;
        _preferredBitrateMbps = initialBitrateMbps;
        _controlSocket = controlSocket;
        _controlChannel = controlChannel;
        MediaKeys = mediaKeys;
        _injector = injector;
        _displays = initialDisplays.Count > 0 ? initialDisplays : RemoteDisplayEnumerator.EnumerateDisplays();
        _displayEnumerator = displayEnumerator ?? RemoteDisplayEnumerator.EnumerateDisplays;
        _capturerFactory = capturerFactory ?? CreateBestCapturer;
        _helperFrameCapturer = helperFrameCapturer ?? ElevationHelperClient.CaptureShared.TryCaptureDesktopFrame;
        _windowBoundsResolver = windowBoundsResolver ?? RemoteShareScopeHelper.QueryWindowBounds;
        _foreignOcclusionResolver = foreignOcclusionResolver ?? RemoteShareScopeHelper.CollectForeignOcclusionRects;
        _useDefaultPointAllowed = isPointInAllowedProcess is null;
        _useDefaultForegroundAllowed = isForegroundAllowedProcess is null;
        _isPointInAllowedProcess = isPointInAllowedProcess ?? RemoteShareScopeHelper.IsPointInAllowedProcess;
        _isForegroundAllowedProcess = isForegroundAllowedProcess ?? RemoteShareScopeHelper.IsForegroundAllowedProcess;
        _selfProcessId = selfProcessId ?? (uint)Process.GetCurrentProcess().Id;
        _lockedWindowVisualSetResolver = lockedWindowVisualSetResolver ?? (
            windowBoundsResolver is null && foreignOcclusionResolver is null
                ? (hwnd, pid, excluded, displays) => RemoteShareScopeHelper.QueryLockedWindowVisualSet(hwnd, pid, excluded, displays, _selfProcessId)
                : (hwnd, pid, _, _) =>
                {
                    var snap = _windowBoundsResolver(hwnd);
                    if (snap.State != RemoteLockedWindowState.Available)
                        return new RemoteLockedWindowVisualSet(snap.State, Rectangle.Empty, Rectangle.Empty, false, Array.Empty<RemoteZOrderWindowRect>());

                    var foreignsRel = _foreignOcclusionResolver(hwnd, pid, snap.ScreenRectPx);
                    var zList = new List<RemoteZOrderWindowRect>(foreignsRel.Count + 1);
                    for (int i = 0; i < foreignsRel.Count; i++)
                    {
                        var fr = foreignsRel[i];
                        zList.Add(new RemoteZOrderWindowRect(
                            new Rectangle(snap.ScreenRectPx.Left + fr.Left, snap.ScreenRectPx.Top + fr.Top, fr.Width, fr.Height),
                            IsAllowed: false));
                    }
                    zList.Add(new RemoteZOrderWindowRect(snap.ScreenRectPx, IsAllowed: true));
                    return new RemoteLockedWindowVisualSet(snap.State, snap.ScreenRectPx, snap.ScreenRectPx, false, zList);
                });
        _isWindowInMoveSize = isWindowInMoveSize ?? RemoteShareScopeHelper.IsWindowInMoveSizeLoop;
        _isProtectedHostUiAtPoint = isProtectedHostUiAtPoint ?? RemoteShareScopeHelper.IsProtectedHostUiAtPoint;
        _isForegroundProtectedProcess = isForegroundProtectedProcess ?? RemoteShareScopeHelper.IsForegroundAllowedProcess;
        _selfWindowOcclusionResolver = selfWindowOcclusionResolver ?? RemoteShareScopeHelper.CollectUnexcludedProcessWindowRects;
        _shareScope = initialShareScope ?? RemoteShareScope.FullScreen;
        if (_shareScope.IsLocked)
            InitializeLockedDisplayLocked();
        _lastPeerActivityTickMs = Environment.TickCount;
        _isSystemServiceActive = _injector.IsSystemElevationActive();
        _isSecureDesktop = _injector.IsSecureDesktopActive();
        _isForegroundElevated = _isSecureDesktop || _injector.IsForegroundWindowElevated();
    }

    public void SetShareScope(RemoteShareScope? scope)
    {
        var effective = scope ?? RemoteShareScope.FullScreen;
        lock (_stateLock)
        {
            _shareScope = effective;
            if (effective.IsLocked)
            {
                InitializeLockedDisplayLocked();
            }
            else
            {
                _activeLockedDisplay = null;
                _activeCropRelPx = Rectangle.Empty;
            }
        }
        _activeAllowedAuxiliaryPids = null;
        _isScopePlaceholderActive = false;
        _scopeChangeRequested = true;
        _forceKeyFrameRequested = true;
        if (effective.IsLocked)
            EnqueueInput(new HostInputWorkItem(HostInputKind.ReleaseAllInputs));
        try { _captureWakeEvent.Set(); } catch { }
        SessionInfoUpdated?.Invoke(this, BuildInfo());
        EnqueueTopology();
    }

    private RemoteDisplayInfo InitializeLockedDisplayLocked()
    {
        Rectangle desired = new(_shareScope.RegionLeft, _shareScope.RegionTop, Math.Max(64, _shareScope.RegionWidth), Math.Max(64, _shareScope.RegionHeight));
        if (_shareScope.Mode == RemoteShareScopeMode.LockedWindow && _shareScope.WindowHwnd != 0)
        {
            var snap = _windowBoundsResolver(new IntPtr(_shareScope.WindowHwnd));
            if (snap.State == RemoteLockedWindowState.Available)
                desired = snap.ScreenRectPx;
        }

        if (RemoteShareScopeHelper.ResolveCropRectOnDisplay(desired, _displays, out int idx, out var rel, out var screen))
        {
            _selectedDisplayIndex = idx;
            _activeCropRelPx = rel;
            _activeLockedDisplay = new RemoteDisplayInfo
            {
                Index = 0,
                DeviceName = "LockedScope",
                Left = screen.Left,
                Top = screen.Top,
                Width = screen.Width,
                Height = screen.Height,
                IsPrimary = true,
                DpiScale = _displays[idx].DpiScale
            };
        }
        else
        {
            int w = Math.Max(64, desired.Width & ~1);
            int h = Math.Max(64, desired.Height & ~1);
            _activeCropRelPx = new Rectangle(0, 0, w, h);
            _activeLockedDisplay = new RemoteDisplayInfo
            {
                Index = 0,
                DeviceName = "LockedScope",
                Left = desired.Left,
                Top = desired.Top,
                Width = w,
                Height = h,
                IsPrimary = true,
                DpiScale = 1.0
            };
        }
        return _activeLockedDisplay;
    }

    public RemoteHostSessionInfo BuildInfo()
    {
        bool locked;
        RemoteShareScopeMode mode;
        string label;
        lock (_stateLock)
        {
            locked = _shareScope.IsLocked;
            mode = _shareScope.Mode;
            label = _shareScope.DisplayLabel;
        }
        return new RemoteHostSessionInfo
        {
            SessionId = SessionId,
            ViewerDeviceId = ViewerDeviceId,
            ViewerName = ViewerName,
            ViewerIp = ViewerIp,
            Permission = Permission,
            IsForegroundElevated = _isForegroundElevated,
            IsHostProcessElevated = _injector.IsCurrentProcessElevated(),
            IsSecureDesktop = _isSecureDesktop,
            IsSystemServiceActive = _isSystemServiceActive,
            IsShareScopeLocked = locked,
            ShareScopeMode = mode,
            ShareScopeLabel = label
        };
    }

    public RemoteDisplayTopologyPayload BuildTopologyPayload()
    {
        lock (_stateLock)
        {
            if (_shareScope.IsLocked)
            {
                var lockedDisp = _activeLockedDisplay ?? InitializeLockedDisplayLocked();
                var copy = new RemoteDisplayInfo
                {
                    Index = 0,
                    DeviceName = lockedDisp.DeviceName,
                    Left = lockedDisp.Left,
                    Top = lockedDisp.Top,
                    Width = lockedDisp.Width,
                    Height = lockedDisp.Height,
                    IsPrimary = true,
                    DpiScale = lockedDisp.DpiScale
                };
                return new RemoteDisplayTopologyPayload
                {
                    SelectedIndex = 0,
                    IsForegroundElevated = _isForegroundElevated,
                    IsHostProcessElevated = _injector.IsCurrentProcessElevated(),
                    IsSecureDesktop = _isSecureDesktop,
                    IsSystemServiceActive = _isSystemServiceActive,
                    IsShareScopeLocked = true,
                    ShareScopeMode = _shareScope.Mode,
                    ShareScopeLabel = _shareScope.DisplayLabel,
                    Displays = new List<RemoteDisplayInfo> { copy }
                };
            }

            return new RemoteDisplayTopologyPayload
            {
                SelectedIndex = _selectedDisplayIndex,
                IsForegroundElevated = _isForegroundElevated,
                IsHostProcessElevated = _injector.IsCurrentProcessElevated(),
                IsSecureDesktop = _isSecureDesktop,
                IsSystemServiceActive = _isSystemServiceActive,
                IsShareScopeLocked = false,
                ShareScopeMode = RemoteShareScopeMode.FullScreen,
                ShareScopeLabel = string.Empty,
                Displays = _displays.ToList()
            };
        }
    }

    public bool AttachMediaChannel(Socket mediaSocket, RemoteCryptoChannel mediaChannel)
    {
        lock (_stateLock)
        {
            if (_disposed || _mediaChannel is not null) return false;
            _mediaSocket = mediaSocket;
            _mediaChannel = mediaChannel;
        }
        return _mediaReadyTcs.TrySetResult(mediaChannel);
    }

    public async Task RunAsync(CancellationToken serverCt)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, serverCt);
        var ct = linked.Token;
        using var ctrlCancelReg = AirDropFraming.BindSocketCancellation(_controlSocket, ct);

        try
        {
            var waitMedia = await Task.WhenAny(_mediaReadyTcs.Task, Task.Delay(10_000, ct)).ConfigureAwait(false);
            if (waitMedia != _mediaReadyTcs.Task)
            {
                Stop("MediaTimeout");
                return;
            }

            _inputThread = new Thread(() => InputWorkerLoop(ct))
            {
                IsBackground = true,
                Name = "502Clip-RemoteHostInput",
                Priority = ThreadPriority.AboveNormal
            };
            _inputThread.SetApartmentState(ApartmentState.MTA);
            _inputThread.Start();

            _controlSendTask = Task.Run(() => ControlSendLoopAsync(ct), ct);
            _mediaSendTask = Task.Run(() => MediaSendLoopAsync(_mediaChannel!, ct), ct);
            StartCaptureThread(ct);
            _ = Task.Run(() => WatchdogLoopAsync(ct), ct);

            while (!ct.IsCancellationRequested)
            {
                var frame = await _controlChannel.ReceiveAsync(ct).ConfigureAwait(false);
                if (frame is null) break;

                Interlocked.Exchange(ref _lastPeerActivityTickMs, Environment.TickCount);
                HandleControlFrame(frame.Value);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteDesktopHostSession.RunAsync", ex);
        }
        finally
        {
            FinalizeSession("Disconnected");
        }
    }

    public void SendClipboardUpdate(RemoteClipboardPayload payload)
    {
        if (_disposed || _cts.IsCancellationRequested) return;
        EnqueueHighControl(RemoteFrameType.ClipboardSync, RemoteWireProtocol.SerializeJson(payload));
    }

    public void SendLiveSubtitle(RemoteLiveSubtitlePayload payload)
    {
        if (_disposed || _cts.IsCancellationRequested || payload is null) return;
        EnqueueHighControl(RemoteFrameType.LiveSubtitleUpdate, RemoteWireProtocol.SerializeJson(payload));
    }

    public void SetBeforeRemotePointerHook(Action<int, int>? hook) => _beforeRemotePointerHook = hook;

    public void SendPrivacyScreenState(bool isActive, string reasonCode)
    {
        _isPrivacyScreenActive = isActive;
        if (_disposed || _cts.IsCancellationRequested) return;
        byte[] json = RemoteWireProtocol.SerializeJson(new RemotePrivacyScreenStatePayload
        {
            IsActive = isActive,
            ReasonCode = reasonCode ?? string.Empty,
            HostOsBuild = AgyClip.Native.Win32ScreenCapture.GetOsBuildNumber()
        });
        EnqueueHighControl(RemoteFrameType.PrivacyScreenState, json);
    }

    public void SendClipboardFiles(IReadOnlyList<string> localPaths, Action<string>? onStatusHint = null)
    {
        if (_disposed || _cts.IsCancellationRequested || localPaths is null || localPaths.Count == 0)
            return;

        var oldCts = Interlocked.Exchange(ref _clipFileSendCts, new CancellationTokenSource());
        try { oldCts?.Cancel(); oldCts?.Dispose(); } catch { }
        var sendCts = _clipFileSendCts!;

        _ = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, sendCts.Token);
            try
            {
                var plan = RemoteClipboardFileTransfer.BuildBatchFromPaths(localPaths);
                if (plan.TooLarge)
                {
                    onStatusHint?.Invoke("TooLarge");
                    return;
                }
                if (plan.RootEntryNames.Count == 0)
                    return;
                if (plan.TotalBytes >= 5 * 1024 * 1024)
                    onStatusHint?.Invoke($"Syncing:{plan.RootEntryNames.Count}");

                Func<RemoteFrameType, byte[], CancellationToken, Task> sender =
                    plan.TotalBytes <= RemoteClipboardFileTransfer.FastSyncFileBytesThreshold
                        ? EnqueueHighControlAsync
                        : EnqueueLowControlAsync;

                await RemoteClipboardFileTransfer.SendBatchAsync(
                    sender,
                    plan,
                    linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLogger.LogError("RemoteDesktopHostSession.SendClipboardFiles", ex);
            }
        });
    }

    public void Stop(string reasonCode = "HostEnded")
    {
        if (Interlocked.Exchange(ref _endedFlag, 1) != 0) return;

        try
        {
            byte[] json = RemoteWireProtocol.SerializeJson(new RemoteDisconnectPayload { ReasonCode = reasonCode });
            EnqueueHighControl(RemoteFrameType.Disconnect, json);
            for (int i = 0; i < 8 && !_highCtrlQueue.IsEmpty; i++)
                Thread.Sleep(5);
        }
        catch { }

        try { _cts.Cancel(); } catch { }
        CompleteActiveFileBatchToken();
        lock (_clipCommitLock) { Monitor.PulseAll(_clipCommitLock); }
        try { _inputSignal.Release(); } catch { }
        try { _captureWakeEvent.Set(); } catch { }
        try { _mediaSlotAvailable.Set(); } catch { }
        try { _ctrlSendSignal.Release(); } catch { }
        try { _mediaSendSignal.Release(); } catch { }
        try { _controlSocket.Shutdown(SocketShutdown.Both); } catch { }
        try { _controlSocket.Close(); } catch { }
        try { _mediaSocket?.Shutdown(SocketShutdown.Both); } catch { }
        try { _mediaSocket?.Close(); } catch { }
        _mediaReadyTcs.TrySetCanceled();
        FinalizeSession(reasonCode);
    }

    private void FinalizeSession(string reason)
    {
        if (Interlocked.Exchange(ref _finalizedFlag, 1) != 0) return;

        _isPrivacyScreenActive = false;
        try { _cts.Cancel(); } catch { }
        CompleteActiveFileBatchToken();
        lock (_clipCommitLock) { Monitor.PulseAll(_clipCommitLock); }
        try { _inputSignal.Release(); } catch { }
        try { _captureWakeEvent.Set(); } catch { }
        try { _mediaSlotAvailable.Set(); } catch { }
        try { _ctrlSendSignal.Release(); } catch { }
        try { _mediaSendSignal.Release(); } catch { }
        try { _clipFileSendCts?.Cancel(); _clipFileSendCts?.Dispose(); _clipFileSendCts = null; } catch { }

        // Wait for input, capture & sender threads BEFORE releasing held inputs or disposing channels!
        try { _inputThread?.Join(1500); } catch { }
        _inputThread = null;
        try { _injector.ReleaseAllInputs(); } catch { }
        try { _captureThread?.Join(1500); } catch { }
        _captureThread = null;
        WaitTaskSafe(_mediaSendTask, 1500);
        WaitTaskSafe(_controlSendTask, 1500);

        try { _clipFileReceiver.Dispose(); } catch { }
        try { _mediaSocket?.Close(); } catch { }
        try { _controlSocket.Close(); } catch { }
        try { _mediaChannel?.Dispose(); } catch { }
        try { _controlChannel.Dispose(); } catch { }

        if (_sessionEndedTcs.TrySetResult(true))
        {
            try { Ended?.Invoke(this, reason); } catch { }
        }
    }

    private static void WaitTaskSafe(Task? task, int timeoutMs)
    {
        if (task is null) return;
        try { task.Wait(timeoutMs); } catch { }
    }

    private void EnqueueHighControl(RemoteFrameType type, byte[] payload)
    {
        if (_cts.IsCancellationRequested) return;
        _highCtrlQueue.Enqueue((type, payload));
        try { _ctrlSendSignal.Release(); } catch { }
    }

    private Task EnqueueHighControlAsync(RemoteFrameType type, byte[] payload, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || _cts.IsCancellationRequested) return Task.CompletedTask;
        EnqueueHighControl(type, payload);
        return Task.CompletedTask;
    }

    public RemoteClipboardCommitToken BeginPendingClipboardCommit(bool isFileBatch = false)
    {
        lock (_clipCommitLock)
        {
            if (isFileBatch) _pendingFileCommits++;
            else _pendingTextImageCommits++;
        }

        return new RemoteClipboardCommitToken(() =>
        {
            lock (_clipCommitLock)
            {
                if (isFileBatch) _pendingFileCommits = Math.Max(0, _pendingFileCommits - 1);
                else _pendingTextImageCommits = Math.Max(0, _pendingTextImageCommits - 1);
                _lastClipCommittedTickMs = Net48Compat.TickCount64;
                Monitor.PulseAll(_clipCommitLock);
            }
        });
    }

    public bool AwaitPendingClipboardCommits(int textImageTimeoutMs = 500, int fileTimeoutMs = 3000, int postCommitSettleMs = 12)
    {
        bool timedOut = false;
        var sw = Stopwatch.StartNew();
        lock (_clipCommitLock)
        {
            while ((_pendingTextImageCommits > 0 || _pendingFileCommits > 0) &&
                   !_cts.IsCancellationRequested && !_disposed)
            {
                int budgetMs = _pendingFileCommits > 0 ? fileTimeoutMs : textImageTimeoutMs;
                int remaining = budgetMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0)
                {
                    timedOut = true;
                    break;
                }
                Monitor.Wait(_clipCommitLock, remaining);
            }
        }

        if (!_cts.IsCancellationRequested && !_disposed && postCommitSettleMs > 0)
        {
            long committedAt = Volatile.Read(ref _lastClipCommittedTickMs);
            if (committedAt > 0)
            {
                long sinceCommit = Net48Compat.TickCount64 - committedAt;
                if (sinceCommit >= 0 && sinceCommit < postCommitSettleMs)
                    Thread.Sleep((int)(postCommitSettleMs - sinceCommit));
            }
        }

        return !timedOut;
    }

    private void CompleteActiveFileBatchToken()
    {
        var prev = Interlocked.Exchange(ref _activeFileBatchToken, null);
        prev?.Complete();
    }

    private void EnqueueInput(in HostInputWorkItem item)
    {
        if (_cts.IsCancellationRequested) return;
        _inputQueue.Enqueue(item);
        try { _inputSignal.Release(); } catch { }
    }

    private void InputWorkerLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    _inputSignal.Wait(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                while (!ct.IsCancellationRequested && _inputQueue.TryDequeue(out var item))
                {
                    try
                    {
                        ExecuteInputItem(in item);
                    }
                    catch (Exception ex)
                    {
                        AppLogger.LogError("RemoteDesktopHostSession.InputWorkerLoop", ex);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void ExecuteInputItem(in HostInputWorkItem item)
    {
        RemoteShareScope scope;
        lock (_stateLock) scope = _shareScope;
        bool scopeLocked = scope.IsLocked;
        bool placeholderActive = scopeLocked && _isScopePlaceholderActive;
        bool windowLocked = scope.Mode == RemoteShareScopeMode.LockedWindow && scope.WindowProcessId != 0;

        switch (item.Kind)
        {
            case HostInputKind.MouseMove:
                if (placeholderActive) break;
                if (item.Display is not null)
                {
                    var pointerHook = _beforeRemotePointerHook;
                    if (pointerHook is not null)
                    {
                        var (px, py) = RemoteShareScopeHelper.MapNormToScreenPixel(item.Display, item.NormX, item.NormY);
                        pointerHook(px, py);
                    }
                    _injector.InjectMouseMove(item.Display, item.NormX, item.NormY);
                }
                try { _captureWakeEvent.Set(); } catch { }
                break;

            case HostInputKind.MouseButton:
                if (item.Display is not null)
                {
                    var (px, py) = RemoteShareScopeHelper.MapNormToScreenPixel(item.Display, item.NormX, item.NormY);
                    if (item.IsDown)
                    {
                        if (placeholderActive) break;
                        if (_isPrivacyScreenActive && RemotePrivacyShellGuard.IsPointOnHighBandShellTrigger(px, py))
                            break;
                        if (scopeLocked)
                        {
                            if (_isProtectedHostUiAtPoint(px, py, _selfProcessId))
                                break;
                            if (windowLocked)
                            {
                                bool allowed = _useDefaultPointAllowed
                                    ? RemoteShareScopeHelper.IsPointInAllowedWindow(px, py, new IntPtr(scope.WindowHwnd), scope.WindowProcessId, _selfProcessId, scope.ExcludedSiblingHwnds, _activeAllowedAuxiliaryPids)
                                    : _isPointInAllowedProcess(px, py, scope.WindowProcessId);
                                if (!allowed)
                                    break;
                            }
                        }
                    }
                    _beforeRemotePointerHook?.Invoke(px, py);
                    _injector.InjectMouseButton(item.Display, item.NormX, item.NormY, item.MouseButton, item.IsDown);
                }
                try { _captureWakeEvent.Set(); } catch { }
                break;

            case HostInputKind.MouseWheel:
                if (placeholderActive) break;
                if (item.Display is not null)
                {
                    var (px, py) = RemoteShareScopeHelper.MapNormToScreenPixel(item.Display, item.NormX, item.NormY);
                    if (scopeLocked)
                    {
                        if (_isProtectedHostUiAtPoint(px, py, _selfProcessId))
                            break;
                        if (windowLocked)
                        {
                            bool allowed = _useDefaultPointAllowed
                                ? RemoteShareScopeHelper.IsPointInAllowedWindow(px, py, new IntPtr(scope.WindowHwnd), scope.WindowProcessId, _selfProcessId, scope.ExcludedSiblingHwnds, _activeAllowedAuxiliaryPids)
                                : _isPointInAllowedProcess(px, py, scope.WindowProcessId);
                            if (!allowed)
                                break;
                        }
                    }
                    _beforeRemotePointerHook?.Invoke(px, py);
                    _injector.InjectMouseWheel(item.Display, item.NormX, item.NormY, item.DeltaY, item.DeltaX);
                }
                try { _captureWakeEvent.Set(); } catch { }
                break;

            case HostInputKind.KeyEvent:
            {
                bool isUp = (item.KeyFlags & RemoteKeyFlags.KeyUp) != 0;
                bool isUnicode = (item.KeyFlags & RemoteKeyFlags.Unicode) != 0;
                if (!isUnicode)
                {
                    switch (item.Vk)
                    {
                        case 0x11:
                        case 0xA2:
                        case 0xA3:
                            _ctrlHeld = !isUp;
                            break;
                        case 0x10:
                        case 0xA0:
                        case 0xA1:
                            _shiftHeld = !isUp;
                            break;
                        case 0x12:
                        case 0xA4:
                        case 0xA5:
                            _altHeld = !isUp;
                            break;
                        case 0x5B:
                        case 0x5C:
                            _winHeld = !isUp;
                            break;
                    }
                }

                if (_isPrivacyScreenActive && !isUnicode)
                {
                    if (RemotePrivacyShellGuard.IsBlockedHighBandShellKey(item.Vk, _ctrlHeld, _shiftHeld, _altHeld, _winHeld))
                        break;
                    if (!isUp)
                        RemotePrivacyShellGuard.TryCloseForegroundIme();
                }

                if (!isUp && scopeLocked)
                {
                    if (placeholderActive) break;
                    if (RemoteShareScopeHelper.IsBlockedEscapeKey(item.Vk, _ctrlHeld, _shiftHeld, _altHeld))
                        break;
                    if (_selfProcessId != 0 && _isForegroundProtectedProcess(_selfProcessId))
                        break;
                    if (windowLocked)
                    {
                        bool allowedFg = _useDefaultForegroundAllowed
                            ? RemoteShareScopeHelper.IsForegroundAllowedWindow(new IntPtr(scope.WindowHwnd), scope.WindowProcessId, _selfProcessId, scope.ExcludedSiblingHwnds, _activeAllowedAuxiliaryPids)
                            : _isForegroundAllowedProcess(scope.WindowProcessId);
                        if (!allowedFg)
                            break;
                    }
                }

                // Wait for any in-flight clipboard sync (text, image, or file batch) before injecting paste!
                if (!isUp && !isUnicode && ((_ctrlHeld && !_altHeld && item.Vk == 0x56) || (_shiftHeld && !_ctrlHeld && !_altHeld && item.Vk == 0x2D)))
                    AwaitPendingClipboardCommits();

                _injector.InjectKey(item.Vk, item.Scan, item.KeyFlags);
                try { _captureWakeEvent.Set(); } catch { }

                // Trigger fast clipboard probe on Host immediately after remote Ctrl+C / Ctrl+X
                if (!isUp && !isUnicode && _ctrlHeld && !_altHeld && (item.Vk == 0x43 || item.Vk == 0x58))
                {
                    try { RemoteCopyShortcutInjected?.Invoke(this, EventArgs.Empty); } catch { }
                }
                break;
            }

            case HostInputKind.ReleaseAllInputs:
                _ctrlHeld = false;
                _shiftHeld = false;
                _altHeld = false;
                _winHeld = false;
                _injector.ReleaseAllInputs();
                break;

            case HostInputKind.SpecialShortcut:
                if (scopeLocked) break;
                if (_isPrivacyScreenActive && RemotePrivacyShellGuard.IsBlockedSpecialShortcut(item.Shortcut)) break;
                _injector.InjectSpecialShortcut(item.Shortcut);
                try { _captureWakeEvent.Set(); } catch { }
                break;
        }
    }

    private void EnqueueCursorMove(byte[] payload)
    {
        if (_cts.IsCancellationRequested) return;
        lock (_cursorMoveLock)
        {
            _pendingCursorMoveBytes = payload;
            _hasPendingCursorMove = true;
        }
        try { _ctrlSendSignal.Release(); } catch { }
    }

    private Task EnqueueLowControlAsync(RemoteFrameType type, byte[] payload, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.CompletedTask;
        // Backpressure so huge file batches don't bloat memory while still yielding to high-priority control frames
        if (_lowCtrlQueue.Count > 32)
        {
            return WaitAndEnqueueLowAsync(type, payload, ct);
        }
        _lowCtrlQueue.Enqueue((type, payload));
        try { _ctrlSendSignal.Release(); } catch { }
        return Task.CompletedTask;
    }

    private async Task WaitAndEnqueueLowAsync(RemoteFrameType type, byte[] payload, CancellationToken ct)
    {
        while (_lowCtrlQueue.Count > 32 && !ct.IsCancellationRequested)
            await Task.Delay(5, ct).ConfigureAwait(false);
        if (!ct.IsCancellationRequested)
        {
            _lowCtrlQueue.Enqueue((type, payload));
            try { _ctrlSendSignal.Release(); } catch { }
        }
    }

    private async Task ControlSendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _ctrlSendSignal.WaitAsync(ct).ConfigureAwait(false);

                while (!ct.IsCancellationRequested)
                {
                    if (_highCtrlQueue.TryDequeue(out var high))
                    {
                        await _controlChannel.SendAsync(high.Type, high.Payload, ct).ConfigureAwait(false);
                        continue;
                    }

                    byte[]? cursorBytes = null;
                    lock (_cursorMoveLock)
                    {
                        if (_hasPendingCursorMove)
                        {
                            cursorBytes = _pendingCursorMoveBytes;
                            _pendingCursorMoveBytes = null;
                            _hasPendingCursorMove = false;
                        }
                    }
                    if (cursorBytes is not null)
                    {
                        await _controlChannel.SendAsync(RemoteFrameType.CursorMove, cursorBytes, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (_lowCtrlQueue.TryDequeue(out var low))
                    {
                        await _controlChannel.SendAsync(low.Type, low.Payload, ct).ConfigureAwait(false);
                        continue;
                    }

                    break;
                }
            }
        }
        catch { }
    }

    private void EnqueueMediaFrame(RemoteFrameType type, byte[] payload, uint seq, bool isKeyFrame, CancellationToken ct)
    {
        // Pre-encode gating prevents dropping P-frames; wait generously before falling back to IDR recovery
        const int waitMs = 250;
        var sw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested)
        {
            if (_mediaQueue.Count < MaxMediaQueueDepth)
            {
                _mediaQueue.Enqueue((type, payload, seq));
                try { _mediaSendSignal.Release(); } catch { }
                return;
            }

            if (sw.ElapsedMilliseconds >= waitMs)
            {
                if (isKeyFrame)
                {
                    _mediaQueue.Enqueue((type, payload, seq));
                    try { _mediaSendSignal.Release(); } catch { }
                }
                else
                {
                    // Dropping an already-encoded P-frame breaks decoder reference chain — request fresh IDR
                    _forceKeyFrameRequested = true;
                }
                return;
            }

            _mediaSlotAvailable.WaitOne(5);
        }
    }

    private async Task MediaSendLoopAsync(RemoteCryptoChannel media, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _mediaSendSignal.WaitAsync(ct).ConfigureAwait(false);
                while (!ct.IsCancellationRequested && _mediaQueue.TryDequeue(out var item))
                {
                    _mediaSlotAvailable.Set();
                    Volatile.Write(ref _sentTimestampBySeq[item.Seq & 63], _sessionClock.ElapsedMilliseconds);
                    await media.SendAsync(item.Type, item.Payload, ct).ConfigureAwait(false);
                }
            }
        }
        catch { }
    }

    private void HandleControlFrame(RemoteDecryptedFrame frame)
    {
        switch (frame.Type)
        {
            case RemoteFrameType.MouseMove:
                if (Permission == RemoteAccessPermission.Control)
                {
                    var m = RemoteWireProtocol.DecodeMouseMove(frame.Payload, frame.Length);
                    var d = GetInputDisplaySafe(m.MonitorIndex);
                    if (d is not null)
                        EnqueueInput(new HostInputWorkItem(HostInputKind.MouseMove, display: d, normX: m.NormX, normY: m.NormY));
                }
                break;

            case RemoteFrameType.MouseButton:
                if (Permission == RemoteAccessPermission.Control)
                {
                    var m = RemoteWireProtocol.DecodeMouseButton(frame.Payload, frame.Length);
                    var d = GetInputDisplaySafe(m.MonitorIndex);
                    if (d is not null)
                        EnqueueInput(new HostInputWorkItem(HostInputKind.MouseButton, display: d, normX: m.NormX, normY: m.NormY, mouseButton: m.Button, isDown: m.IsDown));
                }
                break;

            case RemoteFrameType.MouseWheel:
                if (Permission == RemoteAccessPermission.Control)
                {
                    var m = RemoteWireProtocol.DecodeMouseWheel(frame.Payload, frame.Length);
                    var d = GetInputDisplaySafe(m.MonitorIndex);
                    if (d is not null)
                        EnqueueInput(new HostInputWorkItem(HostInputKind.MouseWheel, display: d, normX: m.NormX, normY: m.NormY, deltaY: m.DeltaY, deltaX: m.DeltaX));
                }
                break;

            case RemoteFrameType.KeyEvent:
                if (Permission == RemoteAccessPermission.Control)
                {
                    var k = RemoteWireProtocol.DecodeKeyEvent(frame.Payload, frame.Length);
                    EnqueueInput(new HostInputWorkItem(HostInputKind.KeyEvent, vk: k.VirtualKey, scan: k.ScanCode, keyFlags: k.Flags));
                }
                break;

            case RemoteFrameType.ReleaseAllInputs:
                EnqueueInput(new HostInputWorkItem(HostInputKind.ReleaseAllInputs));
                break;

            case RemoteFrameType.SpecialShortcut:
                if (Permission == RemoteAccessPermission.Control && frame.Length >= 1)
                    EnqueueInput(new HostInputWorkItem(HostInputKind.SpecialShortcut, shortcut: (RemoteSpecialShortcut)frame.Payload[0]));
                break;

            case RemoteFrameType.SwitchDisplay:
                if (frame.Length >= 1)
                {
                    int idx = frame.Payload[0];
                    bool locked;
                    lock (_stateLock)
                    {
                        locked = _shareScope.IsLocked;
                        if (!locked)
                        {
                            _displays = _displayEnumerator();
                            if (idx >= 0 && idx < _displays.Count)
                                _selectedDisplayIndex = idx;
                        }
                    }
                    if (!locked)
                    {
                        _displaySwitchRequested = true;
                        _forceKeyFrameRequested = true;
                        try { _captureWakeEvent.Set(); } catch { }
                    }
                    EnqueueTopology();
                }
                break;

            case RemoteFrameType.QualityConfig:
                var q = RemoteWireProtocol.DecodeQualityConfig(frame.Payload, frame.Length);
                bool presetChanged = _qualityPreset != q.Preset;
                _qualityPreset = q.Preset;
                _targetFps = Math.Max(15, Math.Min(60, q.TargetFps == 0 ? 60 : q.TargetFps));
                _preferredBitrateMbps = q.TargetBitrateMbps;
                _bitrateChangeRequested = true;
                if (presetChanged)
                {
                    _presetChangeRequested = true;
                    _forceKeyFrameRequested = true;
                }
                break;

            case RemoteFrameType.RequestKeyFrame:
                _forceKeyFrameRequested = true;
                try { _captureWakeEvent.Set(); } catch { }
                break;

            case RemoteFrameType.VideoAck:
                var ack = RemoteWireProtocol.DecodeVideoAck(frame.Payload, frame.Length);
                int ackSeq = unchecked((int)ack.DecodedFrameSeq);
                int curAck = Volatile.Read(ref _lastAckedVideoSeq);
                if (ackSeq > curAck)
                    Interlocked.Exchange(ref _lastAckedVideoSeq, ackSeq);
                long sentAt = Volatile.Read(ref _sentTimestampBySeq[ackSeq & 63]);
                if (sentAt > 0)
                {
                    int sampleE2e = (int)Math.Max(0, Math.Min(2000, _sessionClock.ElapsedMilliseconds - sentAt));
                    int prevE2e = Volatile.Read(ref _lastE2eMs);
                    int smoothed = prevE2e <= 0 ? sampleE2e : (prevE2e * 3 + sampleE2e) / 4;
                    Volatile.Write(ref _lastE2eMs, smoothed);
                }
                break;

            case RemoteFrameType.Ping:
                long ts = RemoteWireProtocol.DecodePingPong(frame.Payload, frame.Length);
                EnqueueHighControl(RemoteFrameType.Pong, RemoteWireProtocol.EncodePingPong(ts));
                break;

            case RemoteFrameType.ClipboardSync:
                var clip = RemoteWireProtocol.DeserializeJson<RemoteClipboardPayload>(frame.Payload, frame.Length);
                if (clip is not null)
                {
                    var commitHandler = ClipboardCommitReceived;
                    if (commitHandler is not null)
                    {
                        var token = BeginPendingClipboardCommit(isFileBatch: false);
                        try { commitHandler.Invoke(this, new RemoteClipboardReceivedEventArgs(clip, token)); }
                        catch { token.Complete(); }
                    }
                    ClipboardReceived?.Invoke(this, clip);
                }
                break;

            case RemoteFrameType.ClipboardFileStart:
                var startPayload = RemoteWireProtocol.DeserializeJson<RemoteClipboardFileBatchStartPayload>(frame.Payload, frame.Length);
                if (startPayload is not null)
                {
                    CompleteActiveFileBatchToken();
                    _clipFileReceiver.HandleStart(startPayload);
                    if (ClipboardFilesCommitReceived is not null && startPayload.RootEntryNames is { Count: > 0 })
                        _activeFileBatchToken = BeginPendingClipboardCommit(isFileBatch: true);
                }
                break;

            case RemoteFrameType.ClipboardFileChunk:
                var chunkMsg = RemoteWireProtocol.DecodeClipboardFileChunk(frame.Payload, frame.Length);
                _clipFileReceiver.HandleChunk(chunkMsg);
                break;

            case RemoteFrameType.ClipboardFileComplete:
                var completePayload = RemoteWireProtocol.DeserializeJson<RemoteClipboardFileBatchCompletePayload>(frame.Payload, frame.Length);
                if (completePayload is not null)
                {
                    var fileToken = Interlocked.Exchange(ref _activeFileBatchToken, null);
                    var ready = _clipFileReceiver.HandleComplete(completePayload);
                    if (ready is not null)
                    {
                        var commitHandler = ClipboardFilesCommitReceived;
                        if (commitHandler is not null)
                        {
                            var token = fileToken ?? BeginPendingClipboardCommit(isFileBatch: true);
                            try { commitHandler.Invoke(this, new RemoteClipboardFilesCommitEventArgs(ready, token)); }
                            catch { token.Complete(); }
                        }
                        else
                        {
                            fileToken?.Complete();
                        }
                        ClipboardFilesReceived?.Invoke(this, ready);
                    }
                    else
                    {
                        fileToken?.Complete();
                    }
                }
                break;

            case RemoteFrameType.PrivacyScreenControl:
            {
                bool enable = RemoteWireProtocol.DecodePrivacyScreenControl(frame.Payload, frame.Length);
                if (Permission != RemoteAccessPermission.Control)
                {
                    SendPrivacyScreenState(false, "PermissionDenied");
                    break;
                }

                bool scopeLocked;
                lock (_stateLock) scopeLocked = _shareScope.IsLocked;
                if (enable && scopeLocked)
                {
                    SendPrivacyScreenState(false, "ScopeLocked");
                    break;
                }

                var privacyHandler = PrivacyScreenRequested;
                if (privacyHandler is not null)
                {
                    try
                    {
                        privacyHandler.Invoke(this, new RemotePrivacyScreenRequestEventArgs(
                            SessionId,
                            enable,
                            (active, reason) => SendPrivacyScreenState(active, reason)));
                    }
                    catch
                    {
                        SendPrivacyScreenState(false, "Failed");
                    }
                }
                else
                {
                    SendPrivacyScreenState(false, "UnsupportedOs");
                }
                break;
            }

            case RemoteFrameType.LiveSubtitleUpdate:
            {
                var subtitle = RemoteWireProtocol.DeserializeJson<RemoteLiveSubtitlePayload>(frame.Payload, frame.Length);
                if (subtitle is not null)
                {
                    subtitle.SpeakerRole = RemoteSubtitleSpeakerRole.Viewer;
                    string text = (subtitle.Text ?? string.Empty).Trim();
                    if (text.Length > 0)
                    {
                        subtitle.Text = text.Length > 512 ? text.Substring(0, 512) : text;
                        SubtitleReceived?.Invoke(this, subtitle);
                    }
                }
                break;
            }

            case RemoteFrameType.Disconnect:
                Stop("ViewerClosed");
                break;
        }
    }

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);

                long elapsed = unchecked((uint)(Environment.TickCount - (int)Interlocked.Read(ref _lastPeerActivityTickMs)));
                if (elapsed > HeartbeatTimeoutMs)
                {
                    Stop("HeartbeatTimeout");
                    return;
                }

                bool sec = _injector.IsSecureDesktopActive();
                bool svc = _injector.IsSystemElevationActive();
                bool elev = sec || _injector.IsForegroundWindowElevated();
                if (elev != _isForegroundElevated || sec != _isSecureDesktop || svc != _isSystemServiceActive)
                {
                    _isForegroundElevated = elev;
                    _isSecureDesktop = sec;
                    _isSystemServiceActive = svc;
                    SessionInfoUpdated?.Invoke(this, BuildInfo());
                    EnqueueTopology();
                }
            }
        }
        catch { }
    }

    private void EnqueueTopology()
    {
        byte[] json = RemoteWireProtocol.SerializeJson(BuildTopologyPayload());
        EnqueueHighControl(RemoteFrameType.DisplayTopology, json);
    }

    private RemoteDisplayInfo? GetDisplaySafe(int index)
    {
        lock (_stateLock)
        {
            if (_displays.Count == 0) return null;
            return index >= 0 && index < _displays.Count ? _displays[index] : _displays[0];
        }
    }

    private RemoteDisplayInfo? GetInputDisplaySafe(int index)
    {
        lock (_stateLock)
        {
            if (_shareScope.IsLocked)
                return _activeLockedDisplay ?? InitializeLockedDisplayLocked();
            if (_displays.Count == 0) return null;
            return index >= 0 && index < _displays.Count ? _displays[index] : _displays[0];
        }
    }

    private void StartCaptureThread(CancellationToken ct)
    {
        _captureThread = new Thread(() => CaptureAndStreamLoop(ct))
        {
            IsBackground = true,
            Name = "502Clip-RemoteHostCapture",
            Priority = ThreadPriority.AboveNormal
        };
        _captureThread.SetApartmentState(ApartmentState.MTA);
        _captureThread.Start();
    }

    public static (bool ShouldEncode, bool IsWarmup, bool IsRefine, bool IsMotion) ShouldEncodeCurrentTick(
        bool hasFrameSource,
        bool hasUnencodedFrame,
        bool forceIdr,
        int warmupBurstRemaining,
        int idleRefineRemaining,
        long nowMs,
        long lastMotionMs,
        long lastEncodeMs,
        int minFrameIntervalMs,
        int inFlight,
        int mediaQueueCount)
    {
        if (!hasFrameSource)
            return (false, false, false, false);

        const int idleRefineStartMs = 120;
        const int idleRefineIntervalMs = 35;

        bool elapsedEnough = lastEncodeMs <= 0 || (nowMs - lastEncodeMs) >= minFrameIntervalMs;
        bool isWarmup = warmupBurstRemaining > 0 && (lastEncodeMs <= 0 || (nowMs - lastEncodeMs) >= 20);
        bool isMotion = hasUnencodedFrame && elapsedEnough;
        bool isRefine = !hasUnencodedFrame && !forceIdr && !isWarmup &&
                        idleRefineRemaining > 0 &&
                        (nowMs - lastMotionMs) >= idleRefineStartMs &&
                        (lastEncodeMs <= 0 || (nowMs - lastEncodeMs) >= idleRefineIntervalMs) &&
                        inFlight <= 2 && mediaQueueCount <= 1;

        bool shouldEncode = forceIdr || isWarmup || isMotion || isRefine;
        return (shouldEncode, isWarmup, isRefine, isMotion);
    }

    private void CaptureAndStreamLoop(CancellationToken ct)
    {
        const int MaxIdleRefinePasses = 6;
        const int IdleRefineDoneBytes = 1024;

        IRemoteScreenCapturer? capturer = null;
        MfH264StreamEncoder? h264Encoder = null;
        byte[]? bgraBuffer = null;
        byte[]? cropBgraBuffer = null;
        byte[]? scratchRowAllowed = null;
        byte[]? placeholderBgra = null;
        string? lastPlaceholderKey = null;
        Rectangle prevCropScreenPx = Rectangle.Empty;
        Rectangle lastObservedWindowRect = Rectangle.Empty;
        int prevVisualMaskSig = 0;
        long windowSettleUntilMs = 0;
        bool wasMoveStabilizing = false;
        long lastMoveTopoMs = 0;
        bool wasScopePlaceholder = false;
        bool hasValidFullMonitorBgra = false;
        var dirtyRects = new List<Rectangle>(32);
        var cropDirtyRects = new List<Rectangle>(32);
        var sw = Stopwatch.StartNew();

        int dxgiFailStreak = 0;
        bool forceGdiFallback = false;
        long gdiFallbackSinceMs = 0;
        bool wasInSecureDesktop = false;
        bool h264Unavailable = false;
        uint targetBitrate = 30_000_000U;
        uint currentBitrate = 30_000_000U;
        long congestionStartMs = 0;
        long lastCongestionMs = 0;
        long lastBitrateDropMs = 0;
        long lastMotionMs = 0;
        long lastEncodeMs = 0;
        bool hasSentFullInitialTileFrame = false;
        bool hasValidCpuBgraFrame = false;
        bool hasSentFirstH264Frame = false;
        bool hasUnencodedFrame = false;
        bool latestFrameIsOnGpu = false;
        int warmupBurstRemaining = 8;
        int idleRefineRemaining = 0;
        int consecutiveMissedIdr = 0;

        timeBeginPeriod(1);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var display = GetDisplaySafe(_selectedDisplayIndex);
                if (display is null) { _captureWakeEvent.WaitOne(50); continue; }

                RemoteShareScope activeScope;
                lock (_stateLock) activeScope = _shareScope;

                if (_scopeChangeRequested)
                {
                    _scopeChangeRequested = false;
                    h264Encoder?.Dispose();
                    h264Encoder = null;
                    hasSentFullInitialTileFrame = false;
                    bool keepFullMonitorBgra = hasValidFullMonitorBgra &&
                                               capturer is not null &&
                                               !_displaySwitchRequested &&
                                               capturer.Width == display.Width &&
                                               capturer.Height == display.Height;
                    hasValidFullMonitorBgra = keepFullMonitorBgra;
                    hasValidCpuBgraFrame = !activeScope.IsLocked && keepFullMonitorBgra;
                    hasSentFirstH264Frame = false;
                    hasUnencodedFrame = !activeScope.IsLocked && keepFullMonitorBgra;
                    latestFrameIsOnGpu = false;
                    warmupBurstRemaining = 8;
                    idleRefineRemaining = 0;
                    lastEncodeMs = 0;
                    consecutiveMissedIdr = 0;
                    prevCropScreenPx = Rectangle.Empty;
                    lastObservedWindowRect = Rectangle.Empty;
                    prevVisualMaskSig = 0;
                    windowSettleUntilMs = 0;
                    wasMoveStabilizing = false;
                    lastPlaceholderKey = null;
                    wasScopePlaceholder = false;
                    _forceKeyFrameRequested = true;
                }

                bool inSecureDesktop = _injector.IsSecureDesktopActive();
                if (inSecureDesktop)
                {
                    if (capturer is not null)
                    {
                        capturer.Dispose();
                        capturer = null;
                    }

                    bool svcNow = _injector.IsSystemElevationActive();
                    if (!wasInSecureDesktop || !_isSecureDesktop || svcNow != _isSystemServiceActive || !_isForegroundElevated)
                    {
                        if (!wasInSecureDesktop)
                        {
                            // Drop any Default-desktop D3D11-bound hardware encoder before Winlogon takes over DWM
                            // so software/CPU-staged H.264 starts cleanly with an immediate IDR keyframe.
                            h264Encoder?.Dispose();
                            h264Encoder = null;
                            _forceKeyFrameRequested = true;
                        }
                        wasInSecureDesktop = true;
                        _isSecureDesktop = true;
                        _isForegroundElevated = true;
                        _isSystemServiceActive = svcNow;
                        SessionInfoUpdated?.Invoke(this, BuildInfo());
                        EnqueueTopology();
                    }

                    if (activeScope.IsLocked)
                    {
                        int phW, phH;
                        lock (_stateLock)
                        {
                            var lockedDisp = _activeLockedDisplay;
                            phW = Math.Max(64, (lockedDisp?.Width ?? activeScope.RegionWidth) & ~1);
                            phH = Math.Max(64, (lockedDisp?.Height ?? activeScope.RegionHeight) & ~1);
                        }
                        _isScopePlaceholderActive = true;
                        wasScopePlaceholder = true;
                        string secTitle = AppLocalization.T("Str_Remote_ScopePlaceholderSecureDesktop");
                        string secSub = AppLocalization.T("Str_Remote_ScopePlaceholderSubHint");
                        string phKey = $"{secTitle}|{phW}|{phH}";
                        bool phChanged = phKey != lastPlaceholderKey;
                        if (phChanged || _forceKeyFrameRequested)
                        {
                            if (phChanged)
                            {
                                placeholderBgra = RemoteShareScopeHelper.RenderPlaceholderBgra(phW, phH, secTitle, secSub);
                                lastPlaceholderKey = phKey;
                                hasSentFullInitialTileFrame = false;
                            }
                            if (placeholderBgra is not null)
                            {
                                EncodeStandaloneCpuFrame(
                                    placeholderBgra,
                                    phW,
                                    phH,
                                    sw.ElapsedMilliseconds,
                                    preferHardware: false,
                                    ref h264Encoder,
                                    ref h264Unavailable,
                                    ref targetBitrate,
                                    ref currentBitrate,
                                    ref hasSentFullInitialTileFrame,
                                    ref hasSentFirstH264Frame,
                                    ref consecutiveMissedIdr,
                                    ct);
                            }
                        }
                        _captureWakeEvent.WaitOne(100);
                        continue;
                    }

                    int secW = Math.Max(16, display.Width);
                    int secH = Math.Max(16, display.Height);
                    int secStride = secW * 4;
                    int secBytes = secStride * secH;
                    if (bgraBuffer is null || bgraBuffer.Length < secBytes)
                        bgraBuffer = new byte[secBytes];

                    bool gotHelperFrame = false;
                    try { gotHelperFrame = _helperFrameCapturer(display, bgraBuffer); }
                    catch { gotHelperFrame = false; }

                    if (!gotHelperFrame)
                    {
                        // NEVER fall back to GDI BitBlt on UAC Secure Desktop (it returns pure black!).
                        // Hold the viewer's last valid frame cleanly until UAC exits or the helper reconnects.
                        _captureWakeEvent.WaitOne(120);
                        continue;
                    }

                    long secNow = sw.ElapsedMilliseconds;
                    dirtyRects.Clear();
                    dirtyRects.Add(new Rectangle(0, 0, secW, secH));
                    hasValidCpuBgraFrame = true;
                    latestFrameIsOnGpu = false;
                    hasUnencodedFrame = true;
                    lastMotionMs = secNow;
                    idleRefineRemaining = 0;

                    var secPreset = _qualityPreset;
                    bool secWantH264 = secPreset != RemoteQualityPreset.CrispRgb && !h264Unavailable;
                    int secEvenW = Math.Max(64, secW & ~1);
                    int secEvenH = Math.Max(64, secH & ~1);
                    if (secWantH264 && (h264Encoder is null || h264Encoder.Width != secEvenW || h264Encoder.Height != secEvenH))
                    {
                        h264Encoder?.Dispose();
                        targetBitrate = ResolveTargetBitrate(secEvenW, secEvenH, _targetFps);
                        currentBitrate = targetBitrate;
                        h264Encoder = MfH264StreamEncoder.TryCreate(secEvenW, secEvenH, _targetFps, currentBitrate, preferHardware: false);
                        if (h264Encoder is null) h264Unavailable = true;
                        hasSentFirstH264Frame = false;
                        warmupBurstRemaining = 4;
                        lastEncodeMs = 0;
                        consecutiveMissedIdr = 0;
                        _forceKeyFrameRequested = true;
                    }
                    else if (!secWantH264 && h264Encoder is not null)
                    {
                        h264Encoder.Dispose();
                        h264Encoder = null;
                    }

                    if (h264Encoder is not null)
                    {
                        bool forceIdrSec = _forceKeyFrameRequested;
                        byte[]? annexBSec = null;
                        bool isKeySec = false;
                        if (h264Encoder.SupportsGpuBgraInput)
                        {
                            int slot = h264Encoder.StageCpuBgraFrame(bgraBuffer, secStride);
                            if (slot >= 0)
                                annexBSec = h264Encoder.EncodeStagedNv12Slot(slot, forceIdrSec, out isKeySec);
                        }
                        else
                        {
                            annexBSec = h264Encoder.EncodeBgraFrame(bgraBuffer, secStride, forceIdrSec, out isKeySec);
                        }
                        if (forceIdrSec && annexBSec is { Length: > 0 } && isKeySec)
                        {
                            _forceKeyFrameRequested = false;
                            consecutiveMissedIdr = 0;
                        }
                        if (annexBSec is { Length: > 0 })
                        {
                            lastEncodeMs = secNow;
                            hasSentFirstH264Frame = true;
                            hasUnencodedFrame = false;
                            uint seq = unchecked((uint)Interlocked.Increment(ref _sentVideoSeq));
                            var flags = RemoteVideoFrameFlags.None;
                            if (isKeySec) flags |= RemoteVideoFrameFlags.KeyFrame;
                            if (h264Encoder.IsHardware) flags |= RemoteVideoFrameFlags.HardwareEncoded;
                            var msg = new RemoteH264FrameMessage
                            {
                                FrameSeq = seq,
                                Width = (ushort)h264Encoder.Width,
                                Height = (ushort)h264Encoder.Height,
                                MonitorIndex = (byte)_selectedDisplayIndex,
                                Flags = flags,
                                CaptureTimestampMs = secNow,
                                AnnexBData = annexBSec
                            };
                            EnqueueMediaFrame(RemoteFrameType.VideoH264Frame, RemoteWireProtocol.EncodeH264Frame(msg), seq, isKeySec, ct);
                        }
                    }
                    else
                    {
                        lastEncodeMs = secNow;
                        hasUnencodedFrame = false;
                        uint seq = unchecked((uint)Interlocked.Increment(ref _sentVideoSeq));
                        var batch = DirtyTileCodec.EncodeDirtyRects(seq, bgraBuffer, secW, secH, secStride, (byte)_selectedDisplayIndex, dirtyRects, losslessOnly: false);
                        if (batch.Tiles.Count > 0)
                            EnqueueMediaFrame(RemoteFrameType.DirtyTilesFrame, RemoteWireProtocol.EncodeTileBatch(batch), seq, isKeyFrame: false, ct);
                    }

                    _captureWakeEvent.WaitOne(28);
                    continue;
                }

                if (wasInSecureDesktop)
                {
                    // Exited UAC Secure Desktop -> immediately restore 60 FPS GPU DXGI capture!
                    wasInSecureDesktop = false;
                    dxgiFailStreak = 0;
                    forceGdiFallback = false;
                    gdiFallbackSinceMs = 0;
                    _isSecureDesktop = false;
                    _isSystemServiceActive = _injector.IsSystemElevationActive();
                    _isForegroundElevated = _injector.IsForegroundWindowElevated();
                    h264Encoder?.Dispose();
                    h264Encoder = null;
                    capturer?.Dispose();
                    capturer = null;
                    _forceKeyFrameRequested = true;
                    SessionInfoUpdated?.Invoke(this, BuildInfo());
                    EnqueueTopology();
                }

                if (forceGdiFallback && gdiFallbackSinceMs > 0 && (sw.ElapsedMilliseconds - gdiFallbackSinceMs) >= 10_000)
                {
                    // Retry hardware DXGI periodically after transient driver resets.
                    forceGdiFallback = false;
                    gdiFallbackSinceMs = 0;
                    dxgiFailStreak = 0;
                    h264Encoder?.Dispose();
                    h264Encoder = null;
                    capturer?.Dispose();
                    capturer = null;
                }

                Rectangle activeCropRelPx = Rectangle.Empty;
                Rectangle activeCropScreenPx = Rectangle.Empty;
                RemoteLockedWindowVisualSet? activeVisualSet = null;
                bool cropSizeChanged = false;
                bool cropMoved = false;
                bool visualMaskChanged = false;
                bool settledAfterMove = false;

                if (activeScope.IsLocked)
                {
                    Rectangle desiredRect;
                    string? placeholderReason = null;

                    if (activeScope.Mode == RemoteShareScopeMode.LockedWindow)
                    {
                        var targetHwnd = new IntPtr(activeScope.WindowHwnd);
                        List<RemoteDisplayInfo> visualDisplaysSnap;
                        lock (_stateLock) visualDisplaysSnap = _displays.ToList();
                        var visualSet = _lockedWindowVisualSetResolver(
                            targetHwnd,
                            activeScope.WindowProcessId,
                            activeScope.ExcludedSiblingHwnds,
                            visualDisplaysSnap);
                        activeVisualSet = visualSet;
                        _activeAllowedAuxiliaryPids = visualSet.MainState == RemoteLockedWindowState.Available
                            ? visualSet.AllowedAuxiliaryPids
                            : null;

                        int visualMaskSig = 17;
                        var zRects = visualSet.TopDownZOrderRects;
                        if (zRects is not null)
                        {
                            unchecked
                            {
                                visualMaskSig = visualMaskSig * 31 + zRects.Count;
                                for (int zi = 0; zi < zRects.Count; zi++)
                                {
                                    var z = zRects[zi];
                                    visualMaskSig = visualMaskSig * 31 + z.ScreenRectPx.Left;
                                    visualMaskSig = visualMaskSig * 31 + z.ScreenRectPx.Top;
                                    visualMaskSig = visualMaskSig * 31 + z.ScreenRectPx.Width;
                                    visualMaskSig = visualMaskSig * 31 + z.ScreenRectPx.Height;
                                    visualMaskSig = visualMaskSig * 31 + (z.IsAllowed ? 1 : 0);
                                }
                            }
                        }
                        visualMaskChanged = visualMaskSig != prevVisualMaskSig;
                        prevVisualMaskSig = visualMaskSig;

                        if (visualSet.MainState == RemoteLockedWindowState.Available)
                        {
                            // Stabilize move-size strictly on MainRectPx so opening/closing popups updates instantly!
                            bool inMoveSize = _isWindowInMoveSize(targetHwnd);
                            bool rectChanged = !lastObservedWindowRect.IsEmpty && visualSet.MainRectPx != lastObservedWindowRect;
                            lastObservedWindowRect = visualSet.MainRectPx;
                            long loopNowMs = sw.ElapsedMilliseconds;
                            if (inMoveSize || rectChanged)
                                windowSettleUntilMs = loopNowMs + 110;

                            if ((inMoveSize || loopNowMs < windowSettleUntilMs) &&
                                (hasSentFirstH264Frame || hasSentFullInitialTileFrame))
                            {
                                wasMoveStabilizing = true;
                                _captureWakeEvent.WaitOne(16);
                                continue;
                            }

                            if (wasMoveStabilizing)
                            {
                                wasMoveStabilizing = false;
                                settledAfterMove = true;
                            }

                            desiredRect = visualSet.UnionRectPx;
                        }
                        else
                        {
                            lastObservedWindowRect = Rectangle.Empty;
                            windowSettleUntilMs = 0;
                            wasMoveStabilizing = false;
                            desiredRect = Rectangle.Empty;
                            placeholderReason = visualSet.MainState switch
                            {
                                RemoteLockedWindowState.Minimized => AppLocalization.T("Str_Remote_ScopePlaceholderMinimized"),
                                RemoteLockedWindowState.Closed => AppLocalization.T("Str_Remote_ScopePlaceholderClosed"),
                                _ => AppLocalization.T("Str_Remote_ScopePlaceholderHidden")
                            };
                        }
                    }
                    else
                    {
                        desiredRect = new Rectangle(
                            activeScope.RegionLeft,
                            activeScope.RegionTop,
                            Math.Max(64, activeScope.RegionWidth),
                            Math.Max(64, activeScope.RegionHeight));
                    }

                    if (placeholderReason is not null)
                    {
                        int phW, phH;
                        lock (_stateLock)
                        {
                            var lockedDisp = _activeLockedDisplay;
                            phW = Math.Max(64, (lockedDisp?.Width ?? activeScope.RegionWidth) & ~1);
                            phH = Math.Max(64, (lockedDisp?.Height ?? activeScope.RegionHeight) & ~1);
                        }
                        _isScopePlaceholderActive = true;
                        wasScopePlaceholder = true;
                        string subHint = AppLocalization.T("Str_Remote_ScopePlaceholderSubHint");
                        string phKey = $"{placeholderReason}|{phW}|{phH}";
                        bool phChanged = phKey != lastPlaceholderKey;
                        if (phChanged || _forceKeyFrameRequested)
                        {
                            if (phChanged)
                            {
                                placeholderBgra = RemoteShareScopeHelper.RenderPlaceholderBgra(phW, phH, placeholderReason, subHint);
                                lastPlaceholderKey = phKey;
                                hasSentFullInitialTileFrame = false;
                            }
                            if (placeholderBgra is not null)
                            {
                                EncodeStandaloneCpuFrame(
                                    placeholderBgra,
                                    phW,
                                    phH,
                                    sw.ElapsedMilliseconds,
                                    preferHardware: false,
                                    ref h264Encoder,
                                    ref h264Unavailable,
                                    ref targetBitrate,
                                    ref currentBitrate,
                                    ref hasSentFullInitialTileFrame,
                                    ref hasSentFirstH264Frame,
                                    ref consecutiveMissedIdr,
                                    ct);
                            }
                        }
                        _captureWakeEvent.WaitOne(80);
                        continue;
                    }

                    if (wasScopePlaceholder)
                    {
                        wasScopePlaceholder = false;
                        _isScopePlaceholderActive = false;
                        lastPlaceholderKey = null;
                        prevVisualMaskSig = 0;
                        hasSentFullInitialTileFrame = false;
                        hasValidCpuBgraFrame = false;
                        _forceKeyFrameRequested = true;
                    }

                    List<RemoteDisplayInfo> displaysSnap;
                    lock (_stateLock) displaysSnap = _displays.ToList();
                    if (RemoteShareScopeHelper.ResolveCropRectOnDisplay(desiredRect, displaysSnap, out int targetDispIdx, out activeCropRelPx, out activeCropScreenPx))
                    {
                        bool displaySwitched = targetDispIdx != _selectedDisplayIndex;
                        if (displaySwitched)
                        {
                            _selectedDisplayIndex = targetDispIdx;
                            _displaySwitchRequested = true;
                            display = GetDisplaySafe(_selectedDisplayIndex) ?? display;
                        }

                        cropSizeChanged = prevCropScreenPx.Width != activeCropScreenPx.Width ||
                                          prevCropScreenPx.Height != activeCropScreenPx.Height;
                        cropMoved = !cropSizeChanged &&
                                    (prevCropScreenPx.Left != activeCropScreenPx.Left ||
                                     prevCropScreenPx.Top != activeCropScreenPx.Top);

                        lock (_stateLock)
                        {
                            _activeCropRelPx = activeCropRelPx;
                            _activeLockedDisplay = new RemoteDisplayInfo
                            {
                                Index = 0,
                                DeviceName = "LockedScope",
                                Left = activeCropScreenPx.Left,
                                Top = activeCropScreenPx.Top,
                                Width = activeCropScreenPx.Width,
                                Height = activeCropScreenPx.Height,
                                IsPrimary = true,
                                DpiScale = display.DpiScale
                            };
                        }

                        if (cropSizeChanged || displaySwitched)
                        {
                            prevCropScreenPx = activeCropScreenPx;
                            hasSentFullInitialTileFrame = false;
                            hasValidCpuBgraFrame = false;
                            _forceKeyFrameRequested = true;
                            EnqueueTopology();
                        }
                        else if (cropMoved)
                        {
                            prevCropScreenPx = activeCropScreenPx;
                            long moveNow = sw.ElapsedMilliseconds;
                            if (moveNow - lastMoveTopoMs >= 250)
                            {
                                lastMoveTopoMs = moveNow;
                                EnqueueTopology();
                            }
                        }
                    }
                }

                bool needRebuildCapturer = capturer is null || _displaySwitchRequested ||
                                           capturer.Width != display.Width || capturer.Height != display.Height;
                if (needRebuildCapturer)
                {
                    _displaySwitchRequested = false;
                    h264Encoder?.Dispose();
                    h264Encoder = null;
                    capturer?.Dispose();
                    capturer = forceGdiFallback
                        ? new GdiDirtyTileCapturer(display)
                        : _capturerFactory(display);
                    bgraBuffer = new byte[capturer.Stride * capturer.Height];
                    hasSentFullInitialTileFrame = false;
                    hasValidCpuBgraFrame = false;
                    hasValidFullMonitorBgra = false;
                    hasSentFirstH264Frame = false;
                    hasUnencodedFrame = false;
                    latestFrameIsOnGpu = false;
                    warmupBurstRemaining = 8;
                    idleRefineRemaining = 0;
                    lastEncodeMs = 0;
                    consecutiveMissedIdr = 0;
                    _forceKeyFrameRequested = true;
                }

                var preset = _qualityPreset;
                bool wantH264 = preset != RemoteQualityPreset.CrispRgb && !h264Unavailable;
                int evenW = activeScope.IsLocked && activeCropRelPx.Width >= 2
                    ? Math.Max(64, activeCropRelPx.Width & ~1)
                    : Math.Max(64, capturer!.Width & ~1);
                int evenH = activeScope.IsLocked && activeCropRelPx.Height >= 2
                    ? Math.Max(64, activeCropRelPx.Height & ~1)
                    : Math.Max(64, capturer!.Height & ~1);

                if (_presetChangeRequested)
                {
                    _presetChangeRequested = false;
                    hasSentFullInitialTileFrame = false;
                }

                if (wantH264 && (h264Encoder is null || h264Encoder.Width != evenW || h264Encoder.Height != evenH))
                {
                    h264Encoder?.Dispose();
                    targetBitrate = ResolveTargetBitrate(evenW, evenH, _targetFps);
                    currentBitrate = targetBitrate;

                    IntPtr sharedDev = !activeScope.IsLocked && capturer is DxgiDesktopDuplicator dxgiCap ? dxgiCap.D3D11Device : IntPtr.Zero;
                    IntPtr sharedCtx = !activeScope.IsLocked && capturer is DxgiDesktopDuplicator dxgiCap2 ? dxgiCap2.D3D11Context : IntPtr.Zero;
                    h264Encoder = MfH264StreamEncoder.TryCreate(evenW, evenH, _targetFps, currentBitrate, preferHardware: true, sharedDev, sharedCtx);
                    if (h264Encoder is null)
                        h264Unavailable = true;
                    hasSentFirstH264Frame = false;
                    hasUnencodedFrame = false;
                    latestFrameIsOnGpu = false;
                    warmupBurstRemaining = 8;
                    idleRefineRemaining = 0;
                    lastEncodeMs = 0;
                    consecutiveMissedIdr = 0;
                    _forceKeyFrameRequested = true;
                }
                else if (!wantH264 && h264Encoder is not null)
                {
                    h264Encoder.Dispose();
                    h264Encoder = null;
                }

                if (h264Encoder is not null)
                {
                    uint desiredBitrate = ResolveTargetBitrate(evenW, evenH, _targetFps);
                    if (desiredBitrate != targetBitrate || _bitrateChangeRequested)
                    {
                        _bitrateChangeRequested = false;
                        targetBitrate = desiredBitrate;
                        currentBitrate = targetBitrate;
                        h264Encoder.UpdateBitrate(currentBitrate);
                    }
                }

                int minFrameIntervalMs = Math.Max(14, (int)Math.Round(1000.0 / Math.Max(15, _targetFps)) - 1);
                long nowMs = sw.ElapsedMilliseconds;
                int waitMs = capturer.IsHardwareAccelerated
                    ? ((hasUnencodedFrame || warmupBurstRemaining > 0) ? 4 : 8)
                    : 0;

                int stagedSlot = -1;
                RemoteCapturedCursor? cursorUpdate;
                CaptureFrameStatus status;

                if (!activeScope.IsLocked && capturer is DxgiDesktopDuplicator dxgi && h264Encoder is { SupportsGpuBgraInput: true })
                {
                    // Zero-contention 1-thread Release-Before-Encode:
                    // Stage BGRA / HDR FP16 / 10-bit -> NV12 ring (~0.5 ms), ReleaseFrame() immediately, then encode on same thread!
                    status = dxgi.TryCaptureFrame(waitMs, bgraBuffer!, dirtyRects, out cursorUpdate, (gpuTex, fmt) =>
                    {
                        stagedSlot = h264Encoder.StageGpuTextureFrame(gpuTex, fmt, dxgi.SdrWhiteScale, dxgi.IsHdrToneMappingActive);
                        return stagedSlot >= 0;
                    });
                }
                else
                {
                    status = capturer!.TryCaptureFrame(waitMs, bgraBuffer!, dirtyRects, out cursorUpdate);
                }

                nowMs = sw.ElapsedMilliseconds;
                if (cursorUpdate is not null)
                    EnqueueCursorUpdate(cursorUpdate);

                if (status == CaptureFrameStatus.AccessLost || status == CaptureFrameStatus.FatalError)
                {
                    bool helperReportsSecure = _injector.IsSecureDesktopActive() ||
                        (_injector.IsSystemElevationActive() &&
                         ElevationHelperClient.Shared.TryQueryCursorAndDesktop(out var helperSt) &&
                         helperSt.IsSecureDesktop);
                    if (helperReportsSecure)
                    {
                        // Do NOT count Winlogon / UAC / Screen-saver ACCESS_LOST toward permanent GDI fallback!
                        h264Encoder?.Dispose();
                        h264Encoder = null;
                        capturer.Dispose();
                        capturer = null;
                        _captureWakeEvent.WaitOne(40);
                        continue;
                    }

                    dxgiFailStreak++;
                    if (capturer.IsHardwareAccelerated && dxgiFailStreak >= 3)
                    {
                        forceGdiFallback = true;
                        gdiFallbackSinceMs = sw.ElapsedMilliseconds;
                    }

                    h264Encoder?.Dispose();
                    h264Encoder = null;
                    capturer.Dispose();
                    capturer = null;

                    lock (_stateLock)
                    {
                        _displays = _displayEnumerator();
                        if (_selectedDisplayIndex >= _displays.Count) _selectedDisplayIndex = 0;
                    }
                    EnqueueTopology();
                    _captureWakeEvent.WaitOne(100);
                    continue;
                }

                dxgiFailStreak = 0;

                if (status == CaptureFrameStatus.Updated)
                {
                    if (activeScope.IsLocked)
                    {
                        hasValidFullMonitorBgra = true;
                    }
                    else
                    {
                        hasUnencodedFrame = true;
                        lastMotionMs = nowMs;
                        idleRefineRemaining = MaxIdleRefinePasses;
                        if (stagedSlot >= 0)
                        {
                            latestFrameIsOnGpu = true;
                        }
                        else
                        {
                            hasValidFullMonitorBgra = true;
                            hasValidCpuBgraFrame = true;
                            latestFrameIsOnGpu = false;
                        }
                    }
                }

                // Idle desktop on initial connect (or right after a dragged window settles):
                // bootstrap a fresh aligned frame via one-shot GDI BitBlt so viewer never sees stale offset pixels!
                if (status == CaptureFrameStatus.NoChange &&
                    capturer is DxgiDesktopDuplicator dxgiBoot &&
                    (settledAfterMove ||
                     (!hasSentFirstH264Frame &&
                      !hasUnencodedFrame &&
                      !hasValidCpuBgraFrame &&
                      !hasValidFullMonitorBgra &&
                      h264Encoder is not { HasStagedNv12Frame: true })))
                {
                    if (dxgiBoot.TryBootstrapInitialFrameGdi(bgraBuffer!))
                    {
                        hasValidFullMonitorBgra = true;
                        if (!activeScope.IsLocked)
                        {
                            hasValidCpuBgraFrame = true;
                            latestFrameIsOnGpu = false;
                            hasUnencodedFrame = true;
                            lastMotionMs = nowMs;
                            idleRefineRemaining = MaxIdleRefinePasses;
                        }
                        dirtyRects.Clear();
                        dirtyRects.Add(new Rectangle(0, 0, capturer.Width, capturer.Height));
                    }
                }

                int encodeSourceW = activeScope.IsLocked ? evenW : capturer!.Width;
                int encodeSourceH = activeScope.IsLocked ? evenH : capturer!.Height;
                int encodeSourceStride = activeScope.IsLocked ? evenW * 4 : capturer!.Stride;

                if (activeScope.IsLocked &&
                    (status == CaptureFrameStatus.Updated ||
                     settledAfterMove ||
                     (hasValidFullMonitorBgra && (cropMoved || cropSizeChanged || visualMaskChanged || !hasValidCpuBgraFrame))))
                {
                    int neededBytes = encodeSourceStride * encodeSourceH;
                    if (cropBgraBuffer is null || cropBgraBuffer.Length < neededBytes)
                        cropBgraBuffer = new byte[neededBytes];

                    RemoteShareScopeHelper.CropTopDownBgra(
                        bgraBuffer!,
                        capturer!.Stride,
                        capturer.Width,
                        capturer.Height,
                        activeCropRelPx,
                        cropBgraBuffer,
                        encodeSourceStride);

                    bool masked = false;
                    if (activeScope.Mode == RemoteShareScopeMode.LockedWindow && activeVisualSet is { } vs)
                    {
                        RemoteShareScopeHelper.ApplyZOrderAllowedMask(
                            cropBgraBuffer,
                            encodeSourceW,
                            encodeSourceH,
                            encodeSourceStride,
                            activeCropScreenPx,
                            vs.TopDownZOrderRects,
                            ref scratchRowAllowed);

                        bool anyForeign = false;
                        for (int zi = 0; zi < vs.TopDownZOrderRects.Count; zi++)
                        {
                            if (!vs.TopDownZOrderRects[zi].IsAllowed)
                            {
                                anyForeign = true;
                                break;
                            }
                        }
                        masked = vs.HasExpandedPopups || anyForeign;
                    }
                    else if (activeScope.Mode == RemoteShareScopeMode.FixedRegion)
                    {
                        var selfMasks = _selfWindowOcclusionResolver(_selfProcessId, activeCropScreenPx);
                        if (selfMasks.Count > 0)
                        {
                            RemoteShareScopeHelper.ApplyDarkMaskRects(cropBgraBuffer, encodeSourceW, encodeSourceH, encodeSourceStride, selfMasks);
                            masked = true;
                        }
                    }

                    if (settledAfterMove)
                    {
                        _forceKeyFrameRequested = true;
                        EnqueueTopology();
                    }

                    cropDirtyRects.Clear();
                    if (settledAfterMove || cropMoved || cropSizeChanged || visualMaskChanged || masked || !hasSentFullInitialTileFrame || status != CaptureFrameStatus.Updated)
                    {
                        cropDirtyRects.Add(new Rectangle(0, 0, encodeSourceW, encodeSourceH));
                    }
                    else
                    {
                        for (int di = 0; di < dirtyRects.Count; di++)
                        {
                            var dr = Rectangle.Intersect(dirtyRects[di], activeCropRelPx);
                            if (!dr.IsEmpty && dr.Width > 0 && dr.Height > 0)
                            {
                                cropDirtyRects.Add(new Rectangle(
                                    dr.Left - activeCropRelPx.Left,
                                    dr.Top - activeCropRelPx.Top,
                                    Math.Min(dr.Width, encodeSourceW - (dr.Left - activeCropRelPx.Left)),
                                    Math.Min(dr.Height, encodeSourceH - (dr.Top - activeCropRelPx.Top))));
                            }
                        }
                        if (cropDirtyRects.Count == 0)
                            cropDirtyRects.Add(new Rectangle(0, 0, encodeSourceW, encodeSourceH));
                    }

                    hasValidCpuBgraFrame = true;
                    latestFrameIsOnGpu = false;
                    hasUnencodedFrame = true;
                    lastMotionMs = nowMs;
                    idleRefineRemaining = MaxIdleRefinePasses;
                }

                byte[] encodeSourceBgra = activeScope.IsLocked ? (cropBgraBuffer ?? Array.Empty<byte>()) : bgraBuffer!;

                if (h264Encoder is not null)
                {
                    int sentSeq = Volatile.Read(ref _sentVideoSeq);
                    int ackedSeq = Volatile.Read(ref _lastAckedVideoSeq);
                    int inFlight = sentSeq - ackedSeq;
                    int e2eMs = Volatile.Read(ref _lastE2eMs);
                    bool forceIdr = _forceKeyFrameRequested;
                    bool hasFrameSource = h264Encoder.HasStagedNv12Frame || hasValidCpuBgraFrame;

                    var (shouldEncode, isWarmup, isRefine, isMotion) = ShouldEncodeCurrentTick(
                        hasFrameSource,
                        hasUnencodedFrame,
                        forceIdr,
                        warmupBurstRemaining,
                        idleRefineRemaining,
                        nowMs,
                        lastMotionMs,
                        lastEncodeMs,
                        minFrameIntervalMs,
                        inFlight,
                        _mediaQueue.Count);

                    if (!shouldEncode)
                    {
                        if (!capturer.IsHardwareAccelerated)
                            _captureWakeEvent.WaitOne((hasUnencodedFrame || warmupBurstRemaining > 0) ? 4 : 10);
                        else if (hasUnencodedFrame || warmupBurstRemaining > 0)
                            _captureWakeEvent.WaitOne(2);
                        continue;
                    }

                    // Pre-encode backpressure gate: preserve hasUnencodedFrame so the final resting frame is NEVER lost!
                    if (!forceIdr && !isWarmup && (inFlight >= 8 || _mediaQueue.Count >= MaxMediaQueueDepth - 1))
                    {
                        if (congestionStartMs == 0) congestionStartMs = nowMs;
                        lastCongestionMs = nowMs;
                        _captureWakeEvent.WaitOne(3);
                        continue;
                    }

                    if (!isWarmup)
                    {
                        if (inFlight >= 5 || e2eMs > 75)
                        {
                            if (congestionStartMs == 0) congestionStartMs = nowMs;
                            lastCongestionMs = nowMs;
                            if ((nowMs - congestionStartMs) >= 800 && (nowMs - lastBitrateDropMs) >= 1200)
                            {
                                lastBitrateDropMs = nowMs;
                                uint floorBps = Math.Max(8_000_000U, Math.Min(targetBitrate, 8_000_000U));
                                uint nextBps = Math.Max(floorBps, (uint)((ulong)currentBitrate * 80UL / 100UL));
                                if (nextBps < currentBitrate)
                                {
                                    currentBitrate = nextBps;
                                    h264Encoder.UpdateBitrate(currentBitrate);
                                }
                            }
                        }
                        else
                        {
                            congestionStartMs = 0;
                            if (inFlight <= 2 && e2eMs < 30 && (nowMs - lastCongestionMs) >= 2500 && currentBitrate < targetBitrate)
                            {
                                currentBitrate = Math.Min(targetBitrate, currentBitrate + 4_000_000U);
                                h264Encoder.UpdateBitrate(currentBitrate);
                                lastCongestionMs = nowMs;
                            }
                        }
                    }

                    byte[]? annexB = null;
                    bool isKey = false;
                    if (stagedSlot >= 0)
                    {
                        annexB = h264Encoder.EncodeStagedNv12Slot(stagedSlot, forceIdr, out isKey);
                    }
                    else if (latestFrameIsOnGpu && h264Encoder.SupportsGpuBgraInput && h264Encoder.HasStagedNv12Frame)
                    {
                        annexB = h264Encoder.EncodeLastStagedNv12(forceIdr, out isKey);
                    }
                    else if (h264Encoder.SupportsGpuBgraInput && hasValidCpuBgraFrame)
                    {
                        int cpuSlot = h264Encoder.StageCpuBgraFrame(encodeSourceBgra, encodeSourceStride);
                        if (cpuSlot >= 0)
                        {
                            latestFrameIsOnGpu = true;
                            annexB = h264Encoder.EncodeStagedNv12Slot(cpuSlot, forceIdr, out isKey);
                        }
                    }
                    else if (hasValidCpuBgraFrame)
                    {
                        annexB = h264Encoder.EncodeBgraFrame(encodeSourceBgra, encodeSourceStride, forceIdr, out isKey);
                    }

                    // NEVER fake isKey = isKey || forceIdr! Only clear _forceKeyFrameRequested on a REAL IDR slice!
                    if (forceIdr)
                    {
                        if (annexB is { Length: > 0 } && isKey)
                        {
                            _forceKeyFrameRequested = false;
                            consecutiveMissedIdr = 0;
                        }
                        else if (++consecutiveMissedIdr >= 3)
                        {
                            h264Encoder.FlushAndRestartForKeyFrame();
                            consecutiveMissedIdr = 0;
                        }
                    }

                    if (annexB is { Length: > 0 })
                    {
                        lastEncodeMs = nowMs;
                        hasSentFirstH264Frame = true;
                        if (isMotion || forceIdr)
                            hasUnencodedFrame = false;

                        if (isKey)
                            warmupBurstRemaining = Math.Max(warmupBurstRemaining, 6);
                        else if (warmupBurstRemaining > 0)
                            warmupBurstRemaining--;

                        if (isRefine)
                            idleRefineRemaining = annexB.Length < IdleRefineDoneBytes ? 0 : Math.Max(0, idleRefineRemaining - 1);

                        uint seq = unchecked((uint)Interlocked.Increment(ref _sentVideoSeq));
                        var flags = RemoteVideoFrameFlags.None;
                        if (isKey) flags |= RemoteVideoFrameFlags.KeyFrame;
                        if (h264Encoder.IsHardware) flags |= RemoteVideoFrameFlags.HardwareEncoded;

                        var msg = new RemoteH264FrameMessage
                        {
                            FrameSeq = seq,
                            Width = (ushort)h264Encoder.Width,
                            Height = (ushort)h264Encoder.Height,
                            MonitorIndex = activeScope.IsLocked ? (byte)0 : (byte)_selectedDisplayIndex,
                            Flags = flags,
                            CaptureTimestampMs = nowMs,
                            AnnexBData = annexB
                        };
                        byte[] payload = RemoteWireProtocol.EncodeH264Frame(msg);
                        EnqueueMediaFrame(RemoteFrameType.VideoH264Frame, payload, seq, isKey, ct);
                    }
                }
                else
                {
                    if (!hasUnencodedFrame || (lastEncodeMs > 0 && (nowMs - lastEncodeMs) < minFrameIntervalMs))
                    {
                        if (!capturer.IsHardwareAccelerated)
                            _captureWakeEvent.WaitOne(hasUnencodedFrame ? 4 : 10);
                        continue;
                    }

                    // Crisp RGB 4:4:4 mode OR Tier-3 fallback (only when H.264 is unavailable or explicitly requested)
                    var encodeDirtyRects = activeScope.IsLocked ? cropDirtyRects : dirtyRects;
                    if (!hasSentFullInitialTileFrame)
                    {
                        encodeDirtyRects.Clear();
                        encodeDirtyRects.Add(new Rectangle(0, 0, encodeSourceW, encodeSourceH));
                        hasSentFullInitialTileFrame = true;
                    }

                    lastEncodeMs = nowMs;
                    hasUnencodedFrame = false;

                    uint seq = unchecked((uint)Interlocked.Increment(ref _sentVideoSeq));
                    var batch = DirtyTileCodec.EncodeDirtyRects(
                        seq,
                        encodeSourceBgra,
                        encodeSourceW,
                        encodeSourceH,
                        encodeSourceStride,
                        activeScope.IsLocked ? (byte)0 : (byte)_selectedDisplayIndex,
                        encodeDirtyRects,
                        losslessOnly: false);

                    if (batch.Tiles.Count > 0)
                    {
                        byte[] encoded = RemoteWireProtocol.EncodeTileBatch(batch);
                        EnqueueMediaFrame(RemoteFrameType.DirtyTilesFrame, encoded, seq, isKeyFrame: false, ct);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteDesktopHostSession.CaptureLoop", ex);
            Stop("CaptureFailed");
        }
        finally
        {
            h264Encoder?.Dispose();
            capturer?.Dispose();
            timeEndPeriod(1);
        }
    }

    private void EncodeStandaloneCpuFrame(
        byte[] bgra,
        int width,
        int height,
        long nowMs,
        bool preferHardware,
        ref MfH264StreamEncoder? h264Encoder,
        ref bool h264Unavailable,
        ref uint targetBitrate,
        ref uint currentBitrate,
        ref bool hasSentFullInitialTileFrame,
        ref bool hasSentFirstH264Frame,
        ref int consecutiveMissedIdr,
        CancellationToken ct)
    {
        int evenW = Math.Max(64, width & ~1);
        int evenH = Math.Max(64, height & ~1);
        int stride = evenW * 4;
        bool wantH264 = _qualityPreset != RemoteQualityPreset.CrispRgb && !h264Unavailable;

        if (wantH264 && (h264Encoder is null || h264Encoder.Width != evenW || h264Encoder.Height != evenH))
        {
            h264Encoder?.Dispose();
            targetBitrate = ResolveTargetBitrate(evenW, evenH, _targetFps);
            currentBitrate = targetBitrate;
            h264Encoder = MfH264StreamEncoder.TryCreate(evenW, evenH, _targetFps, currentBitrate, preferHardware: preferHardware);
            if (h264Encoder is null) h264Unavailable = true;
            hasSentFirstH264Frame = false;
            consecutiveMissedIdr = 0;
            _forceKeyFrameRequested = true;
        }
        else if (!wantH264 && h264Encoder is not null)
        {
            h264Encoder.Dispose();
            h264Encoder = null;
        }

        if (h264Encoder is not null)
        {
            bool forceIdr = _forceKeyFrameRequested;
            byte[]? annexB = null;
            bool isKey = false;
            if (h264Encoder.SupportsGpuBgraInput)
            {
                int slot = h264Encoder.StageCpuBgraFrame(bgra, stride);
                if (slot >= 0)
                    annexB = h264Encoder.EncodeStagedNv12Slot(slot, forceIdr, out isKey);
            }
            else
            {
                annexB = h264Encoder.EncodeBgraFrame(bgra, stride, forceIdr, out isKey);
            }

            if (forceIdr && annexB is { Length: > 0 } && isKey)
            {
                _forceKeyFrameRequested = false;
                consecutiveMissedIdr = 0;
            }
            else if (forceIdr && ++consecutiveMissedIdr >= 3)
            {
                h264Encoder.FlushAndRestartForKeyFrame();
                consecutiveMissedIdr = 0;
            }

            if (annexB is { Length: > 0 })
            {
                hasSentFirstH264Frame = true;
                uint seq = unchecked((uint)Interlocked.Increment(ref _sentVideoSeq));
                var flags = RemoteVideoFrameFlags.None;
                if (isKey) flags |= RemoteVideoFrameFlags.KeyFrame;
                if (h264Encoder.IsHardware) flags |= RemoteVideoFrameFlags.HardwareEncoded;
                var msg = new RemoteH264FrameMessage
                {
                    FrameSeq = seq,
                    Width = (ushort)h264Encoder.Width,
                    Height = (ushort)h264Encoder.Height,
                    MonitorIndex = 0,
                    Flags = flags,
                    CaptureTimestampMs = nowMs,
                    AnnexBData = annexB
                };
                EnqueueMediaFrame(RemoteFrameType.VideoH264Frame, RemoteWireProtocol.EncodeH264Frame(msg), seq, isKey, ct);
            }
        }
        else
        {
            hasSentFullInitialTileFrame = true;
            _forceKeyFrameRequested = false;
            uint seq = unchecked((uint)Interlocked.Increment(ref _sentVideoSeq));
            var rects = new List<Rectangle> { new(0, 0, evenW, evenH) };
            var batch = DirtyTileCodec.EncodeDirtyRects(seq, bgra, evenW, evenH, stride, 0, rects, losslessOnly: false);
            if (batch.Tiles.Count > 0)
                EnqueueMediaFrame(RemoteFrameType.DirtyTilesFrame, RemoteWireProtocol.EncodeTileBatch(batch), seq, isKeyFrame: false, ct);
        }
    }

    private void EnqueueCursorUpdate(RemoteCapturedCursor cursor)
    {
        if (cursor.ShapeChanged && cursor.BgraPixels is { Length: > 0 })
        {
            var shape = new RemoteCursorShapeMessage
            {
                ShapeHash = cursor.ShapeHash,
                Width = (ushort)cursor.Width,
                Height = (ushort)cursor.Height,
                HotX = (short)cursor.HotX,
                HotY = (short)cursor.HotY,
                Format = cursor.Format,
                BgraPixels = cursor.BgraPixels
            };
            EnqueueHighControl(RemoteFrameType.CursorShape, RemoteWireProtocol.EncodeCursorShape(shape));
        }

        bool isLocked;
        Rectangle cropRel;
        lock (_stateLock)
        {
            isLocked = _shareScope.IsLocked;
            cropRel = _activeCropRelPx;
        }

        int curX = cursor.X;
        int curY = cursor.Y;
        bool effectiveVisible;
        if (isLocked)
        {
            curX = cursor.X - cropRel.Left;
            curY = cursor.Y - cropRel.Top;
            bool inside = !_isScopePlaceholderActive &&
                          curX >= 0 && curX < cropRel.Width &&
                          curY >= 0 && curY < cropRel.Height;
            effectiveVisible = inside && cursor.Visible;
        }
        else
        {
            effectiveVisible = cursor.Visible || _isPrivacyScreenActive;
        }

        var move = new RemoteCursorMoveMessage(
            (short)Net48Compat.Clamp(curX, short.MinValue, short.MaxValue),
            (short)Net48Compat.Clamp(curY, short.MinValue, short.MaxValue),
            effectiveVisible,
            cursor.ShapeHash);
        EnqueueCursorMove(RemoteWireProtocol.EncodeCursorMove(move));
    }

    private uint ResolveTargetBitrate(int width, int height, int fps)
    {
        int preferred = _preferredBitrateMbps;
        if (preferred > 0)
        {
            ulong bps = (ulong)preferred * 1_000_000UL;
            return (uint)Math.Max(MfH264StreamEncoder.MinBitrateBps, Math.Min(MfH264StreamEncoder.MaxBitrateBps, bps));
        }
        return MfH264StreamEncoder.RecommendBitrateForResolution(width, height, fps);
    }

    private static IRemoteScreenCapturer CreateBestCapturer(RemoteDisplayInfo display)
    {
        var dxgi = DxgiDesktopDuplicator.TryCreate(display);
        if (dxgi is not null) return dxgi;
        return new GdiDirtyTileCapturer(display);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop("Disposed");
        try { _captureWakeEvent.Dispose(); } catch { }
        try { _mediaSlotAvailable.Dispose(); } catch { }
        try { _ctrlSendSignal.Dispose(); } catch { }
        try { _mediaSendSignal.Dispose(); } catch { }
        _cts.Dispose();
    }
}
