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
/// Deep controller orchestrating the zero-flash, ultra-low-latency screenshot workflow:
/// Exclude 502Clip via DWM -> single-copy BitBlt virtual screen capture ->
/// hardware-accelerated 4-strip overlay with cached colorful crosshair -> async non-blocking PNG/DIB auto-copy ->
/// instant 502Clip restore + delayed background working-set trim.
/// </summary>
public sealed class ScreenshotController
{
    private readonly Window _hostWindow;
    private readonly ClipboardCoordinatorService _clipboardCoordinator;
    private readonly MainViewModel _viewModel;
    private readonly Action<string> _showToast;
    private readonly Action _restoreHostWindow;

    public bool IsCapturing { get; private set; }

    public ScreenshotController(
        Window hostWindow,
        ClipboardCoordinatorService clipboardCoordinator,
        MainViewModel viewModel,
        Action<string> showToast,
        Action restoreHostWindow)
    {
        _hostWindow = hostWindow;
        _clipboardCoordinator = clipboardCoordinator;
        _viewModel = viewModel;
        _showToast = showToast;
        _restoreHostWindow = restoreHostWindow;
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
            Task<Win32ScreenCapture.CroppedImageData>? latestCropTask = null;
            Rectangle latestRegionPx = Rectangle.Empty;
            int latestAnnotationCount = -1;
            int latestGeneration = 0;

            async Task<bool> CommitSelectionToClipboardAsync(
                Rectangle regionPx,
                IReadOnlyList<ScreenshotAnnotation> annotations,
                double scaleX,
                double scaleY)
            {
                int gen = ++latestGeneration;
                var pixels = desktop.Pixels;
                int pw = desktop.PixelWidth;
                int ph = desktop.PixelHeight;
                int stride = desktop.Stride;
                var cropTask = Task.Run(() =>
                    Win32ScreenCapture.CropToPngAndDib(pixels, pw, ph, stride, regionPx, annotations, scaleX, scaleY));
                latestCropTask = cropTask;
                latestRegionPx = regionPx;
                latestAnnotationCount = annotations.Count;

                var cropped = await cropTask;
                if (gen != latestGeneration)
                    return false;

                return _clipboardCoordinator.WriteImageToClipboard(cropped.PngBytes, cropped.DibBytes);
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

            var overlay = new ScreenshotOverlayWindow(desktop, initialDpi, CommitSelectionToClipboardAsync, OnOverlayVisible);
            overlay.ShowDialog();

            if (overlay.ChosenAction == ScreenshotAction.Cancel ||
                overlay.SelectedRegionPx.Width <= 0 ||
                overlay.SelectedRegionPx.Height <= 0)
            {
                return;
            }

            var finalAnnotations = overlay.Annotations;
            Win32ScreenCapture.CroppedImageData finalCropped;
            if (latestCropTask is not null &&
                latestRegionPx == overlay.SelectedRegionPx &&
                latestAnnotationCount == finalAnnotations.Count)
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
                    Win32ScreenCapture.CropToPngAndDib(pixels, pw, ph, stride, region, finalAnnotations, sx, sy));
            }

            ExecuteAction(overlay.ChosenAction, finalCropped, overlay.CopiedToClipboard);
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

            // Reclaim screenshot LOH buffers asynchronously so closing overlay feels 0ms instant
            _ = Task.Delay(500).ContinueWith(
                _ => Win32MemoryHelper.TrimWorkingSet(compactLargeObjectHeap: true),
                TaskScheduler.Default);
        }
    }

    private void ExecuteAction(
        ScreenshotAction action,
        Win32ScreenCapture.CroppedImageData cropped,
        bool alreadyCopiedToClipboard)
    {
        switch (action)
        {
            case ScreenshotAction.CopyToClipboard:
                bool copied = alreadyCopiedToClipboard ||
                              _clipboardCoordinator.WriteImageToClipboard(cropped.PngBytes, cropped.DibBytes);
                _showToast(copied
                    ? AppLocalization.F("Str_ToastShotCopied", cropped.Width, cropped.Height)
                    : AppLocalization.T("Str_ToastShotCopyFailed"));
                break;

            case ScreenshotAction.SaveToLibraryAndCopy:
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
                break;

            case ScreenshotAction.SavePngFile:
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    Title = AppLocalization.T("Str_ShotSaveDialogTitle"),
                    Filter = "PNG (*.png)|*.png",
                    FileName = $"502clip-shot-{DateTime.Now:yyyyMMdd-HHmmss}.png"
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
}
