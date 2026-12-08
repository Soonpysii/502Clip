using AgyClip.Models;
using AgyClip.Native;

namespace AgyClip.Services;

public sealed class ClipboardCoordinatorService
{
    private readonly IClipLibraryService _library;
    private readonly ForegroundTrackerService _foregroundTracker;
    private readonly IAppSettingsStore _settingsStore;

    private IntPtr _listenerHwnd;
    private bool _isListening;
    private volatile bool _isWritingSelf;
    private uint _lastSelfWriteSeq;
    private long _lastSelfWriteTick;

    public bool IsAutoCaptureEnabled
    {
        get => _settingsStore.Current.AutoCaptureClipboard;
        set
        {
            if (_settingsStore.Current.AutoCaptureClipboard != value)
            {
                _settingsStore.Update(s => s.AutoCaptureClipboard = value);
                AutoCaptureChanged?.Invoke(this, value);
            }
        }
    }

    public event EventHandler<ClipItem>? ItemCaptured;
    public event EventHandler<bool>? AutoCaptureChanged;

    public ClipboardCoordinatorService(
        IClipLibraryService library,
        ForegroundTrackerService foregroundTracker,
        IAppSettingsStore settingsStore)
    {
        _library = library;
        _foregroundTracker = foregroundTracker;
        _settingsStore = settingsStore;
        _settingsStore.SettingsChanged += (_, s) => AutoCaptureChanged?.Invoke(this, s.AutoCaptureClipboard);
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
        var settings = _settingsStore.Current;
        if (!settings.AutoCaptureClipboard || _isWritingSelf)
            return;

        uint seq = Win32Clipboard.GetClipboardSequenceNumber();
        long nowTick = Net48Compat.TickCount64;
        if (seq == _lastSelfWriteSeq && (nowTick - _lastSelfWriteTick) < 1200)
            return;

        var appProfile = ResolveOriginApp();
        if (settings.IsProcessIgnored(appProfile.AppKey))
            return;

        CaptureAndPersist(
            appProfile.AppKey,
            settings.ResolveProfileKey(appProfile.AppKey),
            appProfile,
            PinScope.None,
            respectPrivacyMarker: true);
    }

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

    public bool ReplaceItemWithCurrentClipboard(long itemId)
    {
        var existing = _library.GetItemById(itemId);
        if (existing is null)
            return false;

        var settings = _settingsStore.Current;
        long maxBytes = settings.MaxItemSizeMb > 0
            ? (long)settings.MaxItemSizeMb * 1024L * 1024L
            : 0;

        var captureResult = Win32Clipboard.CaptureCurrentClipboard(_listenerHwnd, maxBytes);
        if (captureResult is null || captureResult.Formats.Count == 0)
            return false;

        var replacement = ClipboardCaptureProcessor.BuildClipItem(
            captureResult.Formats,
            existing.AppKey,
            existing.ProfileKey,
            captureResult.TruncatedOversized);

        if (replacement is null)
            return false;

        return _library.ReplaceItemContent(itemId, replacement, captureResult.Formats);
    }

    private ClipItem? CaptureAndPersist(
        string appKey,
        string profileKey,
        AppProfile? knownAppProfile,
        PinScope pinScope,
        bool respectPrivacyMarker)
    {
        var settings = _settingsStore.Current;
        long maxBytes = settings.MaxItemSizeMb > 0
            ? (long)settings.MaxItemSizeMb * 1024L * 1024L
            : 0;

        var captureResult = Win32Clipboard.CaptureCurrentClipboard(_listenerHwnd, maxBytes);
        if (captureResult is null || captureResult.Formats.Count == 0)
            return null;

        if (respectPrivacyMarker && captureResult.ExcludedByPrivacyMarker)
            return null;

        if (knownAppProfile is not null && !string.Equals(knownAppProfile.AppKey, AppProfile.GlobalKey, StringComparison.OrdinalIgnoreCase))
        {
            knownAppProfile.ProfileKey = profileKey;
            _library.UpsertApp(knownAppProfile);
        }

        var item = ClipboardCaptureProcessor.BuildClipItem(
            captureResult.Formats,
            appKey,
            profileKey,
            captureResult.TruncatedOversized);

        if (item is null)
            return null;

        item.PinScope = pinScope;
        _library.SaveCapturedItem(item, captureResult.Formats);

        ItemCaptured?.Invoke(this, item);
        return item;
    }

