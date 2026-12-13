using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;
using Echo.Core.Settings;

namespace Echo.Core.ViewModels;

/// <summary>Settings. Phase 5 brings full persistence and presets; for now the
/// page hosts the 24-hour editing window for the normal-hearing audiogram,
/// the extended-frequency visibility preference (125 Hz / 3 kHz) and the auto
/// EQ profile controls. SettingsViewModel owns the IViewOptions-backed
/// preference so both the Settings toggle and the audiogram page's three-dots
/// menu share one source of truth.</summary>
public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly IEditingWindow _editingWindow;
    private readonly IViewOptions _viewOptions;
    private readonly EqProfileService? _eqService;

    public SettingsViewModel(IEditingWindow editingWindow, IViewOptions viewOptions,
        EqProfileService? eqService = null)
    {
        _editingWindow = editingWindow;
        _viewOptions = viewOptions;
        _eqService = eqService;
        RefreshWindow();
        ShowExtended = _viewOptions.ShowExtendedFrequencies;
    }

    public override string Title => "Settings";

    public string Hint => "Persistence, amplification presets and safety limits arrive in Phase 5.";

    /// <summary>Whether the audiogram chart/table also show the extended
    /// frequencies (125 Hz and 3 kHz). Persisted via IViewOptions; the
    /// audiogram page's menu and the toggle below both flip it.</summary>
    [ObservableProperty]
    public partial bool ShowExtended { get; set; }

    [RelayCommand]
    private void ToggleShowExtended()
    {
        ShowExtended = !ShowExtended;
        _viewOptions.ShowExtendedFrequencies = ShowExtended;   // survives a restart
    }

    // ---- Auto EQ profiles (Phase 4.3) ---------------------------------------

    [ObservableProperty]
    public partial string? EqNote { get; set; }

    /// <summary>Recreates/refreshes both "-auto" profiles from the current
    /// audiograms — also the way back after deleting them.</summary>
    [RelayCommand]
    private void RegenerateAutoEq()
    {
        _eqService?.RegenerateAutos();
        EqNote = "Auto profiles regenerated from the current audiograms (Everyday -auto is active unless another profile is).";
    }

    /// <summary>Deletes both "-auto" profiles. They are derived data: they come
    /// back automatically the next time an audiogram changes.</summary>
    [RelayCommand]
    private void DeleteAutoEq()
    {
        _eqService?.DeleteAutos();
        EqNote = "Auto profiles removed. They will come back when an audiogram changes, or via Regenerate.";
    }

    /// <summary>True while the 24-hour normal-hearing editing window is open.
    /// Re-read on every access, so it self-corrects after the window expires.</summary>
    public bool CanEditNormal => _editingWindow.CanEditNormal;

    [ObservableProperty]
    public partial string? NormalEditingUntil { get; set; }

    [RelayCommand]
    private void ToggleNormalEditing()
    {
        if (_editingWindow.CanEditNormal)
        {
            _editingWindow.Disable();
        }
        else
        {
            _editingWindow.EnableFor(TimeSpan.FromHours(24));
        }

        OnPropertyChanged(nameof(CanEditNormal));
        RefreshWindow();
    }

    private void RefreshWindow()
    {
        NormalEditingUntil = _editingWindow.CanEditNormal
            // Explicit CurrentCulture: display text, so localized day/month names are intended.
            ? "Editing is open until " + _editingWindow.UntilUtc?.ToLocalTime().ToString("ddd d MMM, HH:mm", CultureInfo.CurrentCulture) + "."
            : "Editing is locked.";
    }
}
