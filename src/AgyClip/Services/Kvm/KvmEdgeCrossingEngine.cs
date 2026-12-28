using AgyClip.Models;

namespace AgyClip.Services.Kvm;

/// <summary>
/// Pure, unit-testable multi-monitor edge-crossing geometry & hysteresis engine for Software KVM.
/// Strictly requires outward physical Raw Input delta (outwardDelta > 0) so motionless cursors
/// resting on screen bezels can never trigger accidental crossings or hijacks.
/// </summary>
public sealed class KvmEdgeCrossingEngine
{
    public const int CornerDeadzonePx = 16;
    public const int EdgeTolerancePx = 4;
    public const int PushThroughOvershootPx = 18;
    public const int PushThroughDwellMs = 90;
    public const int PostReturnCooldownMs = 250;
    public const int EntryInwardNudgePx = 16;
    public const int ReturnInwardNudgePx = 16;
    public const int PushResetTimeoutMs = 260;

    private readonly object _lock = new();
    private long _cooldownUntilMs;
    private long _remoteGraceUntilMs;

    private bool _localPushActive;
    private long _localPushStartMs;
    private long _localLastPushMs;
    private int _localAccumulatedPush;
    private int _localPushCount;

    private bool _remotePushActive;
    private long _remotePushStartMs;
    private long _remoteLastPushMs;
    private int _remoteAccumulatedPush;
    private int _remotePushCount;

    public void ResetLocalPush()
    {
        lock (_lock)
        {
            _localPushActive = false;
            _localAccumulatedPush = 0;
            _localPushCount = 0;
        }
    }

    public void ResetRemotePush(long nowMs, int gracePeriodMs = PostReturnCooldownMs)
    {
        lock (_lock)
        {
            _remotePushActive = false;
            _remoteAccumulatedPush = 0;
            _remotePushCount = 0;
            _remoteGraceUntilMs = nowMs + gracePeriodMs;
        }
    }

    public void StartReturnCooldown(long nowMs, int cooldownMs = PostReturnCooldownMs)
    {
        lock (_lock)
        {
            _cooldownUntilMs = nowMs + cooldownMs;
            _localPushActive = false;
            _localAccumulatedPush = 0;
            _localPushCount = 0;
        }
    }

    public static bool HasAdjacentMonitorBeyond(
        RemoteDisplayInfo current,
        IReadOnlyList<RemoteDisplayInfo> all,
        KvmScreenEdge edge,
        int cursorX,
        int cursorY,
        int borderTolerancePx = 6)
    {
        int curRight = current.Left + current.Width;
        int curBottom = current.Top + current.Height;

        for (int i = 0; i < all.Count; i++)
        {
            var other = all[i];
            if (other.Index == current.Index &&
                other.Left == current.Left &&
                other.Top == current.Top &&
                other.Width == current.Width &&
                other.Height == current.Height)
            {
                continue;
            }

            int othRight = other.Left + other.Width;
            int othBottom = other.Top + other.Height;

            switch (edge)
            {
                case KvmScreenEdge.Right:
                    if (other.Left >= curRight - borderTolerancePx &&
                        other.Left <= curRight + borderTolerancePx &&
                        cursorY >= other.Top - borderTolerancePx &&
                        cursorY < othBottom + borderTolerancePx)
                        return true;
                    break;

                case KvmScreenEdge.Left:
                    if (othRight >= current.Left - borderTolerancePx &&
                        othRight <= current.Left + borderTolerancePx &&
                        cursorY >= other.Top - borderTolerancePx &&
                        cursorY < othBottom + borderTolerancePx)
                        return true;
                    break;

                case KvmScreenEdge.Top:
                    if (othBottom >= current.Top - borderTolerancePx &&
                        othBottom <= current.Top + borderTolerancePx &&
                        cursorX >= other.Left - borderTolerancePx &&
                        cursorX < othRight + borderTolerancePx)
                        return true;
                    break;

                case KvmScreenEdge.Bottom:
                    if (other.Top >= curBottom - borderTolerancePx &&
                        other.Top <= curBottom + borderTolerancePx &&
                        cursorX >= other.Left - borderTolerancePx &&
                        cursorX < othRight + borderTolerancePx)
                        return true;
                    break;
            }
        }
        return false;
    }

