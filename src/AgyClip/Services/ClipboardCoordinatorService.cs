using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Storage;

namespace AgyClip.Services;

public sealed class ClipboardCoordinatorService
{
    private readonly SqliteClipRepository _repository;
    private readonly ForegroundTrackerService _foregroundTracker;
    private AppSettings _settings;

    private IntPtr _listenerHwnd;
    private bool _isListening;
    private volatile bool _isWritingSelf;
    private uint _lastSelfWriteSeq;
    private long _lastSelfWriteTick;

    public bool IsAutoCaptureEnabled
    {
        get => _settings.AutoCaptureClipboard;
        set
        {
            if (_settings.AutoCaptureClipboard != value)
            {
                _settings.AutoCaptureClipboard = value;
                _repository.SaveSettings(_settings);
                AutoCaptureChanged?.Invoke(this, value);
            }
        }
    }

    public event EventHandler<ClipItem>? ItemCaptured;
    public event EventHandler<bool>? AutoCaptureChanged;

    public ClipboardCoordinatorService(
        SqliteClipRepository repository,
        ForegroundTrackerService foregroundTracker,
        AppSettings settings)
    {
        _repository = repository;
        _foregroundTracker = foregroundTracker;
        _settings = settings;
    }

    public void UpdateSettings(AppSettings settings)
    {
        _settings = settings;
        AutoCaptureChanged?.Invoke(this, _settings.AutoCaptureClipboard);
    }

    public void Start(IntPtr hwnd)
    {
        if (_isListening) return;
        _listenerHwnd = hwnd;
        if (Win32Clipboard.AddClipboardFormatListener(hwnd))
        {
            _isListening = true;
        }
    }

    public void Stop()
    {
        if (!_isListening || _listenerHwnd == IntPtr.Zero) return;
        Win32Clipboard.RemoveClipboardFormatListener(_listenerHwnd);
        _isListening = false;
    }

    public void OnClipboardUpdateMessage()
    {
        // Manual-first by default: never auto-insert unless user explicitly enabled AutoCaptureClipboard
        if (!_settings.AutoCaptureClipboard || _isWritingSelf)
            return;

        uint seq = Win32Clipboard.GetClipboardSequenceNumber();
        long nowTick = Environment.TickCount64;
        if (seq == _lastSelfWriteSeq && (nowTick - _lastSelfWriteTick) < 1200)
            return;

        var appProfile = ResolveOriginApp();
        if (_settings.IsProcessIgnored(appProfile.AppKey))
            return;

        CaptureAndPersist(appProfile.AppKey, _settings.ResolveProfileKey(appProfile.AppKey), appProfile, PinScope.None, respectPrivacyMarker: true);
    }

    /// <summary>
    /// Explicitly captures the current Windows clipboard (any format: text, code, image, files, rich text, custom binary)
    /// into the specified application or global scope.
    /// </summary>
    public ClipItem? CaptureCurrentClipboardManually(
        string targetAppKey,
        string targetProfileKey,
        PinScope pinScope = PinScope.None)
    {
        var appKey = string.IsNullOrWhiteSpace(targetAppKey) ? AppProfile.GlobalKey : targetAppKey.ToLowerInvariant();
        var profileKey = string.IsNullOrWhiteSpace(targetProfileKey) ? appKey : targetProfileKey.ToLowerInvariant();
        var appProfile = _foregroundTracker.CurrentApp is not null &&
                         string.Equals(_foregroundTracker.CurrentApp.AppKey, appKey, StringComparison.OrdinalIgnoreCase)
            ? _foregroundTracker.CurrentApp
            : null;

        return CaptureAndPersist(appKey, profileKey, appProfile, pinScope, respectPrivacyMarker: false);
    }

    private ClipItem? CaptureAndPersist(
        string appKey,
        string profileKey,
        AppProfile? knownAppProfile,
        PinScope pinScope,
        bool respectPrivacyMarker)
    {
        long maxBytes = _settings.MaxItemSizeMb > 0
            ? (long)_settings.MaxItemSizeMb * 1024L * 1024L
            : 0;

        var captureResult = Win32Clipboard.CaptureCurrentClipboard(_listenerHwnd, maxBytes);
        if (captureResult is null || captureResult.Formats.Count == 0)
            return null;

        if (respectPrivacyMarker && captureResult.ExcludedByPrivacyMarker)
            return null;

        if (knownAppProfile is not null && !string.Equals(knownAppProfile.AppKey, AppProfile.GlobalKey, StringComparison.OrdinalIgnoreCase))
        {
            knownAppProfile.ProfileKey = profileKey;
            _repository.UpsertApp(knownAppProfile);
        }

        var item = ClipboardCaptureProcessor.BuildClipItem(
            captureResult.Formats,
            appKey,
            profileKey,
            captureResult.TruncatedOversized);

        if (item is null)
            return null;

        item.PinScope = pinScope;

        _repository.SaveCapturedItem(
            item,
            captureResult.Formats,
            _settings.MaxHistoryPerApp,
            _settings.MaxGlobalHistory);

        ItemCaptured?.Invoke(this, item);
        return item;
    }

    public bool WriteItemToClipboard(long itemId, bool plainTextOnly = false)
    {
        var item = _repository.GetItemById(itemId);
        if (item is null) return false;

        List<ClipFormatData> formats;
        if (plainTextOnly && !string.IsNullOrEmpty(item.PlainText))
        {
            formats = new List<ClipFormatData>
            {
                new()
                {
                    FormatId = Win32Clipboard.CF_UNICODETEXT,
                    FormatName = "CF_UNICODETEXT",
                    IsCustom = false,
                    RawData = ClipContentHelper.EncodeUnicodeClipboardBytes(item.PlainText)
                }
            };
        }
        else
        {
            formats = _repository.GetFormatsForItem(itemId);
        }

        if (formats.Count == 0)
            return false;

        _isWritingSelf = true;
        try
        {
            bool ok = Win32Clipboard.WriteFormatsToClipboard(_listenerHwnd, formats);
            if (ok)
            {
                _lastSelfWriteSeq = Win32Clipboard.GetClipboardSequenceNumber();
                _lastSelfWriteTick = Environment.TickCount64;
                _repository.IncrementUseCount(itemId);
            }
            return ok;
        }
        finally
        {
            _isWritingSelf = false;
        }
    }

    private AppProfile ResolveOriginApp()
    {
        int ownPid = Environment.ProcessId;

        IntPtr fgHwnd = Win32WindowHook.GetForegroundWindow();
        if (fgHwnd != IntPtr.Zero && !Win32WindowHook.IsIgnoredSystemShellWindow(fgHwnd))
        {
            var fgApp = Win32WindowHook.ResolveAppFromWindow(fgHwnd, ownPid);
            if (fgApp is not null)
                return fgApp;
        }

        IntPtr ownerHwnd = Win32Clipboard.GetClipboardOwner();
        if (ownerHwnd != IntPtr.Zero)
        {
            var ownerApp = Win32WindowHook.ResolveAppFromWindow(ownerHwnd, ownPid);
            if (ownerApp is not null)
                return ownerApp;
        }

        if (_foregroundTracker.CurrentApp is not null)
            return _foregroundTracker.CurrentApp;

        return new AppProfile
        {
            AppKey = AppProfile.GlobalKey,
            DisplayName = "全局通用",
            ProfileKey = AppProfile.GlobalKey
        };
    }
}
