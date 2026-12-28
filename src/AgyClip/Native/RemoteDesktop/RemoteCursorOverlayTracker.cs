namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Tracks whether the remote Host's live cursor should be drawn as a GPU overlay on top of the video stream
/// so the Viewer keeps 0 ms native HCURSOR latency when actively driving AND immediately sees the Host's
/// cursor whenever the Host moves the mouse physically, the local mouse leaves the viewport, or ViewOnly mode is active.
/// </summary>
public sealed class RemoteCursorOverlayTracker
{
    public const int RecentTrailCapacity = 24;
    public const long RecentTrailWindowMs = 260;
    public const long IdleThresholdMs = 120;
    public const int IdleDivergencePx = 3;
    public const int ActiveDivergencePx = 28;

    private readonly struct TrailSample
    {
        public readonly int X;
        public readonly int Y;
        public readonly long TickMs;

        public TrailSample(int x, int y, long tickMs)
        {
            X = x;
            Y = y;
            TickMs = tickMs;
        }
    }

    private readonly TrailSample[] _trail = new TrailSample[RecentTrailCapacity];
    private int _trailWriteIdx;
    private int _trailCount;

    private bool _isControlMode = true;
    private bool _isLocalMouseInside;
    private bool _hasLocalTarget;
    private int _lastLocalX;
    private int _lastLocalY;
    private long _lastLocalMoveMs;

    private bool _hasRemotePos;
    private bool _remoteVisible;
    private int _lastRemoteX;
    private int _lastRemoteY;
    private bool _showRemoteOverlay;

    public bool IsControlMode
    {
        get => _isControlMode;
        set
        {
            _isControlMode = value;
            if (!value)
                _showRemoteOverlay = _hasRemotePos && _remoteVisible;
        }
    }

    public bool IsLocalMouseInside => _isLocalMouseInside;
    public bool ShouldShowRemoteOverlay => _showRemoteOverlay && _remoteVisible;

    public bool OnLocalMouseMoved(int remoteX, int remoteY, long nowMs)
    {
        _isLocalMouseInside = true;
        _hasLocalTarget = true;
        _lastLocalX = remoteX;
        _lastLocalY = remoteY;
        _lastLocalMoveMs = nowMs;

        _trail[_trailWriteIdx] = new TrailSample(remoteX, remoteY, nowMs);
        _trailWriteIdx = (_trailWriteIdx + 1) % RecentTrailCapacity;
        if (_trailCount < RecentTrailCapacity)
            _trailCount++;

        if (_isControlMode)
            _showRemoteOverlay = false;

        return ShouldShowRemoteOverlay;
    }

    public bool OnLocalMouseButtonOrWheel(int remoteX, int remoteY, long nowMs) =>
        OnLocalMouseMoved(remoteX, remoteY, nowMs);

    public bool OnLocalMouseLeft()
    {
        _isLocalMouseInside = false;
        if (_hasRemotePos && _remoteVisible)
            _showRemoteOverlay = true;
        return ShouldShowRemoteOverlay;
    }

    public bool OnRemoteCursorMoved(int remoteX, int remoteY, bool visible, long nowMs)
    {
        bool moved = !_hasRemotePos || remoteX != _lastRemoteX || remoteY != _lastRemoteY;
        _hasRemotePos = true;
        _remoteVisible = visible;
        _lastRemoteX = remoteX;
        _lastRemoteY = remoteY;

        if (!visible)
        {
            _showRemoteOverlay = false;
            return false;
        }

        if (!_isControlMode || !_isLocalMouseInside || !_hasLocalTarget)
        {
            _showRemoteOverlay = true;
            return true;
        }

        if (_showRemoteOverlay)
            return true;

        long idleMs = nowMs - _lastLocalMoveMs;
        int distFromLast = Math.Max(Math.Abs(remoteX - _lastLocalX), Math.Abs(remoteY - _lastLocalY));

        if (idleMs >= IdleThresholdMs)
        {
            if (moved && distFromLast > IdleDivergencePx)
                _showRemoteOverlay = true;
        }
        else
        {
            double minDist = ComputeMinDistanceToRecentTrail(remoteX, remoteY, nowMs);
            if (minDist > ActiveDivergencePx)
                _showRemoteOverlay = true;
        }

        return ShouldShowRemoteOverlay;
    }

    private double ComputeMinDistanceToRecentTrail(int px, int py, long nowMs)
    {
        long minTick = nowMs - RecentTrailWindowMs;
        double minDist = double.MaxValue;
        bool hasPrev = false;
        int prevX = 0;
        int prevY = 0;

        int startIdx = _trailCount < RecentTrailCapacity ? 0 : _trailWriteIdx;
        for (int i = 0; i < _trailCount; i++)
        {
            int idx = (startIdx + i) % RecentTrailCapacity;
            var s = _trail[idx];
            if (s.TickMs < minTick || s.TickMs > nowMs)
            {
                hasPrev = false;
                continue;
            }

            double dPoint = Math.Sqrt(DistSq(px, py, s.X, s.Y));
            if (dPoint < minDist) minDist = dPoint;

            if (hasPrev)
            {
                double dSeg = PointToSegmentDistance(px, py, prevX, prevY, s.X, s.Y);
                if (dSeg < minDist) minDist = dSeg;
            }

            prevX = s.X;
            prevY = s.Y;
            hasPrev = true;
        }

        if (minDist == double.MaxValue)
            return Math.Sqrt(DistSq(px, py, _lastLocalX, _lastLocalY));

        return minDist;
    }

    private static double DistSq(double ax, double ay, double bx, double by)
    {
        double dx = ax - bx;
        double dy = ay - by;
        return dx * dx + dy * dy;
    }

    private static double PointToSegmentDistance(double px, double py, double ax, double ay, double bx, double by)
    {
        double vx = bx - ax;
        double vy = by - ay;
        double lenSq = vx * vx + vy * vy;
        if (lenSq <= 1e-6)
            return Math.Sqrt(DistSq(px, py, ax, ay));

        double t = ((px - ax) * vx + (py - ay) * vy) / lenSq;
        if (t < 0.0) t = 0.0;
        else if (t > 1.0) t = 1.0;

        double projX = ax + t * vx;
        double projY = ay + t * vy;
        return Math.Sqrt(DistSq(px, py, projX, projY));
    }
}
