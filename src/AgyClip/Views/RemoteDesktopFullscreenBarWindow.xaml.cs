using System.Windows;
using System.Windows.Controls;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.Views;

/// <summary>
/// Owned pure-2D floating top bar shown during fullscreen remote desktop sessions.
/// Renders cleanly above the DirectX HwndHost SwapChain without WPF airspace clipping.
/// </summary>
public partial class RemoteDesktopFullscreenBarWindow : Window
{
    private readonly Action<int> _onSelectDisplay;
    private readonly Action _onExitFullscreen;
    private readonly Action _onDisconnect;
    private bool _isLoading;

    public bool IsPinned => PinToggle.IsChecked == true;

    public RemoteDesktopFullscreenBarWindow(
        string hostName,
        Action<int> onSelectDisplay,
        Action onExitFullscreen,
        Action onDisconnect)
    {
        InitializeComponent();
        HostNameText.Text = hostName;
        _onSelectDisplay = onSelectDisplay;
        _onExitFullscreen = onExitFullscreen;
        _onDisconnect = onDisconnect;
    }

    public void UpdateDisplays(RemoteDisplayTopologyPayload topo)
    {
        _isLoading = true;
        try
        {
            DisplayComboBox.Items.Clear();
            foreach (var d in topo.Displays)
            {
                string label = d.IsPrimary
                    ? AppLocalization.F("Str_Remote_DisplayPrimaryFmt", d.Index + 1, d.Width, d.Height)
                    : AppLocalization.F("Str_Remote_DisplaySecondaryFmt", d.Index + 1, d.Width, d.Height);
                DisplayComboBox.Items.Add(new ComboBoxItem { Content = label, Tag = d.Index });
            }
            if (topo.SelectedIndex >= 0 && topo.SelectedIndex < DisplayComboBox.Items.Count)
                DisplayComboBox.SelectedIndex = topo.SelectedIndex;
            else if (DisplayComboBox.Items.Count > 0)
                DisplayComboBox.SelectedIndex = 0;

            DisplayComboBox.Visibility = topo.Displays.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _isLoading = false;
        }
    }

    public void UpdateTelemetry(string text) => TelemetryText.Text = text;

    public void CenterOnMonitor(Rect monitorDipBounds)
    {
        UpdateLayout();
        double w = ActualWidth > 0 ? ActualWidth : 420;
        Left = monitorDipBounds.Left + Math.Max(0, (monitorDipBounds.Width - w) / 2.0);
        Top = monitorDipBounds.Top;
    }

    private void DisplayComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;
        if (DisplayComboBox.SelectedItem is ComboBoxItem { Tag: int idx })
            _onSelectDisplay(idx);
    }

    private void ExitFullscreen_Click(object sender, RoutedEventArgs e) => _onExitFullscreen();
    private void Disconnect_Click(object sender, RoutedEventArgs e) => _onDisconnect();
}