    public static bool IsOutsideCornerDeadzone(RemoteDisplayInfo mon, KvmScreenEdge edge, int x, int y, int deadzonePx = CornerDeadzonePx)
    {
        if (edge is KvmScreenEdge.Left or KvmScreenEdge.Right)
        {
            int minSpan = Math.Min(deadzonePx, Math.Max(0, mon.Height / 4));
            return y >= mon.Top + minSpan && y <= mon.Top + mon.Height - 1 - minSpan;
        }
        else
        {
            int minSpan = Math.Min(deadzonePx, Math.Max(0, mon.Width / 4));
            return x >= mon.Left + minSpan && x <= mon.Left + mon.Width - 1 - minSpan;
        }
    }

    public static float ComputeEdgeRatio(RemoteDisplayInfo mon, KvmScreenEdge edge, double x, double y)
    {
        if (edge is KvmScreenEdge.Left or KvmScreenEdge.Right)
        {
            double span = Math.Max(1.0, mon.Height - 1.0);
            return (float)Net48Compat.Clamp((y - mon.Top) / span, 0.0, 1.0);
        }
        else
        {
            double span = Math.Max(1.0, mon.Width - 1.0);
            return (float)Net48Compat.Clamp((x - mon.Left) / span, 0.0, 1.0);
        }
    }

