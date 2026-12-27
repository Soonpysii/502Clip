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
    private int _suspendAutoCaptureCount;
    private uint _lastSelfWriteSeq;
    private long _lastSelfWriteTick;
    private uint _lastRemoteWriteSeq;
    private long _lastRemoteWriteTick;

    private sealed class AutoCaptureSuspendScope(ClipboardCoordinatorService owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.Decrement(ref owner._suspendAutoCaptureCount);
        }
    }

    public IDisposable SuspendAutoCapture()
    {
        Interlocked.Increment(ref _suspendAutoCaptureCount);
        return new AutoCaptureSuspendScope(this);
    }

    public void MarkSelfWriteSequence()
    {
        _lastSelfWriteSeq = Win32Clipboard.GetClipboardSequenceNumber();
        _lastSelfWriteTick = Net48Compat.TickCount64;
    }

    public void MarkRemoteWriteSequence()
    {
        _lastRemoteWriteSeq = Win32Clipboard.GetClipboardSequenceNumber();
        _lastRemoteWriteTick = Net48Compat.TickCount64;
    }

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
    public event EventHandler? SystemClipboardChanged;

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
        if (Volatile.Read(ref _suspendAutoCaptureCount) > 0)
            return;

        uint seq = Win32Clipboard.GetClipboardSequenceNumber();
        long nowTick = Net48Compat.TickCount64;
        bool isRemoteEcho = seq == _lastRemoteWriteSeq && (nowTick - _lastRemoteWriteTick) < 1500;
        if (!isRemoteEcho)
            SystemClipboardChanged?.Invoke(this, EventArgs.Empty);

        var settings = _settingsStore.Current;
        if (!settings.AutoCaptureClipboard || _isWritingSelf)
            return;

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

    public List<ClipFormatData>? CaptureCurrentClipboardFormats()
    {
        var settings = _settingsStore.Current;
        long maxBytes = settings.MaxItemSizeMb > 0
            ? (long)settings.MaxItemSizeMb * 1024L * 1024L
            : 0;

        var captureResult = Win32Clipboard.CaptureCurrentClipboard(_listenerHwnd, maxBytes);
        return captureResult is { Formats.Count: > 0 } ? captureResult.Formats : null;
    }

    public ClipItem? SaveReceivedClipboardText(
        string text,
        string? title,
        string? note,
        string targetAppKey,
        string targetProfileKey)
    {
        if (string.IsNullOrEmpty(text))
            return null;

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

        return SaveReceivedClipboardFormats(formats, title, note, targetAppKey, targetProfileKey);
    }

    public ClipItem? SaveReceivedClipboardFormats(
        IReadOnlyList<AirDropClipboardFormatPayload>? remoteFormats,
        string? fallbackText,
        string? title,
        string? note,
        string targetAppKey,
        string targetProfileKey)
    {
        var formats = new List<ClipFormatData>();
        if (remoteFormats is { Count: > 0 })
        {
            foreach (var p in remoteFormats)
            {
                if (p is null || p.RawData is null || p.RawData.Length == 0) continue;
                if (!p.IsCustom && p.FormatId == ClipboardFormatIds.HDrop) continue;

                if (p.IsCustom)
                {
                    if (string.IsNullOrWhiteSpace(p.FormatName)) continue;
                    uint localId = Win32Clipboard.RegisterClipboardFormat(p.FormatName);
                    if (localId == 0) continue;
                    formats.Add(new ClipFormatData
                    {
                        FormatId = localId,
                        FormatName = p.FormatName,
                        IsCustom = true,
                        RawData = p.RawData
                    });
                }
                else
                {
                    formats.Add(new ClipFormatData
                    {
                        FormatId = p.FormatId,
                        FormatName = string.IsNullOrWhiteSpace(p.FormatName)
                            ? ClipboardFormatIds.ResolveStandardName(p.FormatId)
                            : p.FormatName,
                        IsCustom = false,
                        RawData = p.RawData
                    });
                }
            }
        }

        if (formats.Count == 0 && !string.IsNullOrEmpty(fallbackText))
        {
            formats.Add(new ClipFormatData
            {
                FormatId = ClipboardFormatIds.UnicodeText,
                FormatName = ClipboardFormatIds.ResolveStandardName(ClipboardFormatIds.UnicodeText),
                IsCustom = false,
                RawData = ClipContentHelper.EncodeUnicodeClipboardBytes(fallbackText!)
            });
        }

        return formats.Count == 0
            ? null
            : SaveReceivedClipboardFormats(formats, title, note, targetAppKey, targetProfileKey);
    }

    private ClipItem? SaveReceivedClipboardFormats(
        List<ClipFormatData> formats,
        string? title,
        string? note,
        string targetAppKey,
        string targetProfileKey)
    {
        _isWritingSelf = true;
        try
        {
            bool ok = Win32Clipboard.WriteFormatsToClipboard(_listenerHwnd, formats);
            if (ok)
            {
                _lastSelfWriteSeq = Win32Clipboard.GetClipboardSequenceNumber();
                _lastSelfWriteTick = Net48Compat.TickCount64;
            }
        }
        catch { }
        finally
        {
            _isWritingSelf = false;
        }

        var appKey = string.IsNullOrWhiteSpace(targetAppKey) ? AppProfile.GlobalKey : targetAppKey.ToLowerInvariant();
        var profileKey = string.IsNullOrWhiteSpace(targetProfileKey) ? appKey : targetProfileKey.ToLowerInvariant();

        var item = ClipboardCaptureProcessor.BuildClipItem(formats, appKey, profileKey, truncatedOversized: false);
        if (item is null)
            return null;

        if (!string.IsNullOrWhiteSpace(title))
            item.Title = title!.Trim();
        if (!string.IsNullOrWhiteSpace(note))
            item.Note = note!.Trim();

        _library.SaveCapturedItem(item, formats);
        ItemCaptured?.Invoke(this, item);
        return item;
    }

    public bool WriteImageToClipboard(byte[] pngBytes, byte[]? dibBytes)
    {
        var formats = BuildImageFormats(pngBytes, dibBytes);
        if (formats.Count == 0)
            return false;

        _isWritingSelf = true;
        bool ok;
        try
        {
            ok = Win32Clipboard.WriteFormatsToClipboard(_listenerHwnd, formats);
            if (ok)
            {
                _lastSelfWriteSeq = Win32Clipboard.GetClipboardSequenceNumber();
                _lastSelfWriteTick = Net48Compat.TickCount64;
            }
        }
        finally
        {
            _isWritingSelf = false;
        }
        if (ok) SystemClipboardChanged?.Invoke(this, EventArgs.Empty);
        return ok;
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
        bool ok;
        try
        {
            ok = Win32Clipboard.WriteFormatsToClipboard(_listenerHwnd, formats);
            if (ok)
            {
                _lastSelfWriteSeq = Win32Clipboard.GetClipboardSequenceNumber();
                _lastSelfWriteTick = Net48Compat.TickCount64;
            }
        }
        finally
        {
            _isWritingSelf = false;
        }
        if (ok) SystemClipboardChanged?.Invoke(this, EventArgs.Empty);
        return ok;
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
        bool ok;
        try
        {
            ok = Win32Clipboard.WriteFormatsToClipboard(_listenerHwnd, formats);
            if (ok)
            {
                _lastSelfWriteSeq = Win32Clipboard.GetClipboardSequenceNumber();
                _lastSelfWriteTick = Net48Compat.TickCount64;
                _library.IncrementUseCount(itemId);
            }
        }
        finally
        {
            _isWritingSelf = false;
        }
        if (ok) SystemClipboardChanged?.Invoke(this, EventArgs.Empty);
        return ok;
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
