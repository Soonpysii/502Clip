using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.ViewModels;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller orchestrating the zero-flash screenshot workflow, image frames, Big-Bang OCR,
/// explicit archiving to the LRU screenshot cache, and non-destructive re-editing.
/// </summary>
public sealed class ScreenshotController
{
    private readonly Window _hostWindow;
    private readonly IClipLibraryService _library;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ForegroundTrackerService _foregroundTracker;
    private readonly ClipboardCoordinatorService _clipboardCoordinator;
    private readonly IScreenshotCacheService _screenshotCache;
    private readonly MainViewModel _viewModel;
    private readonly Action<string> _showToast;
    private readonly Action _restoreHostWindow;
    private readonly Action<bool> _setDialogOpen;

    public bool IsCapturing { get; private set; }

    public ScreenshotController(
        Window hostWindow,
        IClipLibraryService library,
        IAppSettingsStore settingsStore,
        ForegroundTrackerService foregroundTracker,
        ClipboardCoordinatorService clipboardCoordinator,
        IScreenshotCacheService screenshotCache,
        MainViewModel viewModel,
        Action<string> showToast,
        Action restoreHostWindow,
        Action<bool> setDialogOpen)
    {
        _hostWindow = hostWindow;
        _library = library;
        _settingsStore = settingsStore;
        _foregroundTracker = foregroundTracker;
        _clipboardCoordinator = clipboardCoordinator;
        _screenshotCache = screenshotCache;
        _viewModel = viewModel;
        _showToast = showToast;
        _restoreHostWindow = restoreHostWindow;
        _setDialogOpen = setDialogOpen;
    }

