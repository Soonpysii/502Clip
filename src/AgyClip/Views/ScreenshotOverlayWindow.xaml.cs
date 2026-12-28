using System.Drawing;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;
using AgyClip.Views.Controllers;
using Cursor = System.Windows.Input.Cursor;
using Cursors = System.Windows.Input.Cursors;
using MediaColor = System.Windows.Media.Color;
using RadioButton = System.Windows.Controls.RadioButton;

namespace AgyClip.Views;

public partial class ScreenshotOverlayWindow : Window
{
    private const double HandleHalfSize = 4.5;
    private const int MagnifierGridSize = 21;
    private const int MagnifierHalf = MagnifierGridSize / 2;

    private readonly Win32ScreenCapture.CapturedDesktop _desktop;
    private readonly Rectangle _virtualBoundsPx;
    private readonly List<RemoteDisplayInfo> _displaysPx;
    private readonly Win32WindowElementDetector.WindowSnapSession? _snapSession;
    private readonly IReadOnlyList<Win32WindowElementDetector.SnapTarget> _snapTargets;
    private readonly WriteableBitmap _magnifierBitmap;
    private readonly byte[] _magnifierBuffer = new byte[MagnifierGridSize * MagnifierGridSize * 4];
    private readonly Func<Rectangle, IReadOnlyList<ScreenshotAnnotation>, double, double, ScreenshotFrameOptions, Task<bool>>? _onSelectionCommittedAsync;
    private readonly Func<Rectangle, double, double, Task<OcrRecognitionResult>>? _onOcrRequestedAsync;
    private readonly Action<string>? _onOcrCopyText;
    private readonly Action<string>? _onOcrSaveTextToLibrary;
    private readonly Action? _onOverlayVisible;
    private readonly Border[] _handles;
    private readonly ToggleButton[] _toolButtons;
    private readonly Cursor _crosshairCursor;
    private readonly SolidColorBrush _swatchBrush = new(MediaColor.FromRgb(255, 255, 255));
    private readonly ScreenshotAnnotationCanvasController _annotationController;
    private readonly ScreenshotOcrOverlayController _ocrController;

    private SelectionDragMode _dragMode = SelectionDragMode.None;
    private SelectionBounds _dragOrigin;
    private System.Windows.Point _startDip;
    private SelectionBounds _selection;
    private SelectionBounds? _hoveredSnapBounds;
    private SelectionBounds? _pendingSnapBounds;
    private IReadOnlyList<Rectangle> _currentSnapHierarchy = Array.Empty<Rectangle>();
    private int _snapHierarchyIndex;
    private (int CellX, int CellY) _lastSnapCell = (int.MinValue, int.MinValue);
    private double _lastSnapScaleX = 1.0;
    private double _lastSnapScaleY = 1.0;
    private string _lastSampledHex = "#000000";
    private bool _hasSelection;
    private int _commitGeneration;
    private int _ocrGeneration;
    private Cursor? _lastAppliedCursor;
    private HwndSource? _hwndSource;
    private ScreenshotFrameStyle _preferredFrameStyle = ScreenshotFrameStyle.Minimal;
    private uint _frameBorderArgb = 0xFFD1D1D6;
    private ScreenshotFrameOptions _activeFrame = ScreenshotFrameOptions.None;

    public ScreenshotAction ChosenAction { get; private set; } = ScreenshotAction.Cancel;
    public Rectangle SelectedRegionPx { get; private set; }
    public bool CopiedToClipboard { get; private set; }
    public double CaptureScaleX => ActualWidth > 0 ? _virtualBoundsPx.Width / ActualWidth : 1.0;
    public double CaptureScaleY => ActualHeight > 0 ? _virtualBoundsPx.Height / ActualHeight : 1.0;
    public IReadOnlyList<ScreenshotAnnotation> Annotations => _annotationController.SnapshotAnnotations();
    public ScreenshotFrameOptions ActiveFrame => _activeFrame;

