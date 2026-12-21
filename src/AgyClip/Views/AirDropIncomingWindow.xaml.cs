using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Services;
using Forms = System.Windows.Forms;

namespace AgyClip.Views;

/// <summary>
/// Compact pure-2D topmost notification popup displayed at bottom-right when AirDrop files arrive
/// while the AirDrop radar tab is not active or 502Clip is collapsed/hidden in tray.
/// </summary>
public partial class AirDropIncomingWindow : Window
{
    private readonly AirDropIncomingOfferEventArgs _args;
    private readonly AirDropService _airDropService;
    private readonly DispatcherTimer _autoCloseTimer;
    private string? _savedDirectory;
    private bool _finished;

    public string SessionId => _args.Offer.SessionId;

    public AirDropIncomingWindow(
        AirDropIncomingOfferEventArgs args,
        AirDropService airDropService,
        GripPetDefinition? senderPet,
        BitmapSource? senderCustomAvatar)
    {
        InitializeComponent();
        _args = args;
        _airDropService = airDropService;

        if (senderCustomAvatar is not null)
        {
            SenderPetControl.Visibility = Visibility.Collapsed;
            SenderAvatarImage.Source = senderCustomAvatar;
            SenderAvatarImage.Visibility = Visibility.Visible;
        }
        else if (senderPet is not null)
        {
            SenderPetControl.Pet = senderPet;
            SenderPetControl.Visibility = Visibility.Visible;
            SenderAvatarImage.Visibility = Visibility.Collapsed;
        }

        SenderNameText.Text = string.IsNullOrWhiteSpace(args.RemoteIp)
            ? AppLocalization.F("Str_AirDrop_IncomingFromFmt", args.Offer.SenderName)
            : $"{AppLocalization.F("Str_AirDrop_IncomingFromFmt", args.Offer.SenderName)} · {args.RemoteIp}";
        if (args.Offer.IsClipboard)
        {
            var preview = (args.Offer.ClipboardText ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (preview.Length > 64) preview = preview.Substring(0, 64) + "…";
            if (!string.IsNullOrEmpty(preview))
            {
                OfferSummaryText.Text = $"{AppLocalization.T("Str_AirDrop_ClipboardItem")}: {preview}";
            }
            else if (!string.IsNullOrWhiteSpace(args.Offer.ClipboardTitle))
            {
                OfferSummaryText.Text = $"{AppLocalization.T("Str_AirDrop_ClipboardItem")}: {args.Offer.ClipboardTitle!.Trim()}";
            }
            else if (args.Offer.ClipboardFormats?.Any(f =>
                         string.Equals(f.FormatName, "PNG", StringComparison.OrdinalIgnoreCase) ||
                         f.FormatId is 8 or 17) == true)
            {
                OfferSummaryText.Text = AppLocalization.T("Str_AirDrop_ClipImageItem");
            }
            else
            {
                OfferSummaryText.Text = AppLocalization.T("Str_AirDrop_ClipboardItem");
            }
            AcceptAsButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            var firstName = args.Offer.Files.Count > 0 ? Path.GetFileName(args.Offer.Files[0].RelativePath) : string.Empty;
            var summary = AppLocalization.F("Str_AirDrop_FilesCountFmt", args.Offer.FileCount, ClipContentHelper.FormatBytes(args.Offer.TotalBytes));
            OfferSummaryText.Text = string.IsNullOrEmpty(firstName) ? summary : $"{firstName} · {summary}";
        }

        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _autoCloseTimer.Tick += (_, _) => { _autoCloseTimer.Stop(); Close(); };

        _args.Expired += OnOfferExpired;
        Loaded += (_, _) => PositionBottomRight();
        Closed += (_, _) =>
        {
            _autoCloseTimer.Stop();
            _args.Expired -= OnOfferExpired;
            if (!_args.IsCompleted)
                _args.Complete(AirDropOfferDecision.Reject(AppLocalization.T("Str_AirDrop_StatusCanceled")));
        };
    }

    private void PositionBottomRight()
    {
        var wa = SystemParameters.WorkArea;
        Left = Math.Max(wa.Left + 8, wa.Right - ActualWidth - 16);
        Top = Math.Max(wa.Top + 8, wa.Bottom - ActualHeight - 16);
    }

    private void OnOfferExpired(string reason)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_finished) return;
            Close();
        });
    }

    public void UpdateProgress(AirDropTransferProgress p)
    {
        if (_finished) return;
        double pct = Net48Compat.Clamp(p.Progress * 100.0, 0, 100);
        TransferProgressBar.IsIndeterminate = p.TotalBytes <= 0 && p.State == AirDropTransferState.Transferring;
        TransferProgressBar.Value = pct;
        string speed = p.SpeedBytesPerSec > 1 ? $"{ClipContentHelper.FormatBytes((long)p.SpeedBytesPerSec)}/s · " : string.Empty;
        ProgressDetailText.Text = $"{speed}{Math.Round(pct):0}%";
    }

    public void MarkCompleted(AirDropTransferResult result)
    {
        _finished = true;
        _savedDirectory = result.SaveDirectory;
        ActionPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Collapsed;

        if (result.Success)
        {
            OfferSummaryText.Text = result.IsClipboard
                ? AppLocalization.F("Str_AirDrop_IncomingClipDoneFmt", result.PeerName ?? string.Empty)
                : AppLocalization.F("Str_AirDrop_IncomingDoneFmt", result.PeerName ?? string.Empty, Math.Max(1, result.FileCount));
            OpenDirButton.Visibility = !result.IsClipboard && !string.IsNullOrWhiteSpace(_savedDirectory)
                ? Visibility.Visible
                : Visibility.Collapsed;
            DonePanel.Visibility = Visibility.Visible;
            _autoCloseTimer.Start();
        }
        else
        {
            OfferSummaryText.Text = result.Error ?? AppLocalization.T("Str_AirDrop_StatusFailed");
            OpenDirButton.Visibility = Visibility.Collapsed;
            DonePanel.Visibility = Visibility.Visible;
            _autoCloseTimer.Start();
        }
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        if (TrustCheckBox.IsChecked == true)
            _airDropService.TrustDevice(_args.Offer.SenderDeviceId);

        _savedDirectory = _airDropService.GetEffectiveSaveDirectory();
        ActionPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        TransferProgressBar.IsIndeterminate = _args.Offer.IsClipboard || _args.Offer.TotalBytes <= 0;
        ProgressDetailText.Text = AppLocalization.T("Str_AirDrop_BadgeTransferring");
        _args.Complete(AirDropOfferDecision.Accept(_savedDirectory));
    }

    private void AcceptAs_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            SelectedPath = Directory.Exists(_airDropService.GetEffectiveSaveDirectory())
                ? _airDropService.GetEffectiveSaveDirectory()
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dlg.ShowDialog() != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath))
            return;

        if (TrustCheckBox.IsChecked == true)
            _airDropService.TrustDevice(_args.Offer.SenderDeviceId);

        _savedDirectory = dlg.SelectedPath;
        ActionPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        TransferProgressBar.IsIndeterminate = _args.Offer.TotalBytes <= 0;
        ProgressDetailText.Text = AppLocalization.T("Str_AirDrop_BadgeTransferring");
        _args.Complete(AirDropOfferDecision.Accept(_savedDirectory));
    }

    private void Reject_Click(object sender, RoutedEventArgs e)
    {
        _finished = true;
        _args.Complete(AirDropOfferDecision.Reject(AppLocalization.T("Str_AirDrop_StatusRejected")));
        Close();
    }

    private void OpenDir_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_savedDirectory) && Directory.Exists(_savedDirectory))
        {
            try { Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{_savedDirectory}\"", UseShellExecute = true }); }
            catch { }
        }
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (!_args.IsCompleted)
            _args.Complete(AirDropOfferDecision.Reject(AppLocalization.T("Str_AirDrop_StatusCanceled")));
        Close();
    }
}