    public async Task StartCaptureAsync()
    {
        if (IsCapturing) return;
        IsCapturing = true;

        var hostHwnd = new WindowInteropHelper(_hostWindow).Handle;
        bool wasVisible = _hostWindow.IsVisible;
        bool excludedViaDwm = false;

        try
        {
            var initialDpi = VisualTreeHelper.GetDpi(_hostWindow);
            var targetInfo = CaptureTargetWindowInfo(hostHwnd);

            if (wasVisible && hostHwnd != IntPtr.Zero)
            {
                excludedViaDwm = Win32ScreenCapture.TrySetExcludeFromCapture(hostHwnd, exclude: true);
                if (excludedViaDwm)
                {
                    Win32ScreenCapture.FlushDwmFrame();
                }
                else
                {
                    _hostWindow.Hide();
                    await Task.Delay(35);
                }
            }

            using var desktop = Win32ScreenCapture.CaptureVirtualDesktop();
            var snapTargets = Win32WindowElementDetector.CaptureVisibleTargets(desktop.VirtualBoundsPx, hostHwnd);
            Task<Win32ScreenCapture.CroppedImageData>? latestCropTask = null;
            Rectangle latestRegionPx = Rectangle.Empty;
            int latestAnnotationCount = -1;
            ScreenshotFrameOptions latestFrame = ScreenshotFrameOptions.None;
            int latestGeneration = 0;

            async Task<bool> CommitSelectionToClipboardAsync(
                Rectangle regionPx,
                IReadOnlyList<ScreenshotAnnotation> annotations,
                double scaleX,
                double scaleY,
                ScreenshotFrameOptions frame)
            {
                int gen = ++latestGeneration;
                var pixels = desktop.Pixels;
                int pw = desktop.PixelWidth;
                int ph = desktop.PixelHeight;
                int stride = desktop.Stride;
                var cropTask = Task.Run(() =>
                    Win32ScreenCapture.CropToPngAndDib(pixels, pw, ph, stride, regionPx, annotations, scaleX, scaleY, frame));
                latestCropTask = cropTask;
                latestRegionPx = regionPx;
                latestAnnotationCount = annotations.Count;
                latestFrame = frame;

                var cropped = await cropTask;
                if (gen != latestGeneration)
                    return false;

                return _clipboardCoordinator.WriteImageToClipboard(cropped.PngBytes, cropped.DibBytes);
            }

            Task<OcrRecognitionResult> RecognizeRegionAsync(Rectangle regionPx, double scaleX, double scaleY)
            {
                var pixels = desktop.Pixels;
                int pw = desktop.PixelWidth;
                int ph = desktop.PixelHeight;
                int stride = desktop.Stride;
                return Task.Run(() =>
                {
                    var slice = Win32ScreenCapture.SliceRegionBgra(pixels, pw, ph, stride, regionPx, out int sw, out int sh, out int ss);
                    return WindowsOcrService.RecognizeBgraAsync(slice, sw, sh, ss, scaleX, scaleY);
                });
            }

            void OnOverlayVisible()
            {
                if (wasVisible && _hostWindow.IsVisible)
                    _hostWindow.Hide();

                if (excludedViaDwm && hostHwnd != IntPtr.Zero)
                {
                    Win32ScreenCapture.TrySetExcludeFromCapture(hostHwnd, exclude: false);
                    excludedViaDwm = false;
                }
            }

            var overlay = new ScreenshotOverlayWindow(
                desktop,
                initialDpi,
                CommitSelectionToClipboardAsync,
                OnOverlayVisible,
                RecognizeRegionAsync,
                CopyOcrText,
                SaveOcrTextToLibrary,
                snapTargets);
            overlay.ShowDialog();

            if (overlay.ChosenAction == ScreenshotAction.Cancel ||
                overlay.SelectedRegionPx.Width <= 0 ||
                overlay.SelectedRegionPx.Height <= 0)
            {
                return;
            }

            var finalAnnotations = overlay.Annotations;
            var finalFrame = overlay.ActiveFrame;
            Win32ScreenCapture.CroppedImageData finalCropped;
            if (latestCropTask is not null &&
                latestRegionPx == overlay.SelectedRegionPx &&
                latestAnnotationCount == finalAnnotations.Count &&
                latestFrame == finalFrame)
            {
                finalCropped = await latestCropTask;
            }
            else
            {
                var pixels = desktop.Pixels;
                int pw = desktop.PixelWidth;
                int ph = desktop.PixelHeight;
                int stride = desktop.Stride;
                var region = overlay.SelectedRegionPx;
                double sx = overlay.CaptureScaleX;
                double sy = overlay.CaptureScaleY;
                finalCropped = await Task.Run(() =>
                    Win32ScreenCapture.CropToPngAndDib(pixels, pw, ph, stride, region, finalAnnotations, sx, sy, finalFrame));
            }

            ExecuteAction(
                overlay.ChosenAction,
                finalCropped,
                overlay.CopiedToClipboard,
                desktop,
                overlay.SelectedRegionPx,
                overlay.CaptureScaleX,
                overlay.CaptureScaleY,
                targetInfo,
                finalAnnotations,
                finalFrame);
        }
        catch (Exception ex)
        {
            AppLogger.LogError("ScreenshotController.StartCaptureAsync", ex);
            _showToast(AppLocalization.T("Str_ToastShotFailed"));
        }
        finally
        {
            if (excludedViaDwm && hostHwnd != IntPtr.Zero)
                Win32ScreenCapture.TrySetExcludeFromCapture(hostHwnd, exclude: false);

            IsCapturing = false;
            _restoreHostWindow();

            _ = Task.Delay(500).ContinueWith(
                _ => Win32MemoryHelper.TrimWorkingSet(compactLargeObjectHeap: true),
                TaskScheduler.Default);
        }
    }

    public void OpenCachedScreenshotForEdit(ScreenshotCacheItemViewModel item)
    {
        var entry = _screenshotCache.GetEntry(item.Id);
        if (entry is null) return;

        var rawPng = _screenshotCache.ReadRawPngBytes(entry.Id);
        if (rawPng is null || rawPng.Length == 0) return;

        _setDialogOpen(true);
        try
        {
            var editor = new ScreenshotEditorWindow(
                entry,
                rawPng,
                onSaveCache: (rendered, annotations, frame) =>
                {
                    var thumb = Win32ScreenCapture.CreateThumbnailPng(rendered.PngBytes, maxWidth: 360);
                    _screenshotCache.UpdateEdits(entry.Id, thumb, annotations, frame, _settingsStore.Current.ScreenshotCacheMaxMb);
                    _clipboardCoordinator.WriteImageToClipboard(rendered.PngBytes, rendered.DibBytes);
                    _viewModel.RefreshScreenshotCache();
                    _showToast(AppLocalization.T("Str_ToastShotCacheUpdated"));
                },
                onCopyImage: rendered =>
                {
                    bool ok = _clipboardCoordinator.WriteImageToClipboard(rendered.PngBytes, rendered.DibBytes);
                    if (ok) _showToast(AppLocalization.F("Str_ToastShotCopied", rendered.Width, rendered.Height));
                    return ok;
                },
                onSaveToClip: rendered => SaveCroppedToClipboardLibrary(rendered),
                onCopyOcrText: CopyOcrText,
                onSaveOcrText: SaveOcrTextToLibrary);

            editor.ShowDialog();
        }
        catch (Exception ex)
        {
            AppLogger.LogError("ScreenshotController.OpenCachedScreenshotForEdit", ex);
            _showToast(AppLocalization.T("Str_ToastShotFailed"));
        }
        finally
        {
            _setDialogOpen(false);
        }
    }

