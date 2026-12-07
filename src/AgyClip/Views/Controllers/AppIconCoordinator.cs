using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Views.Controls;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Dynamically switches 502Clip's runtime application icon (system tray + all WPF window titlebar/taskbar icons)
/// to an unlocked Lv.5+ desktop pet sprite, or restores the official 502Clip icon.
/// </summary>
public sealed class AppIconCoordinator
{
    private const string DefaultIconPackUri = "pack://application:,,,/Resources/502Clip.ico";

    private readonly IGripPetCatalogService _catalog;
    private readonly IGripPetGrowthService _growth;
    private readonly IAppSettingsStore _settingsStore;
    private TrayIconController? _trayController;
    private ImageSource? _currentWpfIcon;

    public static AppIconCoordinator? Current { get; private set; }

    public ImageSource? CurrentWpfIcon => _currentWpfIcon;

    public AppIconCoordinator(
        IGripPetCatalogService catalog,
        IGripPetGrowthService growth,
        IAppSettingsStore settingsStore)
    {
        _catalog = catalog;
        _growth = growth;
        _settingsStore = settingsStore;
        Current = this;
        _growth.ProfileChanged += (_, _) => DispatchSyncTooltipIfCustomIcon();
    }

    public void AttachTrayController(TrayIconController trayController)
    {
        _trayController = trayController;
        SyncFromSettings();
    }

    public static void ApplyCurrentToWindow(Window window)
    {
        if (window is null) return;
        var icon = Current?._currentWpfIcon;
        if (icon is not null)
            window.Icon = icon;
    }

    public bool TrySetAppIconPet(string? petId, out string? feedbackMessage)
    {
        if (string.IsNullOrWhiteSpace(petId))
        {
            _settingsStore.Update(s => s.AppIconPetId = null);
            SyncFromSettings();
            feedbackMessage = AppLocalization.T("Str_ToastAppIconRestored");
            return true;
        }

        var pet = _catalog.GetAllPets().FirstOrDefault(p => string.Equals(p.Id, petId, StringComparison.OrdinalIgnoreCase));
        if (pet is null || !GripPetGrowthService.IsGrowthSupported(pet))
        {
            feedbackMessage = AppLocalization.T("Str_ToastAppIconRestored");
            return false;
        }

        if (!_growth.IsAppIconUnlocked(pet.Id))
        {
            feedbackMessage = AppLocalization.F("Str_AppIconLockedHintFmt", GripPetGrowthConstants.AppIconUnlockLevel);
            return false;
        }

        _settingsStore.Update(s => s.AppIconPetId = pet.Id);
        SyncFromSettings();
        feedbackMessage = AppLocalization.F("Str_ToastAppIconSwitched", _growth.GetDisplayName(pet));
        return true;
    }

    public void SyncFromSettings()
    {
        var desiredId = _settingsStore.Current.AppIconPetId;
        if (!string.IsNullOrWhiteSpace(desiredId))
        {
            var pet = _catalog.GetAllPets().FirstOrDefault(p => string.Equals(p.Id, desiredId, StringComparison.OrdinalIgnoreCase));
            if (pet is not null && GripPetGrowthService.IsGrowthSupported(pet) && _growth.IsAppIconUnlocked(pet.Id))
            {
                var frames = GripPetRenderer.RenderFrames(pet);
                if (frames.Count > 0)
                {
                    var sprite = frames[0].Image;
                    bool isPixel = string.Equals(pet.Mode, "pixel", StringComparison.OrdinalIgnoreCase);
                    _currentWpfIcon = sprite;
                    ApplyWpfIconToAllOpenWindows(sprite);

                    var trayIcon = CreateTrayIconFromBitmapSource(sprite, isPixel);
                    _trayController?.SetCustomIcon(trayIcon, _growth.GetDisplayName(pet));
                    return;
                }
            }
        }

        // Restore default official 502Clip icon
        var defaultImg = LoadDefaultWpfIcon();
        _currentWpfIcon = defaultImg;
        if (defaultImg is not null)
            ApplyWpfIconToAllOpenWindows(defaultImg);
        _trayController?.SetCustomIcon(null);
    }

    private void DispatchSyncTooltipIfCustomIcon()
    {
        if (string.IsNullOrWhiteSpace(_settingsStore.Current.AppIconPetId))
            return;

        var app = System.Windows.Application.Current;
        if (app is null) return;
        if (app.Dispatcher.CheckAccess()) SyncFromSettings();
        else app.Dispatcher.BeginInvoke(SyncFromSettings);
    }

    private static void ApplyWpfIconToAllOpenWindows(ImageSource icon)
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;
        foreach (Window win in app.Windows)
        {
            try { win.Icon = icon; }
            catch { /* Window may be closing */ }
        }
    }

    private static BitmapFrame? LoadDefaultWpfIcon()
    {
        try
        {
            var frame = BitmapFrame.Create(new Uri(DefaultIconPackUri, UriKind.Absolute));
            if (frame.CanFreeze) frame.Freeze();
            return frame;
        }
        catch
        {
            return null;
        }
    }

    public static Icon? CreateTrayIconFromBitmapSource(BitmapSource source, bool isPixelArt)
    {
        try
        {
            // Encode BitmapSource to PNG in memory, decode into GDI+ Bitmap, scale cleanly to 32x32
            using var ms = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            encoder.Save(ms);
            ms.Position = 0;

            using var raw = new Bitmap(ms);
            using var resized = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(resized))
            {
                g.Clear(System.Drawing.Color.Transparent);
                g.InterpolationMode = isPixelArt ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = isPixelArt ? PixelOffsetMode.Half : PixelOffsetMode.HighQuality;
                g.SmoothingMode = isPixelArt ? SmoothingMode.None : SmoothingMode.AntiAlias;
                g.DrawImage(raw, new Rectangle(0, 0, 32, 32));
            }

            return Win32CursorHelper.CreateTrueAlphaIconFromBitmap(resized);
        }
        catch
        {
            return null;
        }
    }
}
