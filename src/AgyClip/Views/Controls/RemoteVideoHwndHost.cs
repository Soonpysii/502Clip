using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Input;
using System.Windows.Interop;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services.RemoteDesktop;

namespace AgyClip.Views.Controls;

/// <summary>
/// Borderless custom-class Win32 child HWND host owning a zero-copy RemoteD3d11VideoRenderer SwapChain,
/// direct low-latency Win32 mouse/keyboard capture (HTCLIENT + TranslateAcceleratorCore), and native OS
/// HCURSOR rendering via WM_SETCURSOR.
/// Never uses Win32 "Static" (which returns HTTRANSPARENT and white COLOR_WINDOW without SS_NOTIFY).
/// </summary>
public sealed class RemoteVideoHwndHost : HwndHost
{
    private const string HostWindowClassName = "AgyClipRemoteVideoHost";
    private const uint DarkBackgroundColorBgr = 0x0012100E; // BGR for #0E1012
    private const int ERROR_CLASS_ALREADY_EXISTS = 1410;

    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;

    private const int WM_SIZE = 0x0005;
    private const int WM_KILLFOCUS = 0x0008;
    private const int WM_PAINT = 0x000F;
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_SETCURSOR = 0x0020;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_GETDLGCODE = 0x0087;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_CHAR = 0x0102;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_IME_STARTCOMPOSITION = 0x010D;
    private const int WM_IME_ENDCOMPOSITION = 0x010E;
    private const int WM_IME_COMPOSITION = 0x010F;
    private const int GCS_RESULTSTR = 0x0800;
    private const ushort VK_PROCESSKEY = 0xE5;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;
    private const int WM_MOUSEHWHEEL = 0x020E;
    private const int WM_MOUSELEAVE = 0x02A3;
    private const uint TME_LEAVE = 0x00000002;

    private const int HTCLIENT = 1;
    private const int MA_ACTIVATE = 1;
    private const int DLGC_WANTALLKEYS = 0x0004;
    private const int IDC_ARROW = 32512;

    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const ushort VK_CANCEL = 0x03;
    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_PAUSE = 0x13;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_HOME = 0x24;
    private const ushort VK_INSERT = 0x2D;
    private const ushort VK_F11 = 0x7A;