    public void CopyCachedScreenshot(ScreenshotCacheItemViewModel item)
    {
        var entry = _screenshotCache.GetEntry(item.Id);
        var rawPng = entry is not null ? _screenshotCache.ReadRawPngBytes(entry.Id) : null;
        if (entry is null || rawPng is null) return;

        var decoded = Win32ScreenCapture.DecodePngToBgra(rawPng);
        var rendered = Win32ScreenCapture.CropToPngAndDib(
            decoded.BgraPixels,
            decoded.Width,
            decoded.Height,
            decoded.Stride,
            new Rectangle(0, 0, decoded.Width, decoded.Height),
            entry.Annotations,
            entry.ScaleX,
            entry.ScaleY,
            entry.Frame);

        bool copied = _clipboardCoordinator.WriteImageToClipboard(rendered.PngBytes, rendered.DibBytes);
        _showToast(copied
            ? AppLocalization.F("Str_ToastShotCopied", rendered.Width, rendered.Height)
            : AppLocalization.T("Str_ToastShotCopyFailed"));
    }

    public void DeleteCachedScreenshot(ScreenshotCacheItemViewModel item)
    {
        if (_screenshotCache.Delete(item.Id))
            _viewModel.RefreshScreenshotCache();
    }

    public void ClearScreenshotCache()
    {
        if (_screenshotCache.GetStats().EntryCount == 0) return;
        _setDialogOpen(true);
        try
        {
            var confirm = System.Windows.MessageBox.Show(
                AppLocalization.T("Str_ShotCacheClearConfirm"),
                "502Clip",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm == MessageBoxResult.Yes)
            {
                _screenshotCache.ClearAll();
                _viewModel.RefreshScreenshotCache();
                _showToast(AppLocalization.T("Str_ToastShotCacheCleared"));
            }
        }
        finally
        {
            _setDialogOpen(false);
        }
    }