    public bool WriteImageToClipboard(byte[] pngBytes, byte[]? dibBytes)
    {
        var formats = BuildImageFormats(pngBytes, dibBytes);
        if (formats.Count == 0)
            return false;

        _isWritingSelf = true;
        try
        {
            bool ok = Win32Clipboard.WriteFormatsToClipboard(_listenerHwnd, formats);
            if (ok)
            {
                _lastSelfWriteSeq = Win32Clipboard.GetClipboardSequenceNumber();
                _lastSelfWriteTick = Net48Compat.TickCount64;
            }
            return ok;
        }
        finally
        {
            _isWritingSelf = false;
        }
    }

    public bool WritePlainTextToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        var formats = new List<ClipFormatData>
        {
            new()
            {
                FormatId = ClipboardFormatIds.UnicodeText,
                FormatName = ClipboardFormatIds.ResolveStandardName(ClipboardFormatIds.UnicodeText),
                IsCustom = false,
                RawData = ClipContentHelper.EncodeUnicodeClipboardBytes(text)
            }
        };

        _isWritingSelf = true;
        try
        {
            bool ok = Win32Clipboard.WriteFormatsToClipboard(_listenerHwnd, formats);
            if (ok)
            {
                _lastSelfWriteSeq = Win32Clipboard.GetClipboardSequenceNumber();
                _lastSelfWriteTick = Net48Compat.TickCount64;
            }
            return ok;
        }
        finally
        {
            _isWritingSelf = false;
        }
    }

    public ClipItem? SaveScreenshotToLibraryAndClipboard(
        byte[] pngBytes,
        byte[]? dibBytes,
        string targetAppKey,
        string targetProfileKey,
        PinScope pinScope = PinScope.None)
    {
        var formats = BuildImageFormats(pngBytes, dibBytes);
        if (formats.Count == 0)
            return null;

        WriteImageToClipboard(pngBytes, dibBytes);

        var appKey = string.IsNullOrWhiteSpace(targetAppKey) ? AppProfile.GlobalKey : targetAppKey.ToLowerInvariant();
        var profileKey = string.IsNullOrWhiteSpace(targetProfileKey) ? appKey : targetProfileKey.ToLowerInvariant();

        var item = ClipboardCaptureProcessor.BuildClipItem(formats, appKey, profileKey, truncatedOversized: false);
        if (item is null)
            return null;

        item.PinScope = pinScope;
        _library.SaveCapturedItem(item, formats);
        ItemCaptured?.Invoke(this, item);
        return item;
    }

    private static List<ClipFormatData> BuildImageFormats(byte[] pngBytes, byte[]? dibBytes)
    {
        var formats = new List<ClipFormatData>();
        if (pngBytes.Length > 0)
        {
            formats.Add(new ClipFormatData
            {
                FormatId = Win32Clipboard.RegisterClipboardFormat("PNG"),
                FormatName = "PNG",
                IsCustom = true,
                RawData = pngBytes
            });
        }
        if (dibBytes is { Length: > 0 })
        {
            formats.Add(new ClipFormatData
            {
                FormatId = ClipboardFormatIds.Dib,
                FormatName = ClipboardFormatIds.ResolveStandardName(ClipboardFormatIds.Dib),
                IsCustom = false,
                RawData = dibBytes
            });
        }
        return formats;
    }

    public async Task<(bool Succeeded, bool AutoPasted)> WriteAndOptionallyPasteAsync(
        long itemId,
        bool plainTextOnly,
        IntPtr ownHwnd)
    {
        bool ok = WriteItemToClipboard(itemId, plainTextOnly);
        if (!ok)
            return (false, false);

        if (_settingsStore.Current.AutoPasteOnClick)
        {
            await Win32InputSimulator.SendCtrlVAsync(ownHwnd, _foregroundTracker.LastForegroundHwnd).ConfigureAwait(false);
            return (true, true);
        }

        return (true, false);
    }

    public bool WriteItemToClipboard(long itemId, bool plainTextOnly = false)
    {
        var item = _library.GetItemById(itemId);
        if (item is null) return false;

        List<ClipFormatData> formats;
        if (plainTextOnly && !string.IsNullOrEmpty(item.PlainText))
        {
            formats = new List<ClipFormatData>
            {
                new()
                {
                    FormatId = ClipboardFormatIds.UnicodeText,
                    FormatName = ClipboardFormatIds.ResolveStandardName(ClipboardFormatIds.UnicodeText),
                    IsCustom = false,
                    RawData = ClipContentHelper.EncodeUnicodeClipboardBytes(item.PlainText)
                }
            };
        }
        else
        {
            formats = _library.GetFormatsForItem(itemId);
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
                _lastSelfWriteTick = Net48Compat.TickCount64;
                _library.IncrementUseCount(itemId);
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
        int ownPid = Net48Compat.CurrentProcessId;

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
