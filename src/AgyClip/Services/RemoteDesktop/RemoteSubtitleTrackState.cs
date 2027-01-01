using AgyClip.Models;

namespace AgyClip.Services.RemoteDesktop;

public readonly record struct RemoteSubtitleTrackSnapshot(
    bool HasViewerLine,
    string ViewerName,
    string ViewerText,
    bool ViewerIsFinal,
    double ViewerOpacity,
    bool HasHostLine,
    string HostName,
    string HostText,
    bool HostIsFinal,
    double HostOpacity)
{
    public bool HasAnyVisible => HasViewerLine || HasHostLine;
}

/// <summary>
/// Pure two-track subtitle state machine (Viewer row + Host row) with stale-utterance filtering
/// and smooth silence fade-out timing.
/// </summary>
public sealed class RemoteSubtitleTrackState
{
    private sealed class TrackSlot
    {
        public long UtteranceId;
        public long Sequence;
        public string SpeakerName = string.Empty;
        public string Text = string.Empty;
        public bool IsFinal;
        public long UpdatedAtTickMs;
        public bool HasValue;
    }

    private readonly TrackSlot _viewer = new();
    private readonly TrackSlot _host = new();

    public void ApplyUpdate(RemoteLiveSubtitlePayload payload, long nowTickMs)
    {
        if (payload is null) return;
        string clean = (payload.Text ?? string.Empty).Trim();
        if (clean.Length == 0) return;
        if (clean.Length > 240)
            clean = clean.Substring(0, 240);

        var slot = payload.SpeakerRole == RemoteSubtitleSpeakerRole.Host ? _host : _viewer;
        if (slot.HasValue)
        {
            if (payload.UtteranceId < slot.UtteranceId)
                return;
            if (payload.UtteranceId == slot.UtteranceId)
            {
                if (payload.Sequence != 0 && slot.Sequence != 0 && payload.Sequence < slot.Sequence)
                    return;
                if (slot.IsFinal && !payload.IsFinal)
                    return;
            }
        }

        slot.HasValue = true;
        slot.UtteranceId = payload.UtteranceId;
        slot.Sequence = payload.Sequence;
        slot.SpeakerName = (payload.SpeakerName ?? string.Empty).Trim();
        slot.Text = clean;
        slot.IsFinal = payload.IsFinal;
        slot.UpdatedAtTickMs = nowTickMs;
    }

    public RemoteSubtitleTrackSnapshot GetVisibleSnapshot(long nowTickMs, int expireMs = 7500, int fadeMs = 350)
    {
        var (hv, vOp) = EvaluateVisibility(_viewer, nowTickMs, expireMs, fadeMs);
        var (hh, hOp) = EvaluateVisibility(_host, nowTickMs, expireMs, fadeMs);

        return new RemoteSubtitleTrackSnapshot(
            HasViewerLine: hv,
            ViewerName: hv ? _viewer.SpeakerName : string.Empty,
            ViewerText: hv ? _viewer.Text : string.Empty,
            ViewerIsFinal: hv && _viewer.IsFinal,
            ViewerOpacity: vOp,
            HasHostLine: hh,
            HostName: hh ? _host.SpeakerName : string.Empty,
            HostText: hh ? _host.Text : string.Empty,
            HostIsFinal: hh && _host.IsFinal,
            HostOpacity: hOp);
    }

    public void Clear()
    {
        _viewer.HasValue = false;
        _viewer.Text = string.Empty;
        _viewer.UtteranceId = 0;
        _viewer.Sequence = 0;
        _host.HasValue = false;
        _host.Text = string.Empty;
        _host.UtteranceId = 0;
        _host.Sequence = 0;
    }

    private static (bool Visible, double Opacity) EvaluateVisibility(TrackSlot slot, long nowTickMs, int expireMs, int fadeMs)
    {
        if (!slot.HasValue || string.IsNullOrEmpty(slot.Text))
            return (false, 0.0);

        long age = Math.Max(0, nowTickMs - slot.UpdatedAtTickMs);
        if (age >= expireMs)
            return (false, 0.0);

        if (fadeMs > 0 && age > expireMs - fadeMs)
        {
            double remaining = expireMs - age;
            return (true, Math.Max(0.0, Math.Min(1.0, remaining / fadeMs)));
        }

        return (true, 1.0);
    }
}
