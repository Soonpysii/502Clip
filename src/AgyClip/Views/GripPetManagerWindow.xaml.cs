using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Views.Controllers;
using AgyClip.Views.Controls;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;

namespace AgyClip.Views;

/// <summary>
/// Redesigned visual Pet Manager featuring a clean gallery, live 72x72 multi-state preview stage
/// (Idle / React / Drag / Sleep), per-state custom GIF/PNG binding, drag-and-drop import,
/// and instant visual confirmation when copying the AI creation prompt.
/// </summary>
public partial class GripPetManagerWindow : Window
{
    private static readonly SolidColorBrush ActiveBorderBrush = Freeze(Color.FromRgb(255, 107, 0));
    private static readonly SolidColorBrush ActiveBgBrush = Freeze(Color.FromRgb(255, 247, 240));
    private static readonly SolidColorBrush IdleBorderBrush = Freeze(Color.FromRgb(229, 231, 235));
    private static readonly SolidColorBrush IdleBgBrush = Freeze(Color.FromRgb(250, 251, 252));
    private static readonly SolidColorBrush HoverBgBrush = Freeze(Color.FromRgb(243, 244, 248));
    private static readonly SolidColorBrush MutedFgBrush = Freeze(Color.FromRgb(107, 114, 128));
    private static readonly SolidColorBrush PrimaryFgBrush = Freeze(Color.FromRgb(29, 29, 31));
    private static readonly SolidColorBrush DangerFgBrush = Freeze(Color.FromRgb(220, 38, 38));
    private static readonly SolidColorBrush SuccessBgBrush = Freeze(Color.FromRgb(236, 253, 245));
    private static readonly SolidColorBrush SuccessBorderBrush = Freeze(Color.FromRgb(52, 211, 153));
    private static readonly SolidColorBrush SuccessFgBrush = Freeze(Color.FromRgb(4, 120, 87));
    private static readonly SolidColorBrush DropHighlightBorderBrush = Freeze(Color.FromRgb(255, 107, 0));
    private static readonly SolidColorBrush DropHighlightBgBrush = Freeze(Color.FromRgb(255, 249, 244));

    private readonly IGripPetCatalogService _catalog;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IGripPetGrowthService? _growth;
    private readonly AppIconCoordinator? _appIconCoordinator;
    private readonly Action<string>? _onPetSelected;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _copyBtnResetTimer;

    private GripPetDefinition? _activePet;
    private GripPetGrowthSnapshot? _activeSnapshot;
    private GripPetState _selectedPreviewState = GripPetState.Idle;

    private static SolidColorBrush ResolveThemeBrush(string key, SolidColorBrush fallback) =>
        System.Windows.Application.Current?.TryFindResource(key) as SolidColorBrush ?? fallback;

    private static SolidColorBrush ThemeActiveBgBrush => ResolveThemeBrush("BrandOrangeSoftBrush", ActiveBgBrush);
    private static SolidColorBrush ThemeIdleBorderBrush => ResolveThemeBrush("BorderSubtleBrush", IdleBorderBrush);
    private static SolidColorBrush ThemeIdleBgBrush => ResolveThemeBrush("BgStageBrush", IdleBgBrush);
    private static SolidColorBrush ThemeHoverBgBrush => ResolveThemeBrush("BgSubtleHoverBrush", HoverBgBrush);
    private static SolidColorBrush ThemeMutedFgBrush => ResolveThemeBrush("TextSecondaryBrush", MutedFgBrush);
    private static SolidColorBrush ThemePrimaryFgBrush => ResolveThemeBrush("TextPrimaryBrush", PrimaryFgBrush);
    private static SolidColorBrush ThemeSuccessBgBrush => ResolveThemeBrush("SuccessBgBrush", SuccessBgBrush);
    private static SolidColorBrush ThemeSuccessBorderBrush => ResolveThemeBrush("SuccessBrush", SuccessBorderBrush);
    private static SolidColorBrush ThemeSuccessFgBrush => ResolveThemeBrush("SuccessChipInkBrush", SuccessFgBrush);

    public bool Changed { get; private set; }

