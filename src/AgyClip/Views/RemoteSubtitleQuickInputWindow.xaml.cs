using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using AgyClip.Native;
using AgyClip.Services;

namespace AgyClip.Views;

/// <summary>
/// Persistent pure-2D floating input bar for continuous live text subtitles.
/// Stays open and clears the input box after each send so users can chat smoothly without reopening;
/// closes explicitly via Esc or the × button, and supports pure-Win32 drag positioning (zero DragMove).
/// </summary>
public partial class RemoteSubtitleQuickInputWindow : Window
{
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private static readonly IntPtr HTCAPTION = new(2);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private readonly Action<string> _onSend;
    private readonly bool _excludeFromCapture;
    private bool _closing;

    public RemoteSubtitleQuickInputWindow(Action<string> onSend, bool excludeFromCapture = false, Window? owner = null)
    {
        InitializeComponent();
        _onSend = onSend;
        _excludeFromCapture = excludeFromCapture;
        if (owner is not null)
            Owner = owner;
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
            PositionNearBottomCenter();
            FocusInput();
        };
    }

    private void PositionNearBottomCenter()
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (Owner is { IsVisible: true } owner && owner.ActualWidth > 0 && owner.ActualHeight > 0)
        {
            double ownerLeft = owner.WindowState == WindowState.Maximized ? SystemParameters.WorkArea.Left : owner.Left;
            double ownerTop = owner.WindowState == WindowState.Maximized ? SystemParameters.WorkArea.Top : owner.Top;
            Left = ownerLeft + Math.Max(0, (owner.ActualWidth - w) / 2.0);
            Top = Math.Max(ownerTop + 48, ownerTop + owner.ActualHeight - h - 118);
            return;
        }

        var work = SystemParameters.WorkArea;
        Left = work.Left + Math.Max(0, (work.Width - w) / 2.0);
        Top = Math.Max(work.Top + 48, work.Bottom - h - 128);
    }

    public void FocusInput()
    {
        if (_closing) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetForegroundWindow(hwnd);
        Activate();
        SubtitleTextBox.Focus();
        Keyboard.Focus(SubtitleTextBox);
    }

    public string InputText
    {
        get => SubtitleTextBox.Text;
        set
        {
            SubtitleTextBox.Text = value ?? string.Empty;
            SyncPlaceholderVisibility();
        }
    }

    public void CommitCurrentText()
    {
        string text = (SubtitleTextBox.Text ?? string.Empty).Trim();
        if (text.Length > 0)
            _onSend(text);
        SubtitleTextBox.Clear();
        SyncPlaceholderVisibility();
        SubtitleTextBox.Focus();
    }

    private void SubtitleTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        SyncPlaceholderVisibility();

    private void SyncPlaceholderVisibility()
    {
        PlaceholderText.Visibility = string.IsNullOrEmpty(SubtitleTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseSafe();
        }
    }

    private void SubtitleTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitCurrentText();
        }
    }

    private void Send_Click(object sender, RoutedEventArgs e) => CommitCurrentText();

    private void Close_Click(object sender, RoutedEventArgs e) => CloseSafe();

    private void DragBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        ReleaseCapture();
        SendMessage(hwnd, WM_NCLBUTTONDOWN, HTCAPTION, IntPtr.Zero);
    }

    private void CloseSafe()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); } catch { }
    }
}
