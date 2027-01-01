using AgyClip.Native.RemoteDesktop;

namespace AgyClip.Services.RemoteDesktop;

/// <summary>
/// Ref-counted shared TinyASR model host (loads zh.tzf + silero_vad.onnx lazily once at ~61 MB RAM
/// and releases immediately when idle or uninstalled).
/// </summary>
public sealed class TinyAsrEngine : ILocalAsrEngine
{
    private static readonly object SharedLock = new();
    private static IntPtr _sharedModelsPtr;
    private static int _activeSessions;
    private static bool _pendingUnload;
    private static string? _loadedAsrPath;
    private static string? _loadedVadPath;

    public string EngineName => "TinyASR (zh)";

    public bool IsLoaded
    {
        get
        {
            lock (SharedLock)
                return _sharedModelsPtr != IntPtr.Zero;
        }
    }

    public ILocalAsrSession? CreateSession(string langCode, bool lowCpuMode, out string? error)
    {
        var install = TinyAsrModelManager.InspectInstallation();
        if (!install.HasNativeDll)
        {
            error = "MissingDll";
            return null;
        }
        if (!install.HasAsrModel || !install.HasVadModel)
        {
            error = "ModelMissing";
            return null;
        }

        IntPtr modelsPtr;
        lock (SharedLock)
        {
            if (_sharedModelsPtr == IntPtr.Zero ||
                !string.Equals(_loadedAsrPath, install.AsrModelPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_loadedVadPath, install.VadModelPath, StringComparison.OrdinalIgnoreCase))
            {
                if (_sharedModelsPtr != IntPtr.Zero && _activeSessions == 0)
                {
                    TinyAsrNative.tinyasr_free(_sharedModelsPtr);
                    _sharedModelsPtr = IntPtr.Zero;
                }

                if (_sharedModelsPtr == IntPtr.Zero)
                {
                    var ptr = TinyAsrNative.LoadModelsFile(install.AsrModelPath, install.VadModelPath, out error);
                    if (ptr == IntPtr.Zero)
                        return null;
                    TinyAsrNative.tinyasr_set_threads(ptr, 2);
                    _sharedModelsPtr = ptr;
                    _pendingUnload = false;
                    _loadedAsrPath = install.AsrModelPath;
                    _loadedVadPath = install.VadModelPath;
                }
            }

            modelsPtr = _sharedModelsPtr;
            _pendingUnload = false;
            _activeSessions++;
        }

        uint beam = lowCpuMode ? 1u : 0u;
        IntPtr sessionPtr = TinyAsrNative.CreateSession(modelsPtr, string.IsNullOrWhiteSpace(langCode) ? "zh-Hans" : langCode, beam, lowCpuMode, out error);
        if (sessionPtr == IntPtr.Zero)
        {
            DecrementSessionRef();
            return null;
        }

        return new TinyAsrSessionWrapper(sessionPtr);
    }

    public static void ReleaseIdleModels(bool deferIfBusy = false)
    {
        lock (SharedLock)
        {
            if (_sharedModelsPtr == IntPtr.Zero)
            {
                _pendingUnload = false;
                return;
            }

            if (_activeSessions == 0)
            {
                TinyAsrNative.tinyasr_free(_sharedModelsPtr);
                _sharedModelsPtr = IntPtr.Zero;
                _pendingUnload = false;
                _loadedAsrPath = null;
                _loadedVadPath = null;
            }
            else if (deferIfBusy)
            {
                // Never free native weights while a session holds &'static Models; defer until last session exits.
                _pendingUnload = true;
            }
        }
    }

    private static void DecrementSessionRef()
    {
        lock (SharedLock)
        {
            if (_activeSessions > 0)
                _activeSessions--;

            if (_activeSessions == 0 && _pendingUnload && _sharedModelsPtr != IntPtr.Zero)
            {
                TinyAsrNative.tinyasr_free(_sharedModelsPtr);
                _sharedModelsPtr = IntPtr.Zero;
                _pendingUnload = false;
                _loadedAsrPath = null;
                _loadedVadPath = null;
            }
        }
    }

    public void Dispose()
    {
        // Shared weights are ref-counted and released via ReleaseIdleModels().
    }

    private sealed class TinyAsrSessionWrapper : ILocalAsrSession
    {
        private IntPtr _sessionPtr;
        private readonly TinyAsrTranscriptAssembler _assembler = new();
        private bool _disposed;

        public TinyAsrSessionWrapper(IntPtr sessionPtr)
        {
            _sessionPtr = sessionPtr;
        }

        public List<LocalAsrRecognitionEvent> PushAudio(float[] pcmMono16k, int count)
        {
            if (_disposed || _sessionPtr == IntPtr.Zero || pcmMono16k is null || count <= 0)
                return new List<LocalAsrRecognitionEvent>();

            string json = TinyAsrNative.PushAudioJson(_sessionPtr, pcmMono16k, count);
            var evs = _assembler.ProcessEventsJson(json);
            return ConvertEvents(evs);
        }

        public List<LocalAsrRecognitionEvent> Finish()
        {
            if (_disposed || _sessionPtr == IntPtr.Zero)
                return new List<LocalAsrRecognitionEvent>();

            string json = TinyAsrNative.FinishSessionJson(_sessionPtr);
            var evs = _assembler.FinishAndFlush(json);
            return ConvertEvents(evs);
        }

        public void SetContextHint(string? title)
        {
            if (_disposed || _sessionPtr == IntPtr.Zero)
                return;
            TinyAsrNative.SetSessionContext(_sessionPtr, title, null, null, 0f);
        }

        private static List<LocalAsrRecognitionEvent> ConvertEvents(List<TinyAsrUtteranceEvent> source)
        {
            if (source.Count == 0)
                return new List<LocalAsrRecognitionEvent>(0);

            var list = new List<LocalAsrRecognitionEvent>(source.Count);
            for (int i = 0; i < source.Count; i++)
                list.Add(new LocalAsrRecognitionEvent(source[i].UtteranceId, source[i].Text, source[i].IsFinal));
            return list;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_sessionPtr != IntPtr.Zero)
            {
                try { TinyAsrNative.tinyasr_session_free(_sessionPtr); } catch { }
                _sessionPtr = IntPtr.Zero;
            }
            DecrementSessionRef();
        }
    }
}