    public static RemoteDisplayInfo? FindContainingOrNearestMonitor(IReadOnlyList<RemoteDisplayInfo> displays, double x, double y)
    {
        if (displays is null || displays.Count == 0) return null;

        for (int i = 0; i < displays.Count; i++)
        {
            var d = displays[i];
            if (x >= d.Left && x < d.Left + d.Width && y >= d.Top && y < d.Top + d.Height)
                return d;
        }

        RemoteDisplayInfo best = displays[0];
        double bestDistSq = double.MaxValue;
        for (int i = 0; i < displays.Count; i++)
        {
            var d = displays[i];
            double cx = Net48Compat.Clamp(x, d.Left, d.Left + Math.Max(0, d.Width - 1));
            double cy = Net48Compat.Clamp(y, d.Top, d.Top + Math.Max(0, d.Height - 1));
            double dx = x - cx;
            double dy = y - cy;
            double distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = d;
            }
        }
        return best;
    }

    public static RemoteDisplayInfo? PickOutermostMonitor(IReadOnlyList<RemoteDisplayInfo> displays, KvmScreenEdge edge)
    {
        if (displays is null || displays.Count == 0) return null;
        RemoteDisplayInfo best = displays[0];
        for (int i = 1; i < displays.Count; i++)
        {
            var d = displays[i];
            bool replace = edge switch
            {
                KvmScreenEdge.Left => d.Left < best.Left,
                KvmScreenEdge.Right => (d.Left + d.Width) > (best.Left + best.Width),
                KvmScreenEdge.Top => d.Top < best.Top,
                KvmScreenEdge.Bottom => (d.Top + d.Height) > (best.Top + best.Height),
                _ => false
            };
            if (replace) best = d;
        }
        return best;
    }

    private static int ComputeEdgeDistance(RemoteDisplayInfo mon, KvmScreenEdge edge, double x, double y) => edge switch
    {
        KvmScreenEdge.Right => (int)Math.Floor((mon.Left + mon.Width - 1) - x),
        KvmScreenEdge.Left => (int)Math.Floor(x - mon.Left),
        KvmScreenEdge.Top => (int)Math.Floor(y - mon.Top),
        KvmScreenEdge.Bottom => (int)Math.Floor((mon.Top + mon.Height - 1) - y),
        _ => int.MaxValue
    };

    private static int ComputeOutwardOvershoot(RemoteDisplayInfo mon, KvmScreenEdge edge, double x, double y) => edge switch
    {
        KvmScreenEdge.Right => (int)Math.Floor(x - (mon.Left + mon.Width - 1)),
        KvmScreenEdge.Left => (int)Math.Floor(mon.Left - x),
        KvmScreenEdge.Top => (int)Math.Floor(mon.Top - y),
        KvmScreenEdge.Bottom => (int)Math.Floor(y - (mon.Top + mon.Height - 1)),
        _ => -1
    };

    private static int ComputeOutwardDelta(KvmScreenEdge edge, int dx, int dy) => edge switch
    {
        KvmScreenEdge.Right => dx,
        KvmScreenEdge.Left => -dx,
        KvmScreenEdge.Top => -dy,
        KvmScreenEdge.Bottom => dy,
        _ => 0
    };

    public bool EvaluateLocalEdgePush(
        int cursorX,
        int cursorY,
        int rawDx,
        int rawDy,
        KvmScreenEdge peerEdge,
        IReadOnlyList<RemoteDisplayInfo> displays,
        long nowMs,
        out float entryRatio)
    {
        entryRatio = 0.5f;
        var mon = FindContainingOrNearestMonitor(displays, cursorX, cursorY);
        if (mon is null) return false;

        lock (_lock)
        {
            if (nowMs < _cooldownUntilMs)
            {
                _localPushActive = false;
                _localAccumulatedPush = 0;
                _localPushCount = 0;
                return false;
            }

            // Strictly require real outward physical movement — motionless cursor at edge NEVER crosses.
            // Ignore pure tangential micro-jitter (outwardDelta == 0) so accumulated push survives.
            int outwardDelta = ComputeOutwardDelta(peerEdge, rawDx, rawDy);
            int edgeDistance = ComputeEdgeDistance(mon, peerEdge, cursorX, cursorY);
            if (HasAdjacentMonitorBeyond(mon, displays, peerEdge, cursorX, cursorY) ||
                !IsOutsideCornerDeadzone(mon, peerEdge, cursorX, cursorY))
            {
                _localPushActive = false;
                _localAccumulatedPush = 0;
                _localPushCount = 0;
                return false;
            }

            if (outwardDelta < 0 || (edgeDistance > EdgeTolerancePx && outwardDelta <= edgeDistance))
            {
                _localPushActive = false;
                _localAccumulatedPush = 0;
                _localPushCount = 0;
                return false;
            }

            if (outwardDelta == 0)
            {
                if (_localPushActive && (nowMs - _localLastPushMs) > PushResetTimeoutMs)
                {
                    _localPushActive = false;
                    _localAccumulatedPush = 0;
                    _localPushCount = 0;
                }
                return false;
            }

            int effectiveOutward = edgeDistance <= EdgeTolerancePx ? outwardDelta : (outwardDelta - edgeDistance);
            if (effectiveOutward <= 0)
                return false;

            if (!_localPushActive || (nowMs - _localLastPushMs) > PushResetTimeoutMs)
            {
                _localPushActive = true;
                _localPushStartMs = nowMs;
                _localAccumulatedPush = 0;
                _localPushCount = 0;
            }

            _localLastPushMs = nowMs;
            _localAccumulatedPush += effectiveOutward;
            _localPushCount++;

            bool triggered = _localAccumulatedPush >= PushThroughOvershootPx ||
                             ((nowMs - _localPushStartMs) >= PushThroughDwellMs && _localPushCount >= 2 && _localAccumulatedPush >= 4);
            if (!triggered)
                return false;

            entryRatio = ComputeEdgeRatio(mon, peerEdge, cursorX, cursorY);
            _localPushActive = false;
            _localAccumulatedPush = 0;
            _localPushCount = 0;
            return true;
        }
    }

    public static (int X, int Y) ComputeEntryLandingPoint(
        IReadOnlyList<RemoteDisplayInfo> displays,
        KvmScreenEdge entryEdge,
        float ratio,
        int nudgePx = EntryInwardNudgePx)
    {
        var mon = PickOutermostMonitor(displays, entryEdge);
        if (mon is null) return (0, 0);

        float r = (float)Net48Compat.Clamp(ratio, 0.0, 1.0);
        int maxX = mon.Left + Math.Max(0, mon.Width - 1);
        int maxY = mon.Top + Math.Max(0, mon.Height - 1);
        int safeNudgeX = Math.Min(nudgePx, Math.Max(0, mon.Width / 4));
        int safeNudgeY = Math.Min(nudgePx, Math.Max(0, mon.Height / 4));

        return entryEdge switch
        {
            KvmScreenEdge.Left => (
                mon.Left + safeNudgeX,
                (int)Math.Round(mon.Top + r * Math.Max(0, mon.Height - 1))),
            KvmScreenEdge.Right => (
                maxX - safeNudgeX,
                (int)Math.Round(mon.Top + r * Math.Max(0, mon.Height - 1))),
            KvmScreenEdge.Top => (
                (int)Math.Round(mon.Left + r * Math.Max(0, mon.Width - 1)),
                mon.Top + safeNudgeY),
            KvmScreenEdge.Bottom => (
                (int)Math.Round(mon.Left + r * Math.Max(0, mon.Width - 1)),
                maxY - safeNudgeY),
            _ => (mon.Left + safeNudgeX, (int)Math.Round(mon.Top + r * Math.Max(0, mon.Height - 1)))
        };
    }

    public (int X, int Y) ComputeReturnLandingPoint(
        IReadOnlyList<RemoteDisplayInfo> displays,
        KvmScreenEdge localPeerEdge,
        float exitRatio,
        long nowMs,
        int nudgePx = ReturnInwardNudgePx)
    {
        StartReturnCooldown(nowMs);
        return ComputeEntryLandingPoint(displays, localPeerEdge, exitRatio, nudgePx);
    }

    public void EvaluateRemoteMoveAndReturn(
        double curX,
        double curY,
        int dx,
        int dy,
        KvmScreenEdge returnEdge,
        IReadOnlyList<RemoteDisplayInfo> displays,
        long nowMs,
        out double clampedX,
        out double clampedY,
        out bool shouldReturn,
        out float exitRatio)
    {
        shouldReturn = false;
        exitRatio = 0.5f;

        double candX = curX + dx;
        double candY = curY + dy;

        var mon = FindContainingOrNearestMonitor(displays, curX, curY);
        if (mon is null)
        {
            clampedX = candX;
            clampedY = candY;
            return;
        }

        int outwardDelta = ComputeOutwardDelta(returnEdge, dx, dy);
        int overshoot = ComputeOutwardOvershoot(mon, returnEdge, candX, candY);
        int curEdgeDist = ComputeEdgeDistance(mon, returnEdge, curX, curY);
        int checkX = (int)Math.Round(Net48Compat.Clamp(candX, mon.Left, mon.Left + Math.Max(0, mon.Width - 1)));
        int checkY = (int)Math.Round(Net48Compat.Clamp(candY, mon.Top, mon.Top + Math.Max(0, mon.Height - 1)));

        bool atEdgeWithoutObstacle =
            !HasAdjacentMonitorBeyond(mon, displays, returnEdge, checkX, checkY) &&
            IsOutsideCornerDeadzone(mon, returnEdge, checkX, checkY);

        lock (_lock)
        {
            if (!atEdgeWithoutObstacle || outwardDelta < 0 || (curEdgeDist > EdgeTolerancePx && overshoot < 0))
            {
                _remotePushActive = false;
                _remoteAccumulatedPush = 0;
                _remotePushCount = 0;
            }
            else if (outwardDelta == 0)
            {
                if (_remotePushActive && (nowMs - _remoteLastPushMs) > PushResetTimeoutMs)
                {
                    _remotePushActive = false;
                    _remoteAccumulatedPush = 0;
                    _remotePushCount = 0;
                }
            }
            else if (nowMs >= _remoteGraceUntilMs && (curEdgeDist <= EdgeTolerancePx || overshoot >= 0))
            {
                int effectiveOutward = curEdgeDist <= EdgeTolerancePx ? outwardDelta : Math.Max(0, overshoot);
                if (effectiveOutward > 0)
                {
                    if (!_remotePushActive || (nowMs - _remoteLastPushMs) > PushResetTimeoutMs)
                    {
                        _remotePushActive = true;
                        _remotePushStartMs = nowMs;
                        _remoteAccumulatedPush = 0;
                        _remotePushCount = 0;
                    }

                    _remoteLastPushMs = nowMs;
                    _remoteAccumulatedPush += effectiveOutward;
                    _remotePushCount++;

                    if (_remoteAccumulatedPush >= PushThroughOvershootPx ||
                        ((nowMs - _remotePushStartMs) >= PushThroughDwellMs && _remotePushCount >= 2 && _remoteAccumulatedPush >= 4))
                    {
                        shouldReturn = true;
                        exitRatio = ComputeEdgeRatio(mon, returnEdge, candX, candY);
                        _remotePushActive = false;
                        _remoteAccumulatedPush = 0;
                        _remotePushCount = 0;
                    }
                }
            }
        }

        var targetMon = FindContainingOrNearestMonitor(displays, candX, candY) ?? mon;
        clampedX = Net48Compat.Clamp(candX, targetMon.Left, targetMon.Left + Math.Max(0, targetMon.Width - 1));
        clampedY = Net48Compat.Clamp(candY, targetMon.Top, targetMon.Top + Math.Max(0, targetMon.Height - 1));
    }
}
