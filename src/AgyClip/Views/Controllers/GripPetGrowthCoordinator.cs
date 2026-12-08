using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.ViewModels;
using AgyClip.Views.Controls;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Connects GripPetActivityBus events to IGripPetGrowthService so feature use, feeding, and petting
/// award weighted XP to the currently active pet, applies gentle lazy decay on wakeup, and notifies on level-up.
/// </summary>
public sealed class GripPetGrowthCoordinator : IDisposable
{
    private readonly IGripPetCatalogService _catalog;
    private readonly IGripPetGrowthService _growth;
    private readonly IAppSettingsStore _settingsStore;
    private readonly MainViewModel _viewModel;
    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _showSoftToast;
    private readonly Action<string>? _showPersistentSoftToast;
    private readonly Action? _clearSoftToast;
    private bool _isShowingMilestoneToast;
    private bool _disposed;

    public GripPetGrowthCoordinator(
        IGripPetCatalogService catalog,
        IGripPetGrowthService growth,
        IAppSettingsStore settingsStore,
        MainViewModel viewModel,
        Dispatcher dispatcher,
        Action<string> showSoftToast,
        Action<string>? showPersistentSoftToast = null,
        Action? clearSoftToast = null)
    {
        _catalog = catalog;
        _growth = growth;
        _settingsStore = settingsStore;
        _viewModel = viewModel;
        _dispatcher = dispatcher;
        _showSoftToast = showSoftToast;
        _showPersistentSoftToast = showPersistentSoftToast;
        _clearSoftToast = clearSoftToast;

        _growth.ApplyDecayIfNeeded(_settingsStore.Current.GripPetId);
        _viewModel.RefreshActiveGripPetLevel();

        GripPetActivityBus.StateTriggered += OnBusStateTriggered;
        GripPetActivityBus.GlowTriggered += OnBusGlowTriggered;
        GripPetActivityBus.MilestoneHoldReleased += OnMilestoneHoldReleased;
        _growth.PetLevelUp += OnPetLevelUp;
        _growth.ProfileChanged += OnProfileChanged;
    }

    private void OnBusStateTriggered(GripPetState state)
    {
        if (state != GripPetState.React)
            return;

        var active = _catalog.GetActivePet(_settingsStore.Current.GripPetId);
        _growth.RecordFeatureUse(active);
    }

    private void OnBusGlowTriggered(GripPetGlowKind kind)
    {
        var active = _catalog.GetActivePet(_settingsStore.Current.GripPetId);
        switch (kind)
        {
            case GripPetGlowKind.FeedStep:
                _growth.RecordFeed(active, satisfiedBonus: false);
                break;
            case GripPetGlowKind.FeedSatisfied:
                _growth.RecordFeed(active, satisfiedBonus: true);
                break;
            case GripPetGlowKind.FeedFullMilestone:
                _growth.RecordFeed(active, satisfiedBonus: true);
                NotifyMoodMilestone(active, isFull: true);
                break;
            case GripPetGlowKind.PetStep:
                _growth.RecordPet(active, satisfiedBonus: false);
                break;
            case GripPetGlowKind.PetSatisfied:
                _growth.RecordPet(active, satisfiedBonus: true);
                break;
            case GripPetGlowKind.PetBlissMilestone:
                _growth.RecordPet(active, satisfiedBonus: true);
                NotifyMoodMilestone(active, isFull: false);
                break;
        }
    }

    private void NotifyMoodMilestone(GripPetDefinition active, bool isFull)
    {
        void Notify()
        {
            var displayName = _growth.GetDisplayName(active);
            var key = isFull ? "Str_ToastPetFullFmt" : "Str_ToastPetSatisfiedFmt";
            var msg = AppLocalization.F(key, displayName);
            _isShowingMilestoneToast = true;
            if (_showPersistentSoftToast is not null)
                _showPersistentSoftToast(msg);
            else
                _showSoftToast(msg);
        }

        if (_dispatcher.CheckAccess()) Notify();
        else _dispatcher.BeginInvoke(Notify);
    }

    private void OnMilestoneHoldReleased()
    {
        void Clear()
        {
            if (!_isShowingMilestoneToast) return;
            _isShowingMilestoneToast = false;
            _clearSoftToast?.Invoke();
        }

        if (_dispatcher.CheckAccess()) Clear();
        else _dispatcher.BeginInvoke(Clear);
    }

    private void OnProfileChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.CheckAccess()) _viewModel.RefreshActiveGripPetLevel();
        else _dispatcher.BeginInvoke(_viewModel.RefreshActiveGripPetLevel);
    }

    private void OnPetLevelUp(object? sender, GripPetLevelUpEventArgs e)
    {
        void Notify()
        {
            var pet = _catalog.GetActivePet(e.PetId);
            var displayName = _growth.GetDisplayName(pet);
            var msg = e.JustUnlockedAppIcon
                ? AppLocalization.F("Str_ToastPetIconUnlocked", displayName, e.NewLevel)
                : AppLocalization.F("Str_ToastPetLevelUp", displayName, e.NewLevel);
            _showSoftToast(msg);
        }

        if (_dispatcher.CheckAccess()) Notify();
        else _dispatcher.BeginInvoke(Notify);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        GripPetActivityBus.StateTriggered -= OnBusStateTriggered;
        GripPetActivityBus.GlowTriggered -= OnBusGlowTriggered;
        GripPetActivityBus.MilestoneHoldReleased -= OnMilestoneHoldReleased;
        _growth.PetLevelUp -= OnPetLevelUp;
        _growth.ProfileChanged -= OnProfileChanged;
        _growth.Flush();
    }
}
