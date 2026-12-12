using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;

namespace Echo.Core.ViewModels;

/// <summary>Settings. Phase 5 brings full persistence and presets; for now the
/// page hosts the 24-hour editing window for the normal-hearing audiogram.</summary>
public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly IEditingWindow _editingWindow;

    public SettingsViewModel(IEditingWindow editingWindow)
    {
        _editingWindow = editingWindow;
        RefreshWindow();
    }

    public override string Title => "Settings";

    public string Hint => "Persistence, amplification presets and safety limits arrive in Phase 5.";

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
