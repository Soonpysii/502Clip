using System.Windows;
using System.Windows.Media.Imaging;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.Views;

public partial class RemoteDesktopIncomingWindow : Window
{
    private readonly RemoteIncomingAuthEventArgs _args;

    public RemoteDesktopIncomingWindow(
        RemoteIncomingAuthEventArgs args,
        GripPetDefinition? builtInPet,
        BitmapSource? customAvatar)
    {
        InitializeComponent();
        _args = args;

        SenderNameText.Text = string.IsNullOrWhiteSpace(args.RemoteIp)
            ? args.Request.ViewerName
            : $"{args.Request.ViewerName} ({args.RemoteIp})";

        RequestDescText.Text = AppLocalization.T(
            args.Request.RequestedPermission == RemoteAccessPermission.ViewOnly
                ? "Str_Remote_IncomingViewDesc"
                : "Str_Remote_IncomingControlDesc");

        if (customAvatar is not null)
        {
            SenderPetControl.Visibility = Visibility.Collapsed;
            SenderAvatarImage.Source = customAvatar;
            SenderAvatarImage.Visibility = Visibility.Visible;
        }
        else if (builtInPet is not null)
        {
            SenderPetControl.Pet = builtInPet;
        }

        _args.Expired += _ => Dispatcher.BeginInvoke(() => { try { Close(); } catch { } });
        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            if (!_args.IsCompleted)
                _args.Complete(RemoteAuthDecision.Deny("Rejected"));
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - ActualWidth - 18;
        Top = wa.Bottom - ActualHeight - 18;
    }

    private void AllowControl_Click(object sender, RoutedEventArgs e)
    {
        _args.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));
        Close();
    }

    private void AllowView_Click(object sender, RoutedEventArgs e)
    {
        _args.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.ViewOnly));
        Close();
    }

    private void Reject_Click(object sender, RoutedEventArgs e)
    {
        _args.Complete(RemoteAuthDecision.Deny("Rejected"));
        Close();
    }
}
