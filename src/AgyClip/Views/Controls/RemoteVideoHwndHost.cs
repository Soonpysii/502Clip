using System.Runtime.InteropServices;
using System.Windows.Interop;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services.RemoteDesktop;

namespace AgyClip.Views.Controls;

/// <summary>
/// Borderless Win32 child HWND host owning a zero-copy RemoteD3d11VideoRenderer SwapChain,
/// direct low-latency Win32 mouse/keyboard capture, and native OS HCURSOR rendering via WM_SETCURSOR.
/// Eliminates WPF WriteableBitmap copies, airspace clipping lag, and delayed cursor trails.
/// </summary>
public sealed class RemoteVideoHwndHost : HwndHost
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;

    private const int WM_SIZE = 0x0005;
    private const int WM_PAINT = 0x000F;
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_SETCURSOR = 0x0020;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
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
    private const int HTCLIENT = 1;
    private const int IDC_ARROW = 32512;

    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const ushort VK_CANCEL = 0x03;
    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_PAUSE = 0x13;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_HOME = 0x24;
    private const ushort VK_F11 = 0x7A;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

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
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    private readonly Dictionary<ulong, IntPtr> _cursorHandles = new();
    private readonly IntPtr _defaultArrowCursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_ARROW));
    private IntPtr _hwnd;
    private IntPtr _activeCursor;
    private bool _cursorVisible = true;
    private ulong _activeCursorHash;
    private int _heldButtonsMask;
    private bool _ignoreKeyboardInHost;

    public RemoteD3d11VideoRenderer? Renderer { get; private set; }
    public bool IsHardwareRendererReady => Renderer?.IsReady == true;
    public IntPtr HostHwnd => _hwnd;

    public event Action<ushort, ushort>? MouseMoved;
    public event Action<ushort, ushort, RemoteMouseButtonKind, bool>? MouseButtonChanged;
    public event Action<ushort, ushort, short, short>? MouseWheelScrolled;
    public event Action<ushort, ushort, RemoteKeyFlags>? KeyEventReceived;
    public event Action? FullscreenEscapeRequested;
    public event Action? RendererReady;

    public void SetSuppressKeyboardForwarding(bool suppress) => _ignoreKeyboardInHost = suppress;

    public void UpdateCursorShape(RemoteCursorShapeMessage shape)
    {
        if (shape.Width == 0 || shape.Height == 0 || shape.BgraPixels.Length < shape.Width * shape.Height * 4)
            return;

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

    public void UpdateCursorVisibility(bool visible, ulong shapeHash)
    {
        _cursorVisible = visible;
        if (shapeHash != 0 && shapeHash != _activeCursorHash && _cursorHandles.TryGetValue(shapeHash, out IntPtr hCur))
        {
            _activeCursorHash = shapeHash;
            _activeCursor = hCur;
        }
        ApplyCurrentCursorIfHovered();
    }

    private void ApplyCurrentCursorIfHovered()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (!_cursorVisible)
            SetCursor(IntPtr.Zero);
        else if (_activeCursor != IntPtr.Zero)
            SetCursor(_activeCursor);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _hwnd = CreateWindowEx(
            0,
            "Static",
            string.Empty,
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            0, 0, 1280, 720,
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        if (_hwnd != IntPtr.Zero)
        {
            GetClientRect(_hwnd, out var rc);
            int w = Math.Max(64, rc.Right - rc.Left);
            int h = Math.Max(64, rc.Bottom - rc.Top);
            Renderer = RemoteD3d11VideoRenderer.TryCreate(_hwnd, w, h);
            if (Renderer is { IsReady: true })
                RendererReady?.Invoke();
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
        _activeCursor = IntPtr.Zero;

        if (hwnd.Handle != IntPtr.Zero)
            DestroyWindow(hwnd.Handle);
        _hwnd = IntPtr.Zero;
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                handled = true;
                return new IntPtr(1);

            case WM_PAINT:
                ValidateRect(hwnd, IntPtr.Zero);
                Renderer?.RedrawLastFrame();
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
                    if (!_cursorVisible)
                        SetCursor(IntPtr.Zero);
                    else
                        SetCursor(_activeCursor != IntPtr.Zero ? _activeCursor : _defaultArrowCursor);
                    handled = true;
                    return new IntPtr(1);
                }
                break;
            }

            case WM_MOUSEMOVE:
            {
                if (TryMapLParam(lParam, out ushort nx, out ushort ny))
                    MouseMoved?.Invoke(nx, ny);
                handled = true;
                return IntPtr.Zero;
            }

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
                    if (msg == WM_MOUSEWHEEL)
                        MouseWheelScrolled?.Invoke(nx, ny, delta, 0);
                    else
                        MouseWheelScrolled?.Invoke(nx, ny, 0, delta);
                }
                handled = true;
                return IntPtr.Zero;
            }

            case WM_KEYDOWN:
            case WM_KEYUP:
            case WM_SYSKEYDOWN:
            case WM_SYSKEYUP:
            {
                ushort vk = (ushort)(wParam.ToInt64() & 0xFFFF);
                bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
                bool ctrlDown = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
                bool altDown = (GetKeyState(VK_MENU) & 0x8000) != 0;

                if (!isUp && (vk == VK_F11 || (ctrlDown && altDown &&
                    (vk == VK_ESCAPE || vk == VK_HOME || vk == VK_CANCEL || vk == VK_PAUSE || vk == VK_RETURN))))
                {
                    FullscreenEscapeRequested?.Invoke();
                    handled = true;
                    return IntPtr.Zero;
                }

                if (!_ignoreKeyboardInHost)
                {
                    long lp = lParam.ToInt64();
                    ushort scan = (ushort)((lp >> 16) & 0xFF);
                    bool ext = ((lp >> 24) & 1) != 0;
                    var flags = RemoteKeyFlags.None;
                    if (isUp) flags |= RemoteKeyFlags.KeyUp;
                    if (ext) flags |= RemoteKeyFlags.Extended;
                    KeyEventReceived?.Invoke(vk, scan, flags);
                    handled = true;
                    return IntPtr.Zero;
                }
                break;
            }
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
            MouseButtonChanged?.Invoke(nx, ny, button, isDown);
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