    public GripPetManagerWindow(
        IGripPetCatalogService catalog,
        IAppSettingsStore settingsStore,
        IGripPetGrowthService? growth = null,
        AppIconCoordinator? appIconCoordinator = null,
        Action<string>? onPetSelected = null)
    {
        InitializeComponent();
        ThemeBridge.ApplyTitleBar(this);
        AppIconCoordinator.ApplyCurrentToWindow(this);
        _catalog = catalog;
        _settingsStore = settingsStore;
        _growth = growth;
        _appIconCoordinator = appIconCoordinator;
        _onPetSelected = onPetSelected;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBanner.Visibility = Visibility.Collapsed;
        };

        _copyBtnResetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _copyBtnResetTimer.Tick += (_, _) => ResetCopyAiPromptButtonVisual();

        Closed += (_, _) =>
        {
            _toastTimer.Stop();
            _copyBtnResetTimer.Stop();
        };

        if (_catalog is GripPetCatalogService concrete)
            concrete.EnsureReferenceAssetsExported();

        RefreshGallery();
    }

    private void RefreshGallery()
    {
        _catalog.ReloadCustomPets();
        var pets = _catalog.GetAllPets();
        _activePet = _catalog.GetActivePet(_settingsStore.Current.GripPetId);
        var activeId = _activePet.Id;

        GalleryCountText.Text = AppLocalization.F("Str_PetMgrCountFmt", pets.Count);

        PetGalleryPanel.Children.Clear();
        foreach (var pet in pets)
        {
            bool isActive = string.Equals(pet.Id, activeId, StringComparison.OrdinalIgnoreCase);
            PetGalleryPanel.Children.Add(BuildPetCard(pet, isActive));
        }

        RefreshStageInspector();
    }

    private void RefreshStageInspector()
    {
        var pet = _activePet;
        if (pet is null) return;

        StagePreview.Pet = pet;
        StagePreview.PreviewState = _selectedPreviewState;
        _activeSnapshot = _growth?.GetSnapshot(pet);
        bool supportsGrowth = _activeSnapshot is { IsSupported: true };

        StageNameText.Text = supportsGrowth ? _activeSnapshot!.DisplayName : GripPetCatalogService.GetLocalizedName(pet);
        StageDescText.Text = string.IsNullOrWhiteSpace(pet.Description)
            ? AppLocalization.T("Str_PetMgrNoDesc")
            : pet.Description;

        StageLevelBadge.Visibility = supportsGrowth ? Visibility.Visible : Visibility.Collapsed;
        RenamePanel.Visibility = supportsGrowth ? Visibility.Visible : Visibility.Collapsed;
        GrowthPanel.Visibility = supportsGrowth ? Visibility.Visible : Visibility.Collapsed;

        if (supportsGrowth && _activeSnapshot is not null)
        {
            StageLevelText.Text = $"Lv.{_activeSnapshot.Level}";
            CustomNameBox.Text = _activeSnapshot.CustomName;
            StageXpText.Text = _activeSnapshot.Level >= GripPetGrowthConstants.MaxLevel
                ? "MAX"
                : $"{Math.Floor(_activeSnapshot.CurrentLevelXp):0} / {Math.Ceiling(_activeSnapshot.NextLevelXp):0} XP";
            StageCountsText.Text = AppLocalization.F(
                "Str_PetMgrStatsFmt",
                _activeSnapshot.FeatureUseCount,
                _activeSnapshot.FeedCount,
                _activeSnapshot.PetCount);
            UpdateXpProgressBarWidth();
            UpdateAppIconButtonVisual(pet, _activeSnapshot);
        }

        int stateCount = pet.GetDefinedStateCount();
        StageSpecText.Text = stateCount > 1
            ? AppLocalization.F("Str_PetMgrSpecMultiFmt", pet.GetResolutionLabel(), stateCount)
            : pet.GetResolutionLabel();

        bool canBindState = !pet.IsBuiltIn && !string.Equals(pet.Mode, "dots", StringComparison.OrdinalIgnoreCase);
        BindStateImageBtn.Visibility = canBindState ? Visibility.Visible : Visibility.Collapsed;

        UpdateStatePillButtons();
    }

    private void UpdateXpProgressBarWidth()
    {
        if (_activeSnapshot is null || !_activeSnapshot.IsSupported)
        {
            XpFillBorder.Width = 0;
            return;
        }
        double trackW = XpTrackBorder.ActualWidth;
        if (trackW <= 0) return;
        double ratio = _activeSnapshot.ProgressRatio;
        XpFillBorder.Width = ratio <= 0 ? 0 : Math.Max(6, trackW * ratio);
    }

    private void XpTrackBorder_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateXpProgressBarWidth();

    private void UpdateAppIconButtonVisual(GripPetDefinition pet, GripPetGrowthSnapshot snap)
    {
        bool isCurrentIcon = !string.IsNullOrWhiteSpace(_settingsStore.Current.AppIconPetId) &&
                             string.Equals(_settingsStore.Current.AppIconPetId, pet.Id, StringComparison.OrdinalIgnoreCase);

        if (isCurrentIcon)
        {
            AppIconActionBtn.IsEnabled = true;
            AppIconActionBtn.Content = AppLocalization.T("Str_BtnAppIconActive");
            AppIconActionBtn.Background = ThemeActiveBgBrush;
            AppIconActionBtn.BorderBrush = ActiveBorderBrush;
            AppIconActionBtn.Foreground = ActiveBorderBrush;
        }
        else if (snap.IsAppIconUnlocked)
        {
            AppIconActionBtn.IsEnabled = true;
            AppIconActionBtn.Content = AppLocalization.T("Str_BtnSetAppIcon");
            AppIconActionBtn.ClearValue(BackgroundProperty);
            AppIconActionBtn.ClearValue(BorderBrushProperty);
            AppIconActionBtn.ClearValue(ForegroundProperty);
        }
        else
        {
            AppIconActionBtn.IsEnabled = false;
            AppIconActionBtn.Content = AppLocalization.F("Str_BtnAppIconLockedFmt", GripPetGrowthConstants.AppIconUnlockLevel);
            AppIconActionBtn.ClearValue(BackgroundProperty);
            AppIconActionBtn.ClearValue(BorderBrushProperty);
            AppIconActionBtn.ClearValue(ForegroundProperty);
        }
    }

    private void SaveCustomName_Click(object sender, RoutedEventArgs e) => CommitCustomName();

    private void CustomNameBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitCustomName();
        }
    }

    private void CommitCustomName()
    {
        if (_activePet is null || _growth is null || !GripPetGrowthService.IsGrowthSupported(_activePet)) return;
        var input = CustomNameBox.Text?.Trim();
        _growth.SetCustomName(_activePet.Id, input);
        Changed = true;
        RefreshGallery();
        ShowToast(string.IsNullOrWhiteSpace(input)
            ? AppLocalization.T("Str_PetMgrRenameRestoredToast")
            : AppLocalization.F("Str_PetMgrRenameSavedToast", _growth.GetDisplayName(_activePet)));
    }

    private void AppIconAction_Click(object sender, RoutedEventArgs e)
    {
        if (_activePet is null || _appIconCoordinator is null) return;
        bool isCurrentIcon = !string.IsNullOrWhiteSpace(_settingsStore.Current.AppIconPetId) &&
                             string.Equals(_settingsStore.Current.AppIconPetId, _activePet.Id, StringComparison.OrdinalIgnoreCase);

        if (_appIconCoordinator.TrySetAppIconPet(isCurrentIcon ? null : _activePet.Id, out var msg))
        {
            Changed = true;
            RefreshGallery();
            if (!string.IsNullOrWhiteSpace(msg))
                ShowToast(msg!);
        }
        else if (!string.IsNullOrWhiteSpace(msg))
        {
            ShowToast(msg!);
        }
    }

    private void UpdateStatePillButtons()
    {
        ApplyStatePillStyle(StateBtnIdle, _selectedPreviewState == GripPetState.Idle);
        ApplyStatePillStyle(StateBtnReact, _selectedPreviewState == GripPetState.React);
        ApplyStatePillStyle(StateBtnDrag, _selectedPreviewState == GripPetState.Drag);
        ApplyStatePillStyle(StateBtnSleep, _selectedPreviewState == GripPetState.Sleep);
        ApplyStatePillStyle(StateBtnFeed, _selectedPreviewState == GripPetState.Feed);
        ApplyStatePillStyle(StateBtnPet, _selectedPreviewState == GripPetState.Pet);
        ApplyStatePillStyle(StateBtnHungry, _selectedPreviewState == GripPetState.Hungry);

        StageStateHintText.Text = _selectedPreviewState switch
        {
            GripPetState.React => AppLocalization.T("Str_PetStateHintReact"),
            GripPetState.Drag => AppLocalization.T("Str_PetStateHintDrag"),
            GripPetState.Sleep => AppLocalization.T("Str_PetStateHintSleep"),
            GripPetState.Feed => AppLocalization.T("Str_PetStateHintFeed"),
            GripPetState.Pet => AppLocalization.T("Str_PetStateHintPet"),
            GripPetState.Hungry => AppLocalization.T("Str_PetStateHintHungry"),
            _ => AppLocalization.T("Str_PetStateHintIdle")
        };
    }

    private static void ApplyStatePillStyle(System.Windows.Controls.Button btn, bool active)
    {
        btn.Cursor = Cursors.Hand;
        btn.FontSize = 11.5;
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        btn.Background = active ? ThemeActiveBgBrush : ThemeIdleBgBrush;
        btn.Foreground = active ? ActiveBorderBrush : ThemeMutedFgBrush;
        btn.BorderBrush = active ? ActiveBorderBrush : ThemeIdleBorderBrush;
        btn.BorderThickness = new Thickness(active ? 1.4 : 1.0);
        btn.Padding = new Thickness(0);

        var tpl = new ControlTemplate(typeof(System.Windows.Controls.Button));
        var bdFactory = new FrameworkElementFactory(typeof(Border));
        bdFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        bdFactory.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bdFactory.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bdFactory.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });

        var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        cpFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        cpFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        bdFactory.AppendChild(cpFactory);
        tpl.VisualTree = bdFactory;
        btn.Template = tpl;
    }

    private Border BuildPetCard(GripPetDefinition pet, bool isActive)
    {
        var card = new Border
        {
            Width = 104,
            Height = 106,
            Margin = new Thickness(0, 0, 10, 10),
            Padding = new Thickness(6, 8, 6, 7),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(isActive ? 1.8 : 1.0),
            BorderBrush = isActive ? ActiveBorderBrush : ThemeIdleBorderBrush,
            Background = isActive ? ThemeActiveBgBrush : ThemeIdleBgBrush,
            Cursor = Cursors.Hand
        };

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(50) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var preview = new GripPetControl
        {
            Pet = pet,
            PetSize = 42,
            IsHorizontalGrip = false,
            AlwaysAnimate = true,
            PreviewState = GripPetState.Idle,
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
                    if (string.Equals(_settingsStore.Current.AppIconPetId, pet.Id, StringComparison.OrdinalIgnoreCase))
                        _appIconCoordinator?.TrySetAppIconPet(null, out string? _);
                    if (string.Equals(_settingsStore.Current.GripPetId, pet.Id, StringComparison.OrdinalIgnoreCase))
                        ActivatePet("elec-mouse");
                    else
                    {
                        Changed = true;
                        RefreshGallery();
                    }
                    ShowToast(AppLocalization.T("Str_PetMgrDeletedToast"));
                }
            };
            Grid.SetRow(delBtn, 0);
            grid.Children.Add(delBtn);
        }

        var snap = _growth?.GetSnapshot(pet);
        bool supportsGrowth = snap is { IsSupported: true };
        bool isAppIcon = !string.IsNullOrWhiteSpace(_settingsStore.Current.AppIconPetId) &&
                         string.Equals(_settingsStore.Current.AppIconPetId, pet.Id, StringComparison.OrdinalIgnoreCase);

        var nameText = new TextBlock
        {
            Text = supportsGrowth ? snap!.DisplayName : GripPetCatalogService.GetLocalizedName(pet),
            FontSize = 12,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Medium,
            Foreground = ThemePrimaryFgBrush,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 4, 0, 2)
        };
        Grid.SetRow(nameText, 1);
        grid.Children.Add(nameText);

        string badgeLabel;
        if (supportsGrowth && snap is not null)
        {
            string lvPart = isAppIcon ? $"★ Lv.{snap.Level}" : $"Lv.{snap.Level}";
            badgeLabel = isActive ? $"{AppLocalization.T("Str_PetMgrBadgeActive")} · {lvPart}" : lvPart;
        }
        else
        {
            badgeLabel = isActive
                ? AppLocalization.T("Str_PetMgrBadgeActive")
                : (pet.IsBuiltIn ? pet.GetResolutionLabel() : AppLocalization.T("Str_PetMgrBadgeCustom"));
        }

        var badgeText = new TextBlock
        {
            Text = badgeLabel,
            FontSize = 10,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = isActive ? ActiveBorderBrush : ThemeMutedFgBrush,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };
        Grid.SetRow(badgeText, 2);
        grid.Children.Add(badgeText);

        card.Child = grid;
        card.MouseEnter += (_, _) => { if (!isActive) card.Background = ThemeHoverBgBrush; };
        card.MouseLeave += (_, _) => { if (!isActive) card.Background = ThemeIdleBgBrush; };
        card.MouseLeftButtonUp += (_, _) => ActivatePet(pet.Id);
        return card;
    }

    private void ActivatePet(string petId)
    {
        _settingsStore.Update(s => s.GripPetId = petId);
        _growth?.ApplyDecayIfNeeded(petId);
        Changed = true;
        _onPetSelected?.Invoke(petId);
        var active = _catalog.GetActivePet(petId);
        var displayName = _growth?.GetDisplayName(active) ?? GripPetCatalogService.GetLocalizedName(active);
        ShowToast(AppLocalization.F("Str_ToastPetSwitched", displayName));
        RefreshGallery();
    }

    private void StatePreview_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string tag } && GripPetStateNames.TryParse(tag, out var st))
        {
            _selectedPreviewState = st;
            StagePreview.PreviewState = st;
            UpdateStatePillButtons();
        }
    }

    private void BindStateImage_Click(object sender, RoutedEventArgs e)
    {
        if (_activePet is null || _activePet.IsBuiltIn) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = AppLocalization.T("Str_BtnBindStateImage"),
            Filter = AppLocalization.T("Str_PetImageImportFilter")
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            _catalog.SetCustomPetStateImage(_activePet.Id, _selectedPreviewState, dlg.FileName);
            Changed = true;
            _onPetSelected?.Invoke(_activePet.Id);
            RefreshGallery();
            ShowToast(AppLocalization.T("Str_PetMgrStateBoundToast"));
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
            ShowToast(AppLocalization.F("Str_MsgPetImportSuccess", GripPetCatalogService.GetLocalizedName(imported)));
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
        var prompt = GripPetCatalogService.BuildAiPromptTemplate();
        var hwnd = new WindowInteropHelper(this).Handle;
        bool copied = Win32Clipboard.WriteUnicodeText(hwnd, prompt) || TryWriteClipboardWithRetry(prompt);
        if (copied)
        {
            CopyAiPromptBtn.Content = AppLocalization.T("Str_BtnCopyPetSkillDone");
            CopyAiPromptBtn.Background = ThemeSuccessBgBrush;
            CopyAiPromptBtn.BorderBrush = ThemeSuccessBorderBrush;
            CopyAiPromptBtn.Foreground = ThemeSuccessFgBrush;
            _copyBtnResetTimer.Stop();
            _copyBtnResetTimer.Start();

            ShowToast(AppLocalization.T("Str_PetMgrAiPromptCopied"));
        }
        else
        {
            System.Windows.MessageBox.Show(
                this,
                AppLocalization.T("Str_PetMgrAiPromptCopyFailed"),
                AppLocalization.T("Str_ErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private static bool TryWriteClipboardWithRetry(string text)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                System.Windows.Forms.Clipboard.SetText(text, System.Windows.Forms.TextDataFormat.UnicodeText);
                return true;
            }
            catch
            {
                System.Threading.Thread.Sleep(45);
            }
        }
        return false;
    }

    private void ResetCopyAiPromptButtonVisual()
    {
        _copyBtnResetTimer.Stop();
        CopyAiPromptBtn.SetResourceReference(ContentProperty, "Str_BtnCopyPetSkill");
        CopyAiPromptBtn.ClearValue(BackgroundProperty);
        CopyAiPromptBtn.ClearValue(BorderBrushProperty);
        CopyAiPromptBtn.ClearValue(ForegroundProperty);
    }

    private void ShowToast(string message)
    {
        ToastText.Text = "✓  " + message;
        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        bool canDrop = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop);
        e.Effects = canDrop ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.None;
        if (canDrop)
        {
            DropBarBorder.BorderBrush = DropHighlightBorderBrush;
            DropBarBorder.Background = ThemeActiveBgBrush;
        }
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        ResetDropBarVisual();
    }

    private void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        ResetDropBarVisual();
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files && files.Length > 0)
            TryImportPath(files[0]);
    }

    private void ResetDropBarVisual()
    {
        DropBarBorder.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
        DropBarBorder.SetResourceReference(Border.BackgroundProperty, "BgCardBrush");
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