    private void ExecuteAction(
        ScreenshotAction action,
        Win32ScreenCapture.CroppedImageData cropped,
        bool alreadyCopiedToClipboard,
        Win32ScreenCapture.CapturedDesktop desktop,
        Rectangle regionPx,
        double scaleX,
        double scaleY,
        ScreenshotTargetInfo targetInfo,
        IReadOnlyList<ScreenshotAnnotation> annotations,
        ScreenshotFrameOptions frame)
    {
        switch (action)
        {
            case ScreenshotAction.CopyToClipboard:
                // Close / Esc / right-click intentionally does NOT archive to screenshot cache
                bool copied = alreadyCopiedToClipboard ||
                              _clipboardCoordinator.WriteImageToClipboard(cropped.PngBytes, cropped.DibBytes);
                _showToast(copied
                    ? AppLocalization.F("Str_ToastShotCopied", cropped.Width, cropped.Height)
                    : AppLocalization.T("Str_ToastShotCopyFailed"));
                break;

            case ScreenshotAction.ArchiveToScreenshotCache:
                if (!alreadyCopiedToClipboard)
                    _clipboardCoordinator.WriteImageToClipboard(cropped.PngBytes, cropped.DibBytes);

                if (!_settingsStore.Current.EnableScreenshotCache)
                {
                    _showToast(AppLocalization.T("Str_ToastShotCacheDisabled"));
                    break;
                }

                var rawSlice = Win32ScreenCapture.SliceRegionBgra(
                    desktop.Pixels, desktop.PixelWidth, desktop.PixelHeight, desktop.Stride,
                    regionPx, out int rw, out int rh, out int rs);
                var rawPng = Win32ScreenCapture.EncodeBgraToPng(rawSlice, rw, rh, rs);
                var thumbPng = Win32ScreenCapture.CreateThumbnailPng(cropped.PngBytes, maxWidth: 360);

                _screenshotCache.SaveNew(
                    rawPng,
                    thumbPng,
                    rw,
                    rh,
                    scaleX,
                    scaleY,
                    targetInfo,
                    annotations,
                    frame,
                    _settingsStore.Current.ScreenshotCacheMaxMb);

                _viewModel.RefreshScreenshotCache();
                _showToast(AppLocalization.T("Str_ToastShotArchived"));
                break;

            case ScreenshotAction.SaveToLibraryAndCopy:
                SaveCroppedToClipboardLibrary(cropped);
                break;

            case ScreenshotAction.SavePngFile:
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    Title = AppLocalization.T("Str_ShotSaveDialogTitle"),
                    Filter = "PNG (*.png)|*.png",
                    FileName = ScreenshotCacheService.BuildSuggestedFileName(targetInfo.AppName)
                };
                if (dialog.ShowDialog() == true)
                {
                    File.WriteAllBytes(dialog.FileName, cropped.PngBytes);
                    _showToast(AppLocalization.T("Str_ToastShotSavedPng"));
                }
                else if (alreadyCopiedToClipboard)
                {
                    _showToast(AppLocalization.F("Str_ToastShotCopied", cropped.Width, cropped.Height));
                }
                break;
        }
    }

    private void SaveCroppedToClipboardLibrary(Win32ScreenCapture.CroppedImageData cropped)
    {
        bool toGlobal = _viewModel.ScopeMode == ViewScopeMode.GlobalSnippets;
        var appKey = toGlobal ? AppProfile.GlobalKey : _viewModel.ActiveAppKey;
        var profileKey = toGlobal ? AppProfile.GlobalKey : _viewModel.ActiveProfileKey;
        var pinScope = toGlobal ? PinScope.GlobalPinned : PinScope.None;

        var saved = _clipboardCoordinator.SaveScreenshotToLibraryAndClipboard(
            cropped.PngBytes,
            cropped.DibBytes,
            appKey,
            profileKey,
            pinScope);

        if (saved is not null)
        {
            _viewModel.RefreshApps();
            _viewModel.RefreshItems();
            _showToast(toGlobal
                ? AppLocalization.T("Str_ToastShotSavedGlobal")
                : AppLocalization.F("Str_ToastShotSavedApp", _viewModel.ActiveAppDisplayName));
        }
        else
        {
            _showToast(AppLocalization.F("Str_ToastShotCopied", cropped.Width, cropped.Height));
        }
    }

    private void CopyOcrText(string text)
    {
        if (_clipboardCoordinator.WritePlainTextToClipboard(text))
            _showToast(AppLocalization.T("Str_ToastOcrCopied"));
    }

    private void SaveOcrTextToLibrary(string text)
    {
        bool toGlobal = _viewModel.ScopeMode == ViewScopeMode.GlobalSnippets;
        var appKey = toGlobal ? AppProfile.GlobalKey : _viewModel.ActiveAppKey;
        var profileKey = toGlobal ? AppProfile.GlobalKey : _viewModel.ActiveProfileKey;
        var pinScope = toGlobal ? PinScope.GlobalPinned : PinScope.None;

        _library.CreateManualSnippet(text, title: null, note: "OCR", appKey, profileKey, pinScope);
        _clipboardCoordinator.WritePlainTextToClipboard(text);
        _viewModel.RefreshApps();
        _viewModel.RefreshItems();
        _showToast(toGlobal
            ? AppLocalization.T("Str_ToastOcrSavedGlobal")
            : AppLocalization.F("Str_ToastOcrSavedApp", _viewModel.ActiveAppDisplayName));
    }

    private ScreenshotTargetInfo CaptureTargetWindowInfo(IntPtr hostHwnd)
    {
        var fg = Win32WindowHook.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == hostHwnd || Win32WindowHook.IsIgnoredSystemShellWindow(fg))
            fg = _foregroundTracker.LastForegroundHwnd;

        if (fg != IntPtr.Zero && fg != hostHwnd)
        {
            var profile = Win32WindowHook.ResolveAppFromWindow(fg, Net48Compat.CurrentProcessId);
            var topmost = new Win32TopmostWindow();
            var title = topmost.GetWindowTitle(fg);
            if (profile is not null)
            {
                return new ScreenshotTargetInfo
                {
                    AppKey = profile.AppKey,
                    AppName = profile.DisplayName,
                    WindowTitle = title
                };
            }
        }

        if (_foregroundTracker.CurrentApp is { } cur)
        {
            return new ScreenshotTargetInfo
            {
                AppKey = cur.AppKey,
                AppName = cur.DisplayName,
                WindowTitle = string.Empty
            };
        }

        return new ScreenshotTargetInfo
        {
            AppKey = "desktop",
            AppName = AppLocalization.T("Str_ShotCacheDesktopTarget"),
            WindowTitle = string.Empty
        };
    }
}