    public ScreenshotOverlayWindow(
        Win32ScreenCapture.CapturedDesktop desktop,
        DpiScale initialDpi,
        Func<Rectangle, IReadOnlyList<ScreenshotAnnotation>, double, double, ScreenshotFrameOptions, Task<bool>>? onSelectionCommittedAsync = null,
        Action? onOverlayVisible = null,
        Func<Rectangle, double, double, Task<OcrRecognitionResult>>? onOcrRequestedAsync = null,
        Action<string>? onOcrCopyText = null,
        Action<string>? onOcrSaveTextToLibrary = null,
        Win32WindowElementDetector.WindowSnapSession? snapSession = null)
    {
        InitializeComponent();
        _desktop = desktop;
        _virtualBoundsPx = desktop.VirtualBoundsPx;
        _displaysPx = RemoteDisplayEnumerator.EnumerateDisplays();
        _snapSession = snapSession;
        _snapTargets = snapSession?.FlatTargets ?? Array.Empty<Win32WindowElementDetector.SnapTarget>();
        _magnifierBitmap = new WriteableBitmap(MagnifierGridSize, MagnifierGridSize, 96, 96, PixelFormats.Bgr32, null);
        MagnifierImage.Source = _magnifierBitmap;
        _onSelectionCommittedAsync = onSelectionCommittedAsync;
        _onOverlayVisible = onOverlayVisible;
        _onOcrRequestedAsync = onOcrRequestedAsync;
        _onOcrCopyText = onOcrCopyText;
        _onOcrSaveTextToLibrary = onOcrSaveTextToLibrary;
        DesktopImage.Source = desktop.FrozenSource;
        ColorSwatchDot.Background = _swatchBrush;
        _handles = [HandleNW, HandleN, HandleNE, HandleE, HandleSE, HandleS, HandleSW, HandleW];
        _toolButtons = [RectToolBtn, EllipseToolBtn, ArrowToolBtn, PenToolBtn, MosaicToolBtn, TextToolBtn, StepNumberToolBtn];
        _annotationController = new ScreenshotAnnotationCanvasController(AnnotationCanvas, desktop, OnAnnotationsChanged);
        _ocrController = new ScreenshotOcrOverlayController(OcrOverlayHost);
        _ocrController.SelectionChanged += (_, _) => SyncOcrToolbarState();
        _ocrController.QuickCopyRequested += (_, text) =>
        {
            _onOcrCopyText?.Invoke(text);
            ExitOcrMode();
            SizeBadgeText.Text = AppLocalization.T("Str_ToastOcrCopied");
        };
        _ocrController.QuickSaveToClipRequested += (_, text) =>
        {
            _onOcrSaveTextToLibrary?.Invoke(text);
            ExitOcrMode();
            SizeBadgeText.Text = AppLocalization.T("Str_ToastSnippetSaved");
        };

        _crosshairCursor = Win32CursorHelper.GetSharedColorfulCrosshairCursor() ?? Cursors.Cross;
        Cursor = _crosshairCursor;
        SetGridCursor(_crosshairCursor);

        double sx = initialDpi.DpiScaleX > 0 ? initialDpi.DpiScaleX : 1.0;
        double sy = initialDpi.DpiScaleY > 0 ? initialDpi.DpiScaleY : 1.0;
        Left = _virtualBoundsPx.Left / sx;
        Top = _virtualBoundsPx.Top / sy;
        Width = _virtualBoundsPx.Width / sx;
        Height = _virtualBoundsPx.Height / sy;
        SyncFullScreenGeometry(Width, Height);

        ActionToolbar.SizeChanged += (_, _) =>
        {
            if (_hasSelection && ActionToolbar.Visibility == Visibility.Visible)
                PositionActionToolbar(_selection);
        };

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        ContentRendered += OnContentRendered;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        PreviewMouseWheel += OnPreviewMouseWheel;
        Closed += OnClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProcHook);
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32WindowStyles.WM_SYSCOMMAND &&
            (wParam.ToInt64() & 0xFFF0) == Win32WindowStyles.SC_KEYMENU)
        {
            handled = true;
            return IntPtr.Zero;
        }

        if ((msg == Win32WindowStyles.WM_SYSKEYDOWN || msg == Win32WindowStyles.WM_SYSKEYUP) &&
            wParam.ToInt32() == Win32WindowStyles.VK_MENU)
        {
            handled = true;
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    private void SyncFullScreenGeometry(double w, double h)
    {
        HorizontalGuideLine.X2 = w;
        VerticalGuideLine.Y2 = h;
        ResetDimFullScreen(w, h);
    }

    private void ResetDimFullScreen(double w, double h)
    {
        Canvas.SetLeft(DimTop, 0);
        Canvas.SetTop(DimTop, 0);
        DimTop.Width = Math.Max(0, w);
        DimTop.Height = Math.Max(0, h);
        DimTop.Visibility = Visibility.Visible;

        DimBottom.Visibility = Visibility.Collapsed;
        DimLeft.Visibility = Visibility.Collapsed;
        DimRight.Visibility = Visibility.Collapsed;
    }

    private void UpdateDimStrips(SelectionBounds b)
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (b.Width < 1 || b.Height < 1)
        {
            ResetDimFullScreen(w, h);
            return;
        }

        double x1 = Net48Compat.Clamp(b.X, 0, w);
        double y1 = Net48Compat.Clamp(b.Y, 0, h);
        double x2 = Net48Compat.Clamp(b.Right, x1, w);
        double y2 = Net48Compat.Clamp(b.Bottom, y1, h);
        double selH = Math.Max(0, y2 - y1);

        Canvas.SetLeft(DimTop, 0);
        Canvas.SetTop(DimTop, 0);
        DimTop.Width = w;
        DimTop.Height = y1;
        DimTop.Visibility = y1 > 0 ? Visibility.Visible : Visibility.Collapsed;

        double bottomH = Math.Max(0, h - y2);
        Canvas.SetLeft(DimBottom, 0);
        Canvas.SetTop(DimBottom, y2);
        DimBottom.Width = w;
        DimBottom.Height = bottomH;
        DimBottom.Visibility = bottomH > 0 ? Visibility.Visible : Visibility.Collapsed;

        Canvas.SetLeft(DimLeft, 0);
        Canvas.SetTop(DimLeft, y1);
        DimLeft.Width = x1;
        DimLeft.Height = selH;
        DimLeft.Visibility = x1 > 0 && selH > 0 ? Visibility.Visible : Visibility.Collapsed;

        double rightW = Math.Max(0, w - x2);
        Canvas.SetLeft(DimRight, x2);
        Canvas.SetTop(DimRight, y1);
        DimRight.Width = rightW;
        DimRight.Height = selH;
        DimRight.Visibility = rightW > 0 && selH > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        Left = _virtualBoundsPx.Left / dpi.DpiScaleX;
        Top = _virtualBoundsPx.Top / dpi.DpiScaleY;
        Width = _virtualBoundsPx.Width / dpi.DpiScaleX;
        Height = _virtualBoundsPx.Height / dpi.DpiScaleY;
        SyncFullScreenGeometry(Width, Height);

        var primaryLeftDip = (0 - _virtualBoundsPx.Left) / dpi.DpiScaleX;
        var primaryTopDip = (0 - _virtualBoundsPx.Top) / dpi.DpiScaleY;
        var primaryWidthDip = SystemParameters.PrimaryScreenWidth;
        Canvas.SetLeft(InitialHintPill, Math.Max(20, primaryLeftDip + (primaryWidthDip - 360) / 2.0));
        Canvas.SetTop(InitialHintPill, Math.Max(24, primaryTopDip + 34));

        var hwnd = new WindowInteropHelper(this).Handle;
        Win32WindowStyles.ForceForegroundWindow(hwnd);
        Activate();
        Focus();
        Mouse.Synchronize();
    }

    private void OnContentRendered(object? sender, EventArgs e)
    {
        _onOverlayVisible?.Invoke();

        if (_dragMode == SelectionDragMode.None && Mouse.LeftButton != MouseButtonState.Pressed)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32WindowStyles.ForceForegroundWindow(hwnd);
            Activate();
            Mouse.Synchronize();
        }

        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        DimOverlayLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(110))
        {
            EasingFunction = ease
        });
        InitialHintPill.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = ease
        });
        HintPillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = ease
        });

        if (Win32WindowStyles.GetCursorPos(out var pt))
        {
            var local = PointFromScreen(new System.Windows.Point(pt.X, pt.Y));
            UpdateAimingGuides(local);
        }
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.System && (e.SystemKey == Key.LeftAlt || e.SystemKey == Key.RightAlt))
        {
            e.Handled = true;
            return;
        }

        if (_ocrController.IsActive)
        {
            if (e.Key == Key.Escape)
            {
                ExitOcrMode();
                e.Handled = true;
            }
            else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                var text = _ocrController.SelectedCount > 0 ? _ocrController.SelectedText : _ocrController.AllText;
                if (!string.IsNullOrEmpty(text))
                    _onOcrCopyText?.Invoke(text);
                e.Handled = true;
            }
            else if (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                _ocrController.SelectAll();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && !_annotationController.IsEditingText)
        {
            if (_annotationController.Undo())
                e.Handled = true;
            return;
        }

        if (_annotationController.IsEditingText)
            return;

        if (e.Key == Key.Escape)
        {
            Complete(_hasSelection ? ScreenshotAction.CopyToClipboard : ScreenshotAction.Cancel);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _hasSelection)
        {
            Complete(ScreenshotAction.CopyToClipboard);
            e.Handled = true;
        }
        else if (e.Key == Key.C && !_hasSelection && _dragMode == SelectionDragMode.None && Keyboard.Modifiers == ModifierKeys.None)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (Win32Clipboard.WriteUnicodeText(hwnd, _lastSampledHex))
                CursorInfoText.Text = "✓ " + _lastSampledHex;
            e.Handled = true;
        }
        else if (e.Key == Key.Tab && !_hasSelection && _dragMode == SelectionDragMode.None && _currentSnapHierarchy.Count > 1)
        {
            int dir = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift ? -1 : 1;
            StepSnapHierarchy(dir);
            e.Handled = true;
        }
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_ocrController.IsActive || _hasSelection || _dragMode != SelectionDragMode.None)
            return;
        if (_currentSnapHierarchy.Count <= 1)
            return;

        // Scroll up -> expand outward toward window / full screen; scroll down -> drill inward to tighter control
        StepSnapHierarchy(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    private void StepSnapHierarchy(int delta)
    {
        if (_currentSnapHierarchy.Count == 0) return;
        int count = _currentSnapHierarchy.Count;
        int next = (_snapHierarchyIndex + delta) % count;
        if (next < 0) next += count;
        _snapHierarchyIndex = next;
        ApplySnapRectVisual(_currentSnapHierarchy[_snapHierarchyIndex], _lastSnapScaleX, _lastSnapScaleY);
    }

    private void OnPreviewKeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.LeftAlt || e.Key == Key.RightAlt ||
            (e.Key == Key.System && (e.SystemKey == Key.LeftAlt || e.SystemKey == Key.RightAlt)))
        {
            e.Handled = true;
        }
    }

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ActionToolbar.IsVisible && ActionToolbar.IsMouseOver)
            return;

        if (_ocrController.IsActive)
        {
            if (OcrOverlayHost.IsMouseOver)
                return;
            ExitOcrMode();
            return;
        }

        var pt = e.GetPosition(OverlayCanvas);

        if (_hasSelection && _annotationController.ActiveTool != AnnotationTool.None)
        {
            if (_annotationController.TryBeginInteraction(pt))
            {
                if (_annotationController.IsDrawing)
                    RootGrid.CaptureMouse();
                e.Handled = true;
                return;
            }
        }

        if (_annotationController.IsEditingText)
            _annotationController.CommitPendingText();

        var hit = _hasSelection
            ? ScreenshotSelectionGeometry.HitTest(_selection, pt.X, pt.Y)
            : SelectionDragMode.NewSelection;

        if (e.ClickCount == 2 && hit == SelectionDragMode.MoveSelection && _annotationController.ActiveTool == AnnotationTool.None)
        {
            Complete(ScreenshotAction.CopyToClipboard);
            e.Handled = true;
            return;
        }

        if (!IsActive)
            Activate();

        BeginSelectionDrag(pt, hit);
    }

    private void BeginSelectionDrag(System.Windows.Point pt, SelectionDragMode mode)
    {
        _dragMode = mode;
        _startDip = pt;
        _dragOrigin = _selection;
        _commitGeneration++;

        if (_dragMode == SelectionDragMode.NewSelection)
        {
            _hasSelection = false;
            CopiedToClipboard = false;
            _pendingSnapBounds = _hoveredSnapBounds;
            _hoveredSnapBounds = null;
            _selection = new SelectionBounds(pt.X, pt.Y, 0, 0);
            _annotationController.Clear();
            SetActiveTool(AnnotationTool.None);
            SetFrameEnabled(false);
            UndoBtn.IsEnabled = false;
        }
        else
        {
            _pendingSnapBounds = null;
        }

        if (_dragMode == SelectionDragMode.MoveSelection)
            HideAimingGuides();

        InitialHintPill.Visibility = Visibility.Collapsed;
        ActionToolbar.Visibility = Visibility.Collapsed;
        UpdateSelectionVisuals(_selection, showCopiedSuffix: false, showHandles: _dragMode != SelectionDragMode.NewSelection);
        RootGrid.CaptureMouse();
    }

    private void RootGrid_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_ocrController.IsActive)
            return;

        var cur = e.GetPosition(OverlayCanvas);

        if (_annotationController.IsDrawing)
        {
            _annotationController.UpdateDrawing(cur);
            return;
        }

        // Self-heal swallowed initial MouseLeftButtonDown (e.g., popup menu, elevated app, or Alt-key focus transition)
        if (_dragMode == SelectionDragMode.None &&
            !_hasSelection &&
            _annotationController.ActiveTool == AnnotationTool.None &&
            e.LeftButton == MouseButtonState.Pressed &&
            !(ActionToolbar.IsVisible && ActionToolbar.IsMouseOver))
        {
            BeginSelectionDrag(cur, SelectionDragMode.NewSelection);
            return;
        }

        if (_dragMode != SelectionDragMode.None && e.LeftButton == MouseButtonState.Released)
        {
            FinishSelectionDrag(cur);
            return;
        }

        if (_dragMode == SelectionDragMode.None)
        {
            UpdateHoverCursor(cur);
            if (!_hasSelection)
                UpdateAimingGuides(cur);
            return;
        }

        double maxW = ActualWidth > 0 ? ActualWidth : Width;
        double maxH = ActualHeight > 0 ? ActualHeight : Height;
        _selection = ScreenshotSelectionGeometry.ApplyDrag(
            _dragMode,
            _dragOrigin,
            _startDip.X,
            _startDip.Y,
            cur.X,
            cur.Y,
            maxW,
            maxH);

        UpdateSelectionVisuals(_selection, showCopiedSuffix: false, showHandles: _dragMode != SelectionDragMode.NewSelection);
        if (_dragMode == SelectionDragMode.NewSelection || _dragMode != SelectionDragMode.MoveSelection)
            UpdateAimingGuides(cur, allowAutoSnap: false);
        else
            HideAimingGuides();
    }

    private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_ocrController.IsActive)
            return;

        if (_annotationController.IsDrawing)
        {
            if (RootGrid.IsMouseCaptured)
                RootGrid.ReleaseMouseCapture();
            _annotationController.FinishDrawing(e.GetPosition(OverlayCanvas));
            return;
        }

        if (_dragMode == SelectionDragMode.None) return;
        FinishSelectionDrag(e.GetPosition(OverlayCanvas));
    }

    private void RootGrid_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_annotationController.IsDrawing)
        {
            _annotationController.FinishDrawing(Mouse.GetPosition(OverlayCanvas));
            return;
        }

        if (_dragMode != SelectionDragMode.None)
            FinishSelectionDrag(Mouse.GetPosition(OverlayCanvas));
    }

    private void FinishSelectionDrag(System.Windows.Point endPt)
    {
        if (_dragMode == SelectionDragMode.None) return;

        // Clear _dragMode BEFORE ReleaseMouseCapture to prevent LostMouseCapture reentrancy
        _dragMode = SelectionDragMode.None;
        if (RootGrid.IsMouseCaptured)
            RootGrid.ReleaseMouseCapture();

        if (!_selection.IsValid && _pendingSnapBounds is { IsValid: true } snapped)
        {
            _selection = snapped;
        }
        _pendingSnapBounds = null;
        _hoveredSnapBounds = null;

        if (!_selection.IsValid)
        {
            _hasSelection = false;
            CopiedToClipboard = false;
            ResetDimFullScreen(ActualWidth, ActualHeight);
            SelectionBorder.Visibility = Visibility.Collapsed;
            FramePreviewBorder.Visibility = Visibility.Collapsed;
            AnnotationCanvas.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            ActionToolbar.Visibility = Visibility.Collapsed;
            SetHandlesVisibility(Visibility.Collapsed);
            InitialHintPill.Visibility = Visibility.Visible;
            SetGridCursor(_crosshairCursor);
            UpdateAimingGuides(endPt);
            return;
        }

        _hasSelection = true;
        HideAimingGuides();
        SelectedRegionPx = ConvertDipToPhysicalCrop(_selection);
        CopiedToClipboard = false;

        UpdateSelectionVisuals(_selection, showCopiedSuffix: false, showHandles: true);
        PositionActionToolbar(_selection);
        AnimateToolbarEntrance();
        UpdateHoverCursor(endPt);

        TriggerAsyncClipboardCommit();
    }

    private void OnAnnotationsChanged()
    {
        UndoBtn.IsEnabled = _annotationController.HasAnnotations;
        if (!_hasSelection || _dragMode != SelectionDragMode.None)
            return;

        CopiedToClipboard = false;
        var pxRect = ConvertDipToPhysicalCrop(_selection);
        SizeBadgeText.Text = $"{pxRect.Width} × {pxRect.Height} px";
        TriggerAsyncClipboardCommit();
    }

    private void TriggerAsyncClipboardCommit()
    {
        int gen = ++_commitGeneration;
        var region = SelectedRegionPx;
        var annotations = _annotationController.SnapshotAnnotations();
        var frame = _activeFrame;
        double sx = CaptureScaleX;
        double sy = CaptureScaleY;
        _ = CommitSelectionInBackgroundAsync(region, annotations, sx, sy, frame, gen);
    }

    private async Task CommitSelectionInBackgroundAsync(
        Rectangle region,
        IReadOnlyList<ScreenshotAnnotation> annotations,
        double scaleX,
        double scaleY,
        ScreenshotFrameOptions frame,
        int generation)
    {
        if (_onSelectionCommittedAsync is null) return;

        bool copied = await _onSelectionCommittedAsync(region, annotations, scaleX, scaleY, frame);
        if (generation != _commitGeneration || !IsLoaded)
            return;

        CopiedToClipboard = copied;
        if (copied && _hasSelection && _dragMode == SelectionDragMode.None)
        {
            var pxRect = ConvertDipToPhysicalCrop(_selection);
            SizeBadgeText.Text = AppLocalization.F("Str_ShotCopiedBadge", pxRect.Width, pxRect.Height);
        }
    }

    private void RootGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_ocrController.IsActive)
        {
            ExitOcrMode();
            e.Handled = true;
            return;
        }

        if (_annotationController.IsEditingText)
        {
            _annotationController.CancelPendingText();
            e.Handled = true;
            return;
        }

        Complete(_hasSelection ? ScreenshotAction.CopyToClipboard : ScreenshotAction.Cancel);
        e.Handled = true;
    }

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton btn || btn.Tag is not string tag)
            return;

        if (!Enum.TryParse<AnnotationTool>(tag, out var tool))
            return;

        SetActiveTool(btn.IsChecked == true ? tool : AnnotationTool.None);
        if (_hasSelection)
            PositionActionToolbar(_selection);
    }

    private void SetActiveTool(AnnotationTool tool)
    {
        if (_annotationController.IsEditingText)
            _annotationController.CommitPendingText();

        _annotationController.ActiveTool = tool;
        foreach (var tb in _toolButtons)
        {
            bool match = tb.Tag is string s && Enum.TryParse<AnnotationTool>(s, out var t) && t == tool;
            tb.IsChecked = match;
        }

        AnnotationStyleBar.Visibility = tool != AnnotationTool.None ? Visibility.Visible : Visibility.Collapsed;
        ColorSwatchesPanel.Visibility = tool == AnnotationTool.Mosaic ? Visibility.Collapsed : Visibility.Visible;
        if (tool != AnnotationTool.None)
            FrameStyleBar.Visibility = Visibility.Collapsed;
    }

    private void FrameButton_Click(object sender, RoutedEventArgs e)
    {
        bool enable = FrameToolBtn.IsChecked == true;
        SetFrameEnabled(enable);
        if (enable)
        {
            SetActiveTool(AnnotationTool.None);
            FrameStyleBar.Visibility = Visibility.Visible;
        }
        else
        {
            FrameStyleBar.Visibility = Visibility.Collapsed;
        }

        if (_hasSelection)
        {
            UpdateFramePreviewVisual(_selection);
            PositionActionToolbar(_selection);
            TriggerAsyncClipboardCommit();
        }
    }

    private void SetFrameEnabled(bool enabled)
    {
        FrameToolBtn.IsChecked = enabled;
        _activeFrame = enabled
            ? new ScreenshotFrameOptions(_preferredFrameStyle, _frameBorderArgb, 2)
            : ScreenshotFrameOptions.None;
        if (!enabled)
            FrameStyleBar.Visibility = Visibility.Collapsed;
        UpdateFramePreviewVisual(_selection);
    }

    private void FrameStyle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag &&
            Enum.TryParse<ScreenshotFrameStyle>(tag, out var style))
        {
            _preferredFrameStyle = style;
            SetFrameEnabled(true);
            if (_hasSelection)
                TriggerAsyncClipboardCommit();
        }
    }

    private void FrameColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string hex &&
            uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
        {
            _frameBorderArgb = argb;
            if (FrameToolBtn.IsChecked == true)
            {
                SetFrameEnabled(true);
                if (_hasSelection)
                    TriggerAsyncClipboardCommit();
            }
        }
    }

    private void UpdateFramePreviewVisual(SelectionBounds b)
    {
        if (!_hasSelection || _activeFrame.Style == ScreenshotFrameStyle.None || b.Width < 1 || b.Height < 1)
        {
            FramePreviewBorder.Visibility = Visibility.Collapsed;
            return;
        }

        var color = ArgbToMediaColor(_activeFrame.BorderArgb);
        FramePreviewBorder.BorderBrush = new SolidColorBrush(color);

        switch (_activeFrame.Style)
        {
            case ScreenshotFrameStyle.Minimal:
                FramePreviewBorder.BorderThickness = new Thickness(2.5);
                FramePreviewBorder.CornerRadius = new CornerRadius(0);
                Canvas.SetLeft(FramePreviewBorder, b.X - 2.5);
                Canvas.SetTop(FramePreviewBorder, b.Y - 2.5);
                FramePreviewBorder.Width = b.Width + 5;
                FramePreviewBorder.Height = b.Height + 5;
                break;

            case ScreenshotFrameStyle.Card:
                FramePreviewBorder.BorderThickness = new Thickness(5);
                FramePreviewBorder.CornerRadius = new CornerRadius(10);
                Canvas.SetLeft(FramePreviewBorder, b.X - 5);
                Canvas.SetTop(FramePreviewBorder, b.Y - 5);
                FramePreviewBorder.Width = b.Width + 10;
                FramePreviewBorder.Height = b.Height + 10;
                break;

            case ScreenshotFrameStyle.Elevated:
                FramePreviewBorder.BorderThickness = new Thickness(7);
                FramePreviewBorder.CornerRadius = new CornerRadius(12);
                Canvas.SetLeft(FramePreviewBorder, b.X - 7);
                Canvas.SetTop(FramePreviewBorder, b.Y - 7);
                FramePreviewBorder.Width = b.Width + 14;
                FramePreviewBorder.Height = b.Height + 14;
                break;
        }

        FramePreviewBorder.Visibility = Visibility.Visible;
    }

    private void OcrButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasSelection)
            return;

        // Close capture overlay and open dedicated topmost zoomable split-view OCR window (WeChat-style)
        Complete(ScreenshotAction.OpenOcrViewer);
    }

    private void SyncOcrToolbarState()
    {
        int count = _ocrController.SelectedCount;
        bool hasAny = _ocrController.HasRecognizedText;

        OcrCopySelectedBtn.IsEnabled = count > 0;
        OcrCopySelectedBtn.Content = count > 0
            ? AppLocalization.F("Str_ShotOcrCopySelectedCount", count)
            : AppLocalization.T("Str_ShotOcrCopySelected");
        OcrSaveClipBtn.IsEnabled = hasAny;
        OcrCopyAllBtn.IsEnabled = hasAny;
        OcrSplitModeBtn.Content = AppLocalization.T(
            _ocrController.IsCharSplitMode ? "Str_ShotOcrSmartPhrase" : "Str_ShotOcrSplitChars");
    }

    private void OcrCopySelected_Click(object sender, RoutedEventArgs e)
    {
        var text = _ocrController.SelectedText;
        if (string.IsNullOrEmpty(text)) return;
        _onOcrCopyText?.Invoke(text);
        ExitOcrMode();
        SizeBadgeText.Text = AppLocalization.T("Str_ToastOcrCopied");
    }

    private void OcrSaveClip_Click(object sender, RoutedEventArgs e)
    {
        var text = _ocrController.SelectedCount > 0 ? _ocrController.SelectedText : _ocrController.AllText;
        if (string.IsNullOrEmpty(text)) return;
        _onOcrSaveTextToLibrary?.Invoke(text);
        ExitOcrMode();
        SizeBadgeText.Text = AppLocalization.T("Str_ToastSnippetSaved");
    }

    private void OcrCopyAll_Click(object sender, RoutedEventArgs e)
    {
        var text = _ocrController.AllText;
        if (string.IsNullOrEmpty(text)) return;
        _onOcrCopyText?.Invoke(text);
        ExitOcrMode();
        SizeBadgeText.Text = AppLocalization.T("Str_ToastOcrCopied");
    }

    private void OcrToggleSplitMode_Click(object sender, RoutedEventArgs e)
    {
        _ocrController.ToggleSplitMode(_selection.Width, _selection.Height);
        SyncOcrToolbarState();
    }

    private void OcrSelectAll_Click(object sender, RoutedEventArgs e) => _ocrController.SelectAll();

    private void OcrClearSelection_Click(object sender, RoutedEventArgs e) => _ocrController.ClearSelection();

    private void OcrBack_Click(object sender, RoutedEventArgs e) => ExitOcrMode();

    private void ExitOcrMode()
    {
        _ocrGeneration++;
        _ocrController.Hide();
        OcrActionBar.Visibility = Visibility.Collapsed;
        MainToolbarRow.Visibility = Visibility.Visible;

        if (_hasSelection)
        {
            UpdateSelectionVisuals(_selection, showCopiedSuffix: CopiedToClipboard, showHandles: true);
            PositionActionToolbar(_selection);
        }
    }

    private void StrokeSize_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string s &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double size))
        {
            _annotationController.ActiveStrokeWidth = size;
        }
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string hex &&
            uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
        {
            _annotationController.ActiveArgbColor = argb;
        }
    }

    private void UndoButton_Click(object sender, RoutedEventArgs e)
    {
        _annotationController.Undo();
    }

    private void UpdateAimingGuides(System.Windows.Point pt, bool allowAutoSnap = true)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || _ocrController.IsActive || (_hasSelection && _dragMode == SelectionDragMode.None))
        {
            HideAimingGuides();
            return;
        }

        double x = Net48Compat.Clamp(pt.X, 0, ActualWidth);
        double y = Net48Compat.Clamp(pt.Y, 0, ActualHeight);

        HorizontalGuideTransform.Y = y;
        VerticalGuideTransform.X = x;
        if (HorizontalGuideLine.Visibility != Visibility.Visible)
        {
            HorizontalGuideLine.Visibility = Visibility.Visible;
            VerticalGuideLine.Visibility = Visibility.Visible;
        }

        double scaleX = _virtualBoundsPx.Width / ActualWidth;
        double scaleY = _virtualBoundsPx.Height / ActualHeight;
        int px = (int)Math.Round(x * scaleX);
        int py = (int)Math.Round(y * scaleY);
        var sample = _desktop.SamplePixel(px, py);

        UpdateMagnifierPixels(px, py);
        _lastSampledHex = $"#{sample.R:X2}{sample.G:X2}{sample.B:X2}";
        _swatchBrush.Color = MediaColor.FromRgb(sample.R, sample.G, sample.B);
        CursorCoordText.Text = $"{px}, {py}";
        CursorInfoText.Text = _lastSampledHex;
        if (CursorInfoPill.Visibility != Visibility.Visible)
            CursorInfoPill.Visibility = Visibility.Visible;

        const double hudW = 142;
        const double hudH = 160;
        var (pillLeft, pillTop) = ScreenshotSelectionGeometry.ComputeHudPosition(
            x, y, hudW, hudH, GetMonitorBoundsInDip(), ActualWidth, ActualHeight);
        Canvas.SetLeft(CursorInfoPill, pillLeft);
        Canvas.SetTop(CursorInfoPill, pillTop);

        if (allowAutoSnap && !_hasSelection && _dragMode == SelectionDragMode.None)
            UpdateAutoSnapHover(px, py, scaleX, scaleY);
    }

    private void UpdateMagnifierPixels(int centerPx, int centerPy)
    {
        var src = _desktop.Pixels;
        int srcW = _desktop.PixelWidth;
        int srcH = _desktop.PixelHeight;
        int srcStride = _desktop.Stride;
        if (src.Length == 0 || srcW <= 0 || srcH <= 0) return;

        int dstOff = 0;
        for (int dy = -MagnifierHalf; dy <= MagnifierHalf; dy++)
        {
            int sy = centerPy + dy;
            bool yInRange = sy >= 0 && sy < srcH;
            int rowBase = sy * srcStride;
            for (int dx = -MagnifierHalf; dx <= MagnifierHalf; dx++)
            {
                int sx = centerPx + dx;
                if (yInRange && sx >= 0 && sx < srcW)
                {
                    int srcOff = rowBase + (sx << 2);
                    _magnifierBuffer[dstOff] = src[srcOff];
                    _magnifierBuffer[dstOff + 1] = src[srcOff + 1];
                    _magnifierBuffer[dstOff + 2] = src[srcOff + 2];
                    _magnifierBuffer[dstOff + 3] = 255;
                }
                else
                {
                    _magnifierBuffer[dstOff] = 24;
                    _magnifierBuffer[dstOff + 1] = 24;
                    _magnifierBuffer[dstOff + 2] = 28;
                    _magnifierBuffer[dstOff + 3] = 255;
                }
                dstOff += 4;
            }
        }

        _magnifierBitmap.WritePixels(
            new Int32Rect(0, 0, MagnifierGridSize, MagnifierGridSize),
            _magnifierBuffer,
            MagnifierGridSize * 4,
            0);
    }

    private void UpdateAutoSnapHover(int px, int py, double scaleX, double scaleY)
    {
        _lastSnapScaleX = scaleX;
        _lastSnapScaleY = scaleY;

        if (_snapSession is null)
        {
            var hitPx = Win32WindowElementDetector.FindBestTargetAt(_snapTargets, px, py);
            if (!hitPx.HasValue)
            {
                ClearHoverSnapVisual();
                return;
            }
            ApplySnapRectVisual(hitPx.Value, scaleX, scaleY);
            return;
        }

        var cell = (px >> 3, py >> 3);
        if (cell != _lastSnapCell)
        {
            _lastSnapCell = cell;
            _snapHierarchyIndex = 0;

            var immediate = _snapSession.GetImmediateHierarchyAt(px, py);
            _currentSnapHierarchy = immediate;
            if (immediate.Count > 0)
                ApplySnapRectVisual(immediate[0], scaleX, scaleY);
            else
                ClearHoverSnapVisual();
        }
    }

    private void ClearHoverSnapVisual()
    {
        if (_hoveredSnapBounds.HasValue)
        {
            _hoveredSnapBounds = null;
            ResetDimFullScreen(ActualWidth, ActualHeight);
            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplySnapRectVisual(Rectangle r, double scaleX, double scaleY)
    {
        var dipBounds = new SelectionBounds(
            r.X / scaleX,
            r.Y / scaleY,
            r.Width / scaleX,
            r.Height / scaleY);

        if (_hoveredSnapBounds.HasValue &&
            Math.Abs(_hoveredSnapBounds.Value.X - dipBounds.X) < 0.5 &&
            Math.Abs(_hoveredSnapBounds.Value.Y - dipBounds.Y) < 0.5 &&
            Math.Abs(_hoveredSnapBounds.Value.Width - dipBounds.Width) < 0.5 &&
            Math.Abs(_hoveredSnapBounds.Value.Height - dipBounds.Height) < 0.5)
        {
            return;
        }

        _hoveredSnapBounds = dipBounds;
        UpdateDimStrips(dipBounds);
        SelectionBorder.Visibility = Visibility.Visible;
        double bLeft = Math.Max(0, dipBounds.X - 2);
        double bTop = Math.Max(0, dipBounds.Y - 2);
        double bRight = Math.Min(ActualWidth, dipBounds.Right + 2);
        double bBottom = Math.Min(ActualHeight, dipBounds.Bottom + 2);
        Canvas.SetLeft(SelectionBorder, bLeft);
        Canvas.SetTop(SelectionBorder, bTop);
        SelectionBorder.Width = Math.Max(4, bRight - bLeft);
        SelectionBorder.Height = Math.Max(4, bBottom - bTop);
        SetHandlesVisibility(Visibility.Collapsed);

        bool isFullMonitor = _snapSession?.IsFullMonitorRect(r) == true;
        int totalLevels = _currentSnapHierarchy.Count;
        string levelSuffix = totalLevels > 1 ? $" ({_snapHierarchyIndex + 1}/{totalLevels})" : string.Empty;
        SizeBadgeText.Text = isFullMonitor
            ? $"{r.Width} × {r.Height} · {AppLocalization.T("Str_ShotFullScreenTag")}{levelSuffix}"
            : $"{r.Width} × {r.Height}{levelSuffix}";
        SizeBadge.Visibility = Visibility.Visible;
        var (badgeLeft, badgeTop) = ScreenshotSelectionGeometry.ComputeBadgePosition(
            dipBounds, 220, 24, GetMonitorBoundsInDip(), ActualWidth, ActualHeight);
        Canvas.SetLeft(SizeBadge, badgeLeft);
        Canvas.SetTop(SizeBadge, badgeTop);
    }

    private void HideAimingGuides()
    {
        HorizontalGuideLine.Visibility = Visibility.Collapsed;
        VerticalGuideLine.Visibility = Visibility.Collapsed;
        CursorInfoPill.Visibility = Visibility.Collapsed;
    }

    private void UpdateHoverCursor(System.Windows.Point pt)
    {
        if (ActionToolbar.IsVisible && ActionToolbar.IsMouseOver)
        {
            SetGridCursor(Cursors.Arrow);
            return;
        }

        if (!_hasSelection)
        {
            SetGridCursor(_crosshairCursor);
            return;
        }

        if (_annotationController.ActiveTool != AnnotationTool.None)
        {
            bool inside = pt.X >= _selection.X && pt.X <= _selection.Right &&
                          pt.Y >= _selection.Y && pt.Y <= _selection.Bottom;
            if (inside)
            {
                SetGridCursor(_annotationController.ActiveTool == AnnotationTool.Text ? Cursors.IBeam : Cursors.Cross);
                return;
            }
        }

        SetGridCursor(GetCursorForMode(ScreenshotSelectionGeometry.HitTest(_selection, pt.X, pt.Y)));
    }

    private void SetGridCursor(Cursor cursor)
    {
        if (ReferenceEquals(_lastAppliedCursor, cursor))
            return;

        _lastAppliedCursor = cursor;
        RootGrid.Cursor = cursor;
    }

    private Cursor GetCursorForMode(SelectionDragMode mode) => mode switch
    {
        SelectionDragMode.ResizeNW or SelectionDragMode.ResizeSE => Cursors.SizeNWSE,
        SelectionDragMode.ResizeNE or SelectionDragMode.ResizeSW => Cursors.SizeNESW,
        SelectionDragMode.ResizeN or SelectionDragMode.ResizeS => Cursors.SizeNS,
        SelectionDragMode.ResizeW or SelectionDragMode.ResizeE => Cursors.SizeWE,
        SelectionDragMode.MoveSelection => Cursors.SizeAll,
        _ => _crosshairCursor
    };

    private void UpdateSelectionVisuals(SelectionBounds bounds, bool showCopiedSuffix, bool showHandles)
    {
        if (bounds.Width < 1 || bounds.Height < 1)
        {
            ResetDimFullScreen(ActualWidth, ActualHeight);
            SelectionBorder.Visibility = Visibility.Collapsed;
            FramePreviewBorder.Visibility = Visibility.Collapsed;
            AnnotationCanvas.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            SetHandlesVisibility(Visibility.Collapsed);
            return;
        }

        UpdateDimStrips(bounds);
        _annotationController.UpdateSelectionFrame(bounds.X, bounds.Y, bounds.Width, bounds.Height, CaptureScaleX, CaptureScaleY);
        UpdateFramePreviewVisual(bounds);

        SelectionBorder.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionBorder, bounds.X - 2);
        Canvas.SetTop(SelectionBorder, bounds.Y - 2);
        SelectionBorder.Width = bounds.Width + 4;
        SelectionBorder.Height = bounds.Height + 4;

        if (showHandles)
        {
            PositionHandles(bounds);
            SetHandlesVisibility(Visibility.Visible);
        }
        else
        {
            SetHandlesVisibility(Visibility.Collapsed);
        }

        var pxRect = ConvertDipToPhysicalCrop(bounds);
        SizeBadgeText.Text = showCopiedSuffix
            ? AppLocalization.F("Str_ShotCopiedBadge", pxRect.Width, pxRect.Height)
            : $"{pxRect.Width} × {pxRect.Height} px";
        SizeBadge.Visibility = Visibility.Visible;

        var (badgeLeft, badgeTop) = ScreenshotSelectionGeometry.ComputeBadgePosition(
            bounds, 200, 24, GetMonitorBoundsInDip(), ActualWidth, ActualHeight);
        Canvas.SetLeft(SizeBadge, badgeLeft);
        Canvas.SetTop(SizeBadge, badgeTop);
    }

    private void PositionHandles(SelectionBounds b)
    {
        double midX = b.X + b.Width / 2.0;
        double midY = b.Y + b.Height / 2.0;

        PlaceHandle(HandleNW, b.X, b.Y);
        PlaceHandle(HandleN, midX, b.Y);
        PlaceHandle(HandleNE, b.Right, b.Y);
        PlaceHandle(HandleE, b.Right, midY);
        PlaceHandle(HandleSE, b.Right, b.Bottom);
        PlaceHandle(HandleS, midX, b.Bottom);
        PlaceHandle(HandleSW, b.X, b.Bottom);
        PlaceHandle(HandleW, b.X, midY);
    }

    private static void PlaceHandle(Border handle, double centerX, double centerY)
    {
        Canvas.SetLeft(handle, centerX - HandleHalfSize);
        Canvas.SetTop(handle, centerY - HandleHalfSize);
    }

    private void SetHandlesVisibility(Visibility visibility)
    {
        foreach (var h in _handles)
            h.Visibility = visibility;
    }

    private List<SelectionBounds> GetMonitorBoundsInDip()
    {
        double sx = CaptureScaleX > 0 ? CaptureScaleX : 1.0;
        double sy = CaptureScaleY > 0 ? CaptureScaleY : 1.0;
        var list = new List<SelectionBounds>(_displaysPx.Count);
        for (int i = 0; i < _displaysPx.Count; i++)
        {
            var d = _displaysPx[i];
            list.Add(new SelectionBounds(
                (d.Left - _virtualBoundsPx.Left) / sx,
                (d.Top - _virtualBoundsPx.Top) / sy,
                d.Width / sx,
                d.Height / sy));
        }
        return list;
    }

    private void PositionActionToolbar(SelectionBounds b)
    {
        bool wasCollapsed = ActionToolbar.Visibility == Visibility.Collapsed;
        if (wasCollapsed)
            ActionToolbar.Visibility = Visibility.Hidden;

        ActionToolbar.InvalidateMeasure();
        ActionToolbar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double tbWidth = ActionToolbar.DesiredSize.Width > 0 ? ActionToolbar.DesiredSize.Width : ActionToolbar.ActualWidth;
        double tbHeight = ActionToolbar.DesiredSize.Height > 0 ? ActionToolbar.DesiredSize.Height : ActionToolbar.ActualHeight;

        if (wasCollapsed)
            ActionToolbar.Visibility = Visibility.Collapsed;

        if (tbWidth <= 0) tbWidth = 540;
        if (tbHeight <= 0) tbHeight = 42;

        double canvasW = ActualWidth > 0 ? ActualWidth : Width;
        double canvasH = ActualHeight > 0 ? ActualHeight : Height;
        var (left, top) = ScreenshotSelectionGeometry.ComputeToolbarPosition(
            b, tbWidth, tbHeight, GetMonitorBoundsInDip(), canvasW, canvasH);

        Canvas.SetLeft(ActionToolbar, left);
        Canvas.SetTop(ActionToolbar, top);
    }

    private void AnimateToolbarEntrance()
    {
        ActionToolbar.Visibility = Visibility.Visible;
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        ActionToolbar.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = ease
        });
        ToolbarTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = ease
        });
    }

    private Rectangle ConvertDipToPhysicalCrop(SelectionBounds bounds)
    {
        double scaleX = CaptureScaleX;
        double scaleY = CaptureScaleY;

        int x = (int)Math.Round(bounds.X * scaleX);
        int y = (int)Math.Round(bounds.Y * scaleY);
        int w = Math.Max(1, (int)Math.Round(bounds.Width * scaleX));
        int h = Math.Max(1, (int)Math.Round(bounds.Height * scaleY));

        return new Rectangle(x, y, w, h);
    }

    private static MediaColor ArgbToMediaColor(uint argb) =>
        MediaColor.FromArgb(
            (byte)((argb >> 24) & 0xFF),
            (byte)((argb >> 16) & 0xFF),
            (byte)((argb >> 8) & 0xFF),
            (byte)(argb & 0xFF));

    private void ArchiveToCacheButton_Click(object sender, RoutedEventArgs e) => Complete(ScreenshotAction.ArchiveToScreenshotCache);
    private void SaveToClipButton_Click(object sender, RoutedEventArgs e) => Complete(ScreenshotAction.SaveToLibraryAndCopy);
    private void SavePngButton_Click(object sender, RoutedEventArgs e) => Complete(ScreenshotAction.SavePngFile);
    private void LongShotButton_Click(object sender, RoutedEventArgs e) => Complete(ScreenshotAction.StartLongScreenshot);
    private void RecordButton_Click(object sender, RoutedEventArgs e) => Complete(ScreenshotAction.StartScreenRecording);
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Complete(_hasSelection ? ScreenshotAction.CopyToClipboard : ScreenshotAction.Cancel);

    private void Complete(ScreenshotAction action)
    {
        _annotationController.CommitPendingText();
        ChosenAction = action;
        DialogResult = action != ScreenshotAction.Cancel;
        Close();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _commitGeneration++;
        _ocrGeneration++;
        _hwndSource?.RemoveHook(WndProcHook);
        _hwndSource = null;
        DesktopImage.Source = null;
    }
}
