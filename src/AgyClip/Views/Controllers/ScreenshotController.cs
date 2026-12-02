using System.Drawing;
using System.IO;
using System.Windows;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.ViewModels;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Deep controller orchestrating the full screenshot workflow:
/// Hide 502Clip -> settle desktop compositor -> freeze virtual screen -> interactive resizable crop
/// (default auto-copy to clipboard on selection/resize) -> optional Save to 502Clip / Save PNG -> restore 502Clip.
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

        bool wasVisible = _hostWindow.IsVisible;
        try
        {
            if (wasVisible)
                _hostWindow.Hide();

            // Wait briefly so DWM removes 502Clip from the screen framebuffer before capturing
            await Task.Delay(150);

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

            var overlay = new ScreenshotOverlayWindow(desktop, CommitSelectionToClipboard);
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
