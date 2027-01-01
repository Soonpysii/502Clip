using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using AgyClip.Native;
using AgyClip.Services;

namespace AgyClip.Views;

/// <summary>
/// Minimal pure-2D floating input bar so users without a microphone can type directly into the shared live subtitle bar.
/// </summary>
public partial class RemoteSubtitleQuickInputWindow : Window
{
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private readonly Action<string> _onSend;
    private readonly bool _excludeFromCapture;
    private bool _closing;

    public RemoteSubtitleQuickInputWindow(Action<string> onSend, bool excludeFromCapture = false, Window? owner = null)
    {
        InitializeComponent();
        _onSend = onSend;
        _excludeFromCapture = excludeFromCapture;
        if (owner is not null)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        SubtitleTextBox.ToolTip = AppLocalization.T("Str_Remote_SubQuickInputHint");
        SourceInitialized += (_, _) =>
        {
            if (_excludeFromCapture)
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                    Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, true);
            }
        };
        Loaded += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                SetForegroundWindow(hwnd);
            Activate();
            SubtitleTextBox.Focus();
        };
        Deactivated += (_, _) =>
        {
            if (IsLoaded)
                CloseSafe();
        };
    }

    private void SubtitleTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseSafe();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitAndClose();
        }
    }

    private void Send_Click(object sender, RoutedEventArgs e) => CommitAndClose();

    private void CommitAndClose()
    {
        string text = (SubtitleTextBox.Text ?? string.Empty).Trim();
        if (text.Length > 0)
            _onSend(text);
        CloseSafe();
    }

    private void CloseSafe()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); } catch { }
    }
}
