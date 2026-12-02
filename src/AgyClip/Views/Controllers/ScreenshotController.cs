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
/// Deep controller orchestrating the zero-flash screenshot workflow:
/// Exclude 502Clip via DWM (instant, no crash-like vanish pause) -> capture virtual screen ->
/// present pixel-identical overlay with smooth veil fade + colorful crosshair -> auto-copy selection ->
/// restore 502Clip with smooth entrance animation.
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
                // Prefer DWM capture exclusion: zero 150ms blank void, zero "app crashed" feel!
                excludedViaDwm = Win32ScreenCapture.TrySetExcludeFromCapture(hostHwnd, exclude: true);
                if (excludedViaDwm)
                {
                    Win32ScreenCapture.FlushDwmFrame();
                }
                else
                {
                    _hostWindow.Hide();
                    await Task.Delay(45);
                }
            }

            using var desktop = Win32ScreenCapture.CaptureVirtualDesktop();
            Win32ScreenCapture.CroppedImageData? latestCropped = null;
            Rectangle latestRegionPx = Rectangle.Empty;

            bool CommitSelectionToClipboard(Rectangle regionPx)
            {
                var cropped = Win32ScreenCapture.CropToPngAndDib(desktop.Bitmap, regionPx);
                latestCropped = cropped;
                latestRegionPx = regionPx;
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

            var overlay = new ScreenshotOverlayWindow(desktop, initialDpi, CommitSelectionToClipboard, OnOverlayVisible);
            overlay.ShowDialog();

            if (overlay.ChosenAction == ScreenshotAction.Cancel ||
                overlay.SelectedRegionPx.Width <= 0 ||
                overlay.SelectedRegionPx.Height <= 0)
            {
                return;
            }

            var finalCropped = latestCropped.HasValue && latestRegionPx == overlay.SelectedRegionPx
                ? latestCropped.Value
                : Win32ScreenCapture.CropToPngAndDib(desktop.Bitmap, overlay.SelectedRegionPx);

            ExecuteAction(overlay.ChosenAction, finalCropped, overlay.CopiedToClipboard);
        }
        catch (Exception ex)
        {
            AppLogger.LogError("ScreenshotController.StartCaptureAsync", ex);
            _showToast("截图失败，请重试");
        }
        finally
        {
            if (excludedViaDwm && hostHwnd != IntPtr.Zero)
                Win32ScreenCapture.TrySetExcludeFromCapture(hostHwnd, exclude: false);

            IsCapturing = false;
            _restoreHostWindow();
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
                    ? $"截图已复制到剪贴板 ({cropped.Width}×{cropped.Height}) ✓"
                    : "写入剪贴板失败，请重试");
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
                        ? "截图已复制并存入全局通用 ✓"
                        : $"截图已复制并存入「{_viewModel.ActiveAppDisplayName}」✓");
                }
                else
                {
                    _showToast("截图已复制到剪贴板 ✓");
                }
                break;

            case ScreenshotAction.SavePngFile:
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "保存截图为 PNG",
                    Filter = "PNG 图片 (*.png)|*.png",
                    FileName = $"502clip-shot-{DateTime.Now:yyyyMMdd-HHmmss}.png"
                };
                if (dialog.ShowDialog() == true)
                {
                    File.WriteAllBytes(dialog.FileName, cropped.PngBytes);
                    _showToast("截图已保存为 PNG（并已复制）✓");
                }
                else if (alreadyCopiedToClipboard)
                {
                    _showToast($"截图已复制到剪贴板 ({cropped.Width}×{cropped.Height}) ✓");
                }
                break;
        }
    }
}