    private static readonly object ClassLock = new();
    private static bool _classRegistered;
    private static IntPtr _darkBgBrush;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public int cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint crColor);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height,
        IntPtr hwndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ValidateRect(IntPtr hwnd, IntPtr lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmAssociateContext(IntPtr hWnd, IntPtr hIMC);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

    [DllImport("imm32.dll", CharSet = CharSet.Unicode)]
    private static extern int ImmGetCompositionStringW(IntPtr hIMC, int dwIndex, byte[]? lpBuf, int dwBufLen);

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore;
        public int fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
    }

    private readonly Dictionary<ulong, IntPtr> _cursorHandles = new();
    private readonly Dictionary<ulong, (byte[] Bgra, int Width, int Height, int HotX, int HotY)> _cursorBitmaps = new();
    private readonly RemoteCursorOverlayTracker _cursorTracker = new();
    private readonly IntPtr _defaultArrowCursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_ARROW));
    private readonly HashSet<ushort> _forwardedDownVks = new();
    private IntPtr _hwnd;
    private IntPtr _savedImc;
    private IntPtr _activeCursor;
    private bool _cursorVisible = true;
    private ulong _activeCursorHash;
    private int _heldButtonsMask;
    private bool _ignoreKeyboardInHost;
    private bool _useLocalImeForUnicodeInput;
    private bool _isLocalImeComposing;
    private bool _lastKeyDownWasProcessKey;
    private int _suppressNextCharCount;
    private bool _isTrackingMouseLeave;
    private bool _isLocalMouseHovered;
    private int _lastMouseClientX = int.MinValue;
    private int _lastMouseClientY = int.MinValue;
    private int _lastRemoteX;
    private int _lastRemoteY;

    public RemoteD3d11VideoRenderer? Renderer { get; private set; }
    public bool IsHardwareRendererReady => Renderer?.IsReady == true;
    public IntPtr HostHwnd => _hwnd;

    public bool IsControlMode
    {
        get => _cursorTracker.IsControlMode;
        set
        {
            _cursorTracker.IsControlMode = value;
            SyncCursorOverlayToRenderer();
        }
    }

    public bool ForceVisibleCursor { get; set; }

    /// <summary>
    /// When true (during Host Privacy Blackout), re-enables the Controller's local IME on this viewport so
    /// Chinese composition happens exclusively on the Controller's screen and finalized characters are injected
    /// into the Host via KEYEVENTF_UNICODE — preventing Windows TextInputHost.exe / IME candidate bars from ever
    /// surfacing above the controlled PC's blackout curtain.
    /// </summary>
    public bool UseLocalImeForUnicodeInput
    {
        get => _useLocalImeForUnicodeInput;
        set
        {
            if (_useLocalImeForUnicodeInput == value) return;
            _useLocalImeForUnicodeInput = value;
            _isLocalImeComposing = false;
            _lastKeyDownWasProcessKey = false;
            _suppressNextCharCount = 0;
            _forwardedDownVks.Clear();
            if (_hwnd != IntPtr.Zero)
            {
                try { ImmAssociateContext(_hwnd, value ? _savedImc : IntPtr.Zero); } catch { }
            }
        }
    }

    public event Action<ushort, ushort>? MouseMoved;
    public event Action<ushort, ushort, RemoteMouseButtonKind, bool>? MouseButtonChanged;
    public event Action<ushort, ushort, short, short>? MouseWheelScrolled;
    public event Action<ushort, ushort, RemoteKeyFlags>? KeyEventReceived;
    public event Action? BeforePasteShortcut;
    public event Action? FullscreenEscapeRequested;
    public event Action? RendererReady;

    public void SetSuppressKeyboardForwarding(bool suppress) => _ignoreKeyboardInHost = suppress;

    public void FocusHost()
    {
        if (_hwnd != IntPtr.Zero)
            SetFocus(_hwnd);
    }

    public void UpdateCursorShape(RemoteCursorShapeMessage shape)
    {
        if (shape.Width == 0 || shape.Height == 0 || shape.BgraPixels.Length < shape.Width * shape.Height * 4)
            return;

        if (_cursorBitmaps.Count >= 64 && !_cursorBitmaps.ContainsKey(shape.ShapeHash))
            _cursorBitmaps.Clear();
        _cursorBitmaps[shape.ShapeHash] = (shape.BgraPixels, shape.Width, shape.Height, shape.HotX, shape.HotY);
        Renderer?.SetRemoteCursorShape(shape.ShapeHash, shape.BgraPixels, shape.Width, shape.Height, shape.HotX, shape.HotY);

        if (_cursorHandles.ContainsKey(shape.ShapeHash))
        {
            _activeCursorHash = shape.ShapeHash;
            _activeCursor = _cursorHandles[shape.ShapeHash];
            ApplyCurrentCursorIfHovered();
            return;
        }

        IntPtr hCur = Win32RemoteCursorHelper.CreateCursorFromBgra(
            shape.BgraPixels, shape.Width, shape.Height, shape.HotX, shape.HotY);
        if (hCur == IntPtr.Zero) return;

        if (_cursorHandles.Count >= 64)
        {
            foreach (var kv in _cursorHandles)
                Win32RemoteCursorHelper.DestroyCursorSafe(kv.Value);
            _cursorHandles.Clear();
        }

        _cursorHandles[shape.ShapeHash] = hCur;
        _activeCursorHash = shape.ShapeHash;
        _activeCursor = hCur;
        ApplyCurrentCursorIfHovered();
    }

    public void PushActiveCursorShapeToRenderer()
    {
        if (Renderer is null || _activeCursorHash == 0) return;
        if (_cursorBitmaps.TryGetValue(_activeCursorHash, out var bmp))
            Renderer.SetRemoteCursorShape(_activeCursorHash, bmp.Bgra, bmp.Width, bmp.Height, bmp.HotX, bmp.HotY);
        SyncCursorOverlayToRenderer();
    }

    public void UpdateRemoteCursorPosition(RemoteCursorMoveMessage move)
    {
        _cursorVisible = move.Visible;
        _lastRemoteX = move.X;
        _lastRemoteY = move.Y;

        if (move.ShapeHash != 0 && move.ShapeHash != _activeCursorHash)
        {
            _activeCursorHash = move.ShapeHash;
            if (_cursorHandles.TryGetValue(move.ShapeHash, out IntPtr hCur))
                _activeCursor = hCur;
            if (_cursorBitmaps.TryGetValue(move.ShapeHash, out var bmp))
                Renderer?.SetRemoteCursorShape(move.ShapeHash, bmp.Bgra, bmp.Width, bmp.Height, bmp.HotX, bmp.HotY);
        }

        bool effectiveVisible = move.Visible || ForceVisibleCursor;
        bool showOverlay = _cursorTracker.OnRemoteCursorMoved(move.X, move.Y, effectiveVisible, Net48Compat.TickCount64);
        Renderer?.UpdateRemoteCursorOverlay(showOverlay, move.X, move.Y);
        ApplyCurrentCursorIfHovered();
    }

    public void NotifyLocalMouseLeft()
    {
        _isLocalMouseHovered = false;
        _isTrackingMouseLeave = false;
        _lastMouseClientX = int.MinValue;
        _lastMouseClientY = int.MinValue;
        bool showOverlay = _cursorTracker.OnLocalMouseLeft();
        Renderer?.UpdateRemoteCursorOverlay(showOverlay, _lastRemoteX, _lastRemoteY);
    }

    public void SyncCursorOverlayToRenderer()
    {
        Renderer?.UpdateRemoteCursorOverlay(_cursorTracker.ShouldShowRemoteOverlay, _lastRemoteX, _lastRemoteY);
        ApplyCurrentCursorIfHovered();
    }

    private IntPtr GetDesiredLocalCursor()
    {
        if (!IsControlMode || _cursorTracker.ShouldShowRemoteOverlay)
            return _defaultArrowCursor;
        if (!_cursorVisible && !ForceVisibleCursor)
            return IntPtr.Zero;
        return _activeCursor != IntPtr.Zero ? _activeCursor : _defaultArrowCursor;
    }

    private void ApplyCurrentCursorIfHovered()
    {
        if (_hwnd == IntPtr.Zero || !_isLocalMouseHovered) return;
        if (!GetCursorPos(out var pt) || WindowFromPoint(pt) != _hwnd) return;
        SetCursor(GetDesiredLocalCursor());
    }

    private bool MapNormalizedToRemotePixel(ushort nx, ushort ny, out int rx, out int ry)
    {
        rx = 0;
        ry = 0;
        if (Renderer is null) return false;
        var (srcW, srcH) = Renderer.SourceVideoSize;
        if (srcW <= 0 || srcH <= 0) return false;
        rx = (int)Math.Round((nx / 65535.0) * Math.Max(0, srcW - 1));
        ry = (int)Math.Round((ny / 65535.0) * Math.Max(0, srcH - 1));
        return true;
    }

    private static IntPtr EnsureWindowClassRegistered()
    {
        lock (ClassLock)
        {
            IntPtr hInstance = GetModuleHandleW(null);
            if (_classRegistered) return hInstance;

            if (_darkBgBrush == IntPtr.Zero)
                _darkBgBrush = CreateSolidBrush(DarkBackgroundColorBgr);

            IntPtr user32 = GetModuleHandleW("user32.dll");
            IntPtr defWndProc = user32 != IntPtr.Zero ? GetProcAddress(user32, "DefWindowProcW") : IntPtr.Zero;

            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                style = 0, // Do NOT set CS_DBLCLKS so double-clicks forward cleanly as two down/up pairs
                lpfnWndProc = defWndProc,
                hInstance = hInstance,
                hCursor = IntPtr.Zero, // Controlled cleanly by WM_SETCURSOR
                hbrBackground = _darkBgBrush,
                lpszClassName = HostWindowClassName
            };

            ushort atom = RegisterClassEx(ref wc);
            if (atom != 0 || Marshal.GetLastWin32Error() == ERROR_CLASS_ALREADY_EXISTS)
                _classRegistered = true;

            return hInstance;
        }
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        try
        {
            IntPtr hInstance = EnsureWindowClassRegistered();
            GetClientRect(hwndParent.Handle, out var parentRc);
            int initW = Math.Max(64, parentRc.Right - parentRc.Left);
            int initH = Math.Max(64, parentRc.Bottom - parentRc.Top);
            if (parentRc.Right <= parentRc.Left || parentRc.Bottom <= parentRc.Top)
            {
                initW = 1280;
                initH = 720;
            }

            _hwnd = CreateWindowEx(
                0,
                HostWindowClassName,
                string.Empty,
                WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
                0, 0, initW, initH,
                hwndParent.Handle,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (_hwnd != IntPtr.Zero)
            {
                // Disable local IME by default so Chinese IME never swallows Ctrl+C/V as VK_PROCESSKEY;
                // retain the original HIMC so Privacy Blackout can switch to local IME -> Unicode mode.
                try
                {
                    _savedImc = ImmAssociateContext(_hwnd, IntPtr.Zero);
                    if (_useLocalImeForUnicodeInput && _savedImc != IntPtr.Zero)
                        ImmAssociateContext(_hwnd, _savedImc);
                }
                catch { }
                GetClientRect(_hwnd, out var rc);
                int w = Math.Max(64, rc.Right - rc.Left);
                int h = Math.Max(64, rc.Bottom - rc.Top);
                Renderer = RemoteD3d11VideoRenderer.TryCreate(_hwnd, w, h);
                if (Renderer is { IsReady: true })
                    RendererReady?.Invoke();
            }
        }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteVideoHwndHost.BuildWindowCore", ex);
        }

        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        var renderer = Renderer;
        Renderer = null;
        try { renderer?.Dispose(); } catch { }

        foreach (var kv in _cursorHandles)
            Win32RemoteCursorHelper.DestroyCursorSafe(kv.Value);
        _cursorHandles.Clear();
        _cursorBitmaps.Clear();
        _activeCursor = IntPtr.Zero;

        if (hwnd.Handle != IntPtr.Zero)
            DestroyWindow(hwnd.Handle);
        _hwnd = IntPtr.Zero;
    }

    protected override bool TabIntoCore(TraversalRequest request)
    {
        if (_hwnd == IntPtr.Zero) return false;
        SetFocus(_hwnd);
        return true;
    }

    protected override bool TranslateAcceleratorCore(ref MSG msg, ModifierKeys modifiers)
    {
        if (msg.message is WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP)
        {
            if (_useLocalImeForUnicodeInput && ShouldLetTranslateMessageRunForLocalIme(msg.message, msg.wParam))
                return false;
            return HandleKeyMessage(msg.message, msg.wParam, msg.lParam);
        }
        return base.TranslateAcceleratorCore(ref msg, modifiers);
    }

    private bool ShouldLetTranslateMessageRunForLocalIme(int msg, IntPtr wParam)
    {
        ushort vk = (ushort)(wParam.ToInt64() & 0xFFFF);
        bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
        bool ctrlDown = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
        bool altDown = (GetKeyState(VK_MENU) & 0x8000) != 0;

        // Always keep local fullscreen escape and Ctrl/Alt shortcuts immediate.
        if (!isUp && (vk == VK_F11 || (ctrlDown && altDown &&
            (vk == VK_ESCAPE || vk == VK_HOME || vk == VK_CANCEL || vk == VK_PAUSE || vk == VK_RETURN))))
            return false;
        if (ctrlDown || altDown)
            return false;

        if (_isLocalImeComposing || vk == VK_PROCESSKEY || vk is 0x10 or 0xA0 or 0xA1)
            return true;

        // Let printable character keys pass through TranslateMessage so local Chinese IME can start composing;
        // keep navigation/function/modifier keys immediate so WPF focus navigation never steals Tab or Arrows.
        return IsPrintableCharacterVk(vk);
    }

    private static bool IsPrintableCharacterVk(ushort vk) =>
        (vk >= 0x30 && vk <= 0x39) ||   // 0-9
        (vk >= 0x41 && vk <= 0x5A) ||   // A-Z
        vk == 0x20 ||                   // Space
        (vk >= 0xBA && vk <= 0xC0) ||   // ; = , - . / `
        (vk >= 0xDB && vk <= 0xDF) ||   // [ \ ] '
        vk == 0xE2;                     // OEM_102

    private int EmitUnicodeString(string text)
    {
        if (string.IsNullOrEmpty(text) || _ignoreKeyboardInHost)
            return 0;

        int emitted = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch < 0x20) continue;
            KeyEventReceived?.Invoke(0, ch, RemoteKeyFlags.Unicode);
            KeyEventReceived?.Invoke(0, ch, RemoteKeyFlags.Unicode | RemoteKeyFlags.KeyUp);
            emitted++;
        }
        return emitted;
    }

    private bool HandleKeyMessage(int msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            ushort vk = (ushort)(wParam.ToInt64() & 0xFFFF);
            bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
            bool shiftDown = (GetKeyState(VK_SHIFT) & 0x8000) != 0;
            bool ctrlDown = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool altDown = (GetKeyState(VK_MENU) & 0x8000) != 0;

            if (!isUp && (vk == VK_F11 || (ctrlDown && altDown &&
                (vk == VK_ESCAPE || vk == VK_HOME || vk == VK_CANCEL || vk == VK_PAUSE || vk == VK_RETURN))))
            {
                FullscreenEscapeRequested?.Invoke();
                return true;
            }

            if (_ignoreKeyboardInHost)
                return false;

            if (_useLocalImeForUnicodeInput)
            {
                if (!isUp)
                {
                    _suppressNextCharCount = 0;
                    if (vk == VK_PROCESSKEY)
                    {
                        _lastKeyDownWasProcessKey = true;
                        return false;
                    }
                    _lastKeyDownWasProcessKey = false;
                    _forwardedDownVks.Add(vk);
                }
                else
                {
                    if (vk == VK_PROCESSKEY || !_forwardedDownVks.Remove(vk))
                        return false;
                }
            }

            if (!isUp && ((ctrlDown && !altDown && vk == 0x56) || (shiftDown && !ctrlDown && !altDown && vk == VK_INSERT)))
                BeforePasteShortcut?.Invoke();

            long lp = lParam.ToInt64();
            ushort scan = (ushort)((lp >> 16) & 0xFF);
            bool ext = ((lp >> 24) & 1) != 0;
            var flags = RemoteKeyFlags.None;
            if (isUp) flags |= RemoteKeyFlags.KeyUp;
            if (ext) flags |= RemoteKeyFlags.Extended;
            KeyEventReceived?.Invoke(vk, scan, flags);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteVideoHwndHost.HandleKeyMessage", ex);
            return false;
        }
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        try
        {
            switch (msg)
            {
                case WM_NCHITTEST:
                    handled = true;
                    return new IntPtr(HTCLIENT);

                case WM_MOUSEACTIVATE:
                    SetFocus(hwnd);
                    handled = true;
                    return new IntPtr(MA_ACTIVATE);

                case WM_GETDLGCODE:
                    handled = true;
                    return new IntPtr(DLGC_WANTALLKEYS);

                case WM_ERASEBKGND:
                    if (Renderer is not { HasPresentedVideoFrame: true } && _darkBgBrush != IntPtr.Zero && wParam != IntPtr.Zero)
                    {
                        GetClientRect(hwnd, out var rc);
                        FillRect(wParam, ref rc, _darkBgBrush);
                    }
                    handled = true;
                    return new IntPtr(1);

                case WM_PAINT:
                    if (Renderer is { IsReady: true } renderer)
                    {
                        ValidateRect(hwnd, IntPtr.Zero);
                        renderer.RedrawLastFrame();
                    }
                    else
                    {
                        IntPtr hdc = BeginPaint(hwnd, out var ps);
                        if (hdc != IntPtr.Zero && _darkBgBrush != IntPtr.Zero)
                        {
                            var rc = ps.rcPaint;
                            FillRect(hdc, ref rc, _darkBgBrush);
                        }
                        EndPaint(hwnd, ref ps);
                    }
                    handled = true;
                    return IntPtr.Zero;

                case WM_SIZE:
                {
                    int w = unchecked((int)(lParam.ToInt64() & 0xFFFF));
                    int h = unchecked((int)((lParam.ToInt64() >> 16) & 0xFFFF));
                    if (w >= 16 && h >= 16)
                        Renderer?.Resize(w, h);
                    handled = true;
                    return IntPtr.Zero;
                }

                case WM_SETCURSOR:
                {
                    int hit = unchecked((int)(lParam.ToInt64() & 0xFFFF));
                    if (hit == HTCLIENT)
                    {
                        SetCursor(GetDesiredLocalCursor());
                        handled = true;
                        return new IntPtr(1);
                    }
                    break;
                }

                case WM_MOUSEMOVE:
                {
                    int clientX = unchecked((short)(lParam.ToInt64() & 0xFFFF));
                    int clientY = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
                    if (!_isTrackingMouseLeave)
                    {
                        var tme = new TRACKMOUSEEVENT
                        {
                            cbSize = Marshal.SizeOf<TRACKMOUSEEVENT>(),
                            dwFlags = TME_LEAVE,
                            hwndTrack = hwnd
                        };
                        _isTrackingMouseLeave = TrackMouseEvent(ref tme);
                    }

                    // Filter synthetic duplicate WM_MOUSEMOVE emitted on focus/cursor updates
                    if (_isLocalMouseHovered && clientX == _lastMouseClientX && clientY == _lastMouseClientY)
                    {
                        handled = true;
                        return IntPtr.Zero;
                    }

                    _isLocalMouseHovered = true;
                    _lastMouseClientX = clientX;
                    _lastMouseClientY = clientY;

                    if (TryMapLParam(lParam, out ushort nx, out ushort ny))
                    {
                        if (MapNormalizedToRemotePixel(nx, ny, out int rx, out int ry))
                        {
                            bool prevOverlay = _cursorTracker.ShouldShowRemoteOverlay;
                            bool nextOverlay = _cursorTracker.OnLocalMouseMoved(rx, ry, Net48Compat.TickCount64);
                            if (prevOverlay != nextOverlay)
                            {
                                Renderer?.UpdateRemoteCursorOverlay(nextOverlay, _lastRemoteX, _lastRemoteY);
                                ApplyCurrentCursorIfHovered();
                            }
                        }
                        MouseMoved?.Invoke(nx, ny);
                    }
                    handled = true;
                    return IntPtr.Zero;
                }

                case WM_MOUSELEAVE:
                    NotifyLocalMouseLeft();
                    handled = true;
                    return IntPtr.Zero;

                case WM_LBUTTONDOWN:
                    HandleButton(lParam, RemoteMouseButtonKind.Left, isDown: true, bit: 1);
                    handled = true;
                    return IntPtr.Zero;
                case WM_LBUTTONUP:
                    HandleButton(lParam, RemoteMouseButtonKind.Left, isDown: false, bit: 1);
                    handled = true;
                    return IntPtr.Zero;
                case WM_RBUTTONDOWN:
                    HandleButton(lParam, RemoteMouseButtonKind.Right, isDown: true, bit: 2);
                    handled = true;
                    return IntPtr.Zero;
                case WM_RBUTTONUP:
                    HandleButton(lParam, RemoteMouseButtonKind.Right, isDown: false, bit: 2);
                    handled = true;
                    return IntPtr.Zero;
                case WM_MBUTTONDOWN:
                    HandleButton(lParam, RemoteMouseButtonKind.Middle, isDown: true, bit: 4);
                    handled = true;
                    return IntPtr.Zero;
                case WM_MBUTTONUP:
                    HandleButton(lParam, RemoteMouseButtonKind.Middle, isDown: false, bit: 4);
                    handled = true;
                    return IntPtr.Zero;
                case WM_XBUTTONDOWN:
                {
                    int xBtn = unchecked((int)((wParam.ToInt64() >> 16) & 0xFFFF));
                    HandleButton(lParam, xBtn == 2 ? RemoteMouseButtonKind.XButton2 : RemoteMouseButtonKind.XButton1, isDown: true, bit: xBtn == 2 ? 16 : 8);
                    handled = true;
                    return new IntPtr(1);
                }
                case WM_XBUTTONUP:
                {
                    int xBtn = unchecked((int)((wParam.ToInt64() >> 16) & 0xFFFF));
                    HandleButton(lParam, xBtn == 2 ? RemoteMouseButtonKind.XButton2 : RemoteMouseButtonKind.XButton1, isDown: false, bit: xBtn == 2 ? 16 : 8);
                    handled = true;
                    return new IntPtr(1);
                }

                case WM_MOUSEWHEEL:
                case WM_MOUSEHWHEEL:
                {
                    short delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
                    var pt = new POINT
                    {
                        X = unchecked((short)(lParam.ToInt64() & 0xFFFF)),
                        Y = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF))
                    };
                    ScreenToClient(hwnd, ref pt);
                    if (Renderer is not null && Renderer.TryMapClientPointToNormalized(pt.X, pt.Y, out ushort nx, out ushort ny))
                    {
                        _isLocalMouseHovered = true;
                        if (MapNormalizedToRemotePixel(nx, ny, out int rx, out int ry))
                        {
                            bool prevOverlay = _cursorTracker.ShouldShowRemoteOverlay;
                            bool nextOverlay = _cursorTracker.OnLocalMouseButtonOrWheel(rx, ry, Net48Compat.TickCount64);
                            if (prevOverlay != nextOverlay)
                            {
                                Renderer.UpdateRemoteCursorOverlay(nextOverlay, _lastRemoteX, _lastRemoteY);
                                ApplyCurrentCursorIfHovered();
                            }
                        }
                        if (msg == WM_MOUSEWHEEL)
                            MouseWheelScrolled?.Invoke(nx, ny, delta, 0);
                        else
                            MouseWheelScrolled?.Invoke(nx, ny, 0, delta);
                    }
                    handled = true;
                    return IntPtr.Zero;
                }

                case WM_KILLFOCUS:
                    _isLocalImeComposing = false;
                    _lastKeyDownWasProcessKey = false;
                    _suppressNextCharCount = 0;
                    _forwardedDownVks.Clear();
                    break;

                case WM_IME_STARTCOMPOSITION:
                    if (_useLocalImeForUnicodeInput)
                        _isLocalImeComposing = true;
                    break;

                case WM_IME_ENDCOMPOSITION:
                    _isLocalImeComposing = false;
                    break;

                case WM_IME_COMPOSITION:
                {
                    long flags = lParam.ToInt64();
                    if (_useLocalImeForUnicodeInput && (flags & GCS_RESULTSTR) != 0)
                    {
                        IntPtr hImc = ImmGetContext(hwnd);
                        if (hImc != IntPtr.Zero)
                        {
                            try
                            {
                                int byteLen = ImmGetCompositionStringW(hImc, GCS_RESULTSTR, null, 0);
                                if (byteLen > 0 && byteLen <= 4096)
                                {
                                    byte[] buf = new byte[byteLen];
                                    int read = ImmGetCompositionStringW(hImc, GCS_RESULTSTR, buf, byteLen);
                                    if (read > 0)
                                    {
                                        string committed = Encoding.Unicode.GetString(buf, 0, read);
                                        int emitted = EmitUnicodeString(committed);
                                        if ((flags & ~GCS_RESULTSTR) == 0)
                                        {
                                            handled = true;
                                            return IntPtr.Zero;
                                        }
                                        _suppressNextCharCount += emitted;
                                    }
                                }
                            }
                            finally
                            {
                                ImmReleaseContext(hwnd, hImc);
                            }
                        }
                    }
                    break;
                }

                case WM_CHAR:
                {
                    if (_useLocalImeForUnicodeInput)
                    {
                        if (_suppressNextCharCount > 0)
                        {
                            _suppressNextCharCount--;
                            handled = true;
                            return IntPtr.Zero;
                        }

                        char ch = (char)(wParam.ToInt64() & 0xFFFF);
                        if (_lastKeyDownWasProcessKey && ch >= 0x20 && !_ignoreKeyboardInHost)
                        {
                            KeyEventReceived?.Invoke(0, ch, RemoteKeyFlags.Unicode);
                            KeyEventReceived?.Invoke(0, ch, RemoteKeyFlags.Unicode | RemoteKeyFlags.KeyUp);
                            handled = true;
                            return IntPtr.Zero;
                        }
                    }
                    break;
                }

                case WM_KEYDOWN:
                case WM_KEYUP:
                case WM_SYSKEYDOWN:
                case WM_SYSKEYUP:
                {
                    if (HandleKeyMessage(msg, wParam, lParam))
                    {
                        handled = true;
                        return IntPtr.Zero;
                    }
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteVideoHwndHost.WndProc", ex);
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private void HandleButton(IntPtr lParam, RemoteMouseButtonKind button, bool isDown, int bit)
    {
        if (isDown)
        {
            SetFocus(_hwnd);
            if (_heldButtonsMask == 0) SetCapture(_hwnd);
            _heldButtonsMask |= bit;
        }
        else
        {
            _heldButtonsMask &= ~bit;
            if (_heldButtonsMask == 0) ReleaseCapture();
        }

        if (TryMapLParam(lParam, out ushort nx, out ushort ny))
        {
            _isLocalMouseHovered = true;
            if (MapNormalizedToRemotePixel(nx, ny, out int rx, out int ry))
            {
                bool prevOverlay = _cursorTracker.ShouldShowRemoteOverlay;
                bool nextOverlay = _cursorTracker.OnLocalMouseButtonOrWheel(rx, ry, Net48Compat.TickCount64);
                if (prevOverlay != nextOverlay)
                {
                    Renderer?.UpdateRemoteCursorOverlay(nextOverlay, _lastRemoteX, _lastRemoteY);
                    ApplyCurrentCursorIfHovered();
                }
            }
            MouseButtonChanged?.Invoke(nx, ny, button, isDown);
        }
    }

    private bool TryMapLParam(IntPtr lParam, out ushort nx, out ushort ny)
    {
        nx = 0;
        ny = 0;
        if (Renderer is null) return false;
        int x = unchecked((short)(lParam.ToInt64() & 0xFFFF));
        int y = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
        return Renderer.TryMapClientPointToNormalized(x, y, out nx, out ny);
    }
}
