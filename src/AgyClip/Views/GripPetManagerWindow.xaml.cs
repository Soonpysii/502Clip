using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Views.Controls;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;

namespace AgyClip.Views;

/// <summary>
/// Dedicated visual Pet Manager allowing users to browse live-animated built-in &amp; custom pets,
/// drag-and-drop or pick GIF/PNG/JPG images with clear guidance, open seeded reference assets,
/// or copy an AI creation prompt for the standalone .502pet format.
/// </summary>
public partial class GripPetManagerWindow : Window
{
    private static readonly SolidColorBrush ActiveBorderBrush = Freeze(Color.FromRgb(255, 107, 0));
    private static readonly SolidColorBrush ActiveBgBrush = Freeze(Color.FromRgb(255, 248, 242));
    private static readonly SolidColorBrush IdleBorderBrush = Freeze(Color.FromRgb(229, 229, 234));
    private static readonly SolidColorBrush IdleBgBrush = Freeze(Color.FromRgb(250, 250, 252));
    private static readonly SolidColorBrush HoverBgBrush = Freeze(Color.FromRgb(242, 244, 248));
    private static readonly SolidColorBrush MutedFgBrush = Freeze(Color.FromRgb(110, 110, 115));
    private static readonly SolidColorBrush PrimaryFgBrush = Freeze(Color.FromRgb(29, 29, 31));
    private static readonly SolidColorBrush DangerFgBrush = Freeze(Color.FromRgb(220, 38, 38));

    private readonly IGripPetCatalogService _catalog;
    private readonly IAppSettingsStore _settingsStore;
    private readonly Action<string>? _onPetSelected;

    public bool Changed { get; private set; }

    public GripPetManagerWindow(
        IGripPetCatalogService catalog,
        IAppSettingsStore settingsStore,
        Action<string>? onPetSelected = null)
    {
        InitializeComponent();
        _catalog = catalog;
        _settingsStore = settingsStore;
        _onPetSelected = onPetSelected;

        if (_catalog is GripPetCatalogService concrete)
            concrete.EnsureReferenceAssetsExported();

        RefreshGallery();
    }

    private void RefreshGallery()
    {
        _catalog.ReloadCustomPets();
        var pets = _catalog.GetAllPets();
        var activeId = _catalog.GetActivePet(_settingsStore.Current.GripPetId).Id;

        PetGalleryPanel.Children.Clear();
        foreach (var pet in pets)
        {
            bool isActive = string.Equals(pet.Id, activeId, StringComparison.OrdinalIgnoreCase);
            PetGalleryPanel.Children.Add(BuildPetCard(pet, isActive));
        }
    }

    private Border BuildPetCard(GripPetDefinition pet, bool isActive)
    {
        var card = new Border
        {
            Width = 108,
            Height = 98,
            Margin = new Thickness(0, 0, 8, 8),
            Padding = new Thickness(6, 8, 6, 6),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(isActive ? 1.8 : 1.0),
            BorderBrush = isActive ? ActiveBorderBrush : IdleBorderBrush,
            Background = isActive ? ActiveBgBrush : IdleBgBrush,
            Cursor = Cursors.Hand
        };

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var preview = new GripPetControl
        {
            Pet = pet,
            PetSize = 38,
            IsHorizontalGrip = false,
            AlwaysAnimate = true,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetRow(preview, 0);
        grid.Children.Add(preview);

        if (!pet.IsBuiltIn)
        {
            var delBtn = new System.Windows.Controls.Button
            {
                Content = "×",
                Width = 18,
                Height = 18,
                FontSize = 12,
                Foreground = DangerFgBrush,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Cursor = Cursors.Hand,
                ToolTip = AppLocalization.T("Str_BtnDeletePet")
            };
            delBtn.Click += (_, e) =>
            {
                e.Handled = true;
                if (_catalog.DeleteCustomPet(pet.Id))
                {
                    if (string.Equals(_settingsStore.Current.GripPetId, pet.Id, StringComparison.OrdinalIgnoreCase))
                        ActivatePet("elec-mouse");
                    else
                    {
                        Changed = true;
                        RefreshGallery();
                    }
                }
            };
            Grid.SetRow(delBtn, 0);
            grid.Children.Add(delBtn);
        }

        var nameText = new TextBlock
        {
            Text = GripPetCatalogService.GetLocalizedName(pet),
            FontSize = 12,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Medium,
            Foreground = PrimaryFgBrush,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 3, 0, 1)
        };
        Grid.SetRow(nameText, 1);
        grid.Children.Add(nameText);

        var badgeText = new TextBlock
        {
            Text = isActive
                ? AppLocalization.T("Str_PetMgrBadgeActive")
                : AppLocalization.T(pet.IsBuiltIn ? "Str_PetMgrBadgeBuiltIn" : "Str_PetMgrBadgeCustom"),
            FontSize = 10,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = isActive ? ActiveBorderBrush : MutedFgBrush,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };
        Grid.SetRow(badgeText, 2);
        grid.Children.Add(badgeText);

        card.Child = grid;
        card.MouseEnter += (_, _) =>
        {
            if (!isActive) card.Background = HoverBgBrush;
        };
        card.MouseLeave += (_, _) =>
        {
            if (!isActive) card.Background = IdleBgBrush;
        };
        card.MouseLeftButtonUp += (_, _) => ActivatePet(pet.Id);
        return card;
    }

    private void ActivatePet(string petId)
    {
        _settingsStore.Update(s => s.GripPetId = petId);
        Changed = true;
        _onPetSelected?.Invoke(petId);
        var active = _catalog.GetActivePet(petId);
        StatusText.Text = AppLocalization.F("Str_ToastPetSwitched", GripPetCatalogService.GetLocalizedName(active));
        RefreshGallery();
    }

    private void ImportImagePet_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = AppLocalization.T("Str_BtnImportImagePet"),
            Filter = AppLocalization.T("Str_PetImageImportFilter")
        };
        if (dlg.ShowDialog(this) == true)
            TryImportPath(dlg.FileName);
    }

    private void Import502Pet_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = AppLocalization.T("Str_BtnImportPet"),
            Filter = AppLocalization.T("Str_Pet502ImportFilter")
        };
        if (dlg.ShowDialog(this) == true)
            TryImportPath(dlg.FileName);
    }

    private void TryImportPath(string filePath)
    {
        try
        {
            var imported = _catalog.ImportFromFile(filePath);
            ActivatePet(imported.Id);
            StatusText.Text = AppLocalization.F("Str_MsgPetImportSuccess", GripPetCatalogService.GetLocalizedName(imported));
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                this,
                AppLocalization.F("Str_MsgPetImportFailed", ex.Message),
                AppLocalization.T("Str_ErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OpenPetsDir_Click(object sender, RoutedEventArgs e)
    {
        if (_catalog is GripPetCatalogService concrete)
            concrete.EnsureReferenceAssetsExported();
        Directory.CreateDirectory(_catalog.PetsDirectory);
        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{_catalog.PetsDirectory}\"", UseShellExecute = true });
    }

    private void CopyAiPrompt_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(GripPetCatalogService.BuildAiPromptTemplate());
            StatusText.Text = AppLocalization.T("Str_PetMgrAiPromptCopied");
        }
        catch { }
    }

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            TryImportPath(files[0]);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
