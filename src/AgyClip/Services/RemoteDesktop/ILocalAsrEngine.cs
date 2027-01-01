namespace AgyClip.Services.RemoteDesktop;

public readonly record struct LocalAsrRecognitionEvent(long UtteranceId, string Text, bool IsFinal);

public interface ILocalAsrSession : IDisposable
{
    List<LocalAsrRecognitionEvent> PushAudio(float[] pcmMono16k, int count);
    List<LocalAsrRecognitionEvent> Finish();
    void SetContextHint(string? title);
}

public interface ILocalAsrEngine : IDisposable
{
    string EngineName { get; }
    bool IsLoaded { get; }
    ILocalAsrSession? CreateSession(string langCode, bool lowCpuMode, out string? error);
}
