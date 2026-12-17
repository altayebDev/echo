// src/Echo.Core/ViewModels/EqProfilesViewModel.cs
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;
using Echo.Core.Navigation;

namespace Echo.Core.ViewModels;

/// <summary>One row of the EQ page list: the underlying profile plus its
/// presentation strings. Rows are rebuilt wholesale whenever the store
/// changes, so they never need per-property change tracking.
/// Patch 26: rows carry a reference back to the owning view model — the
/// per-row overflow menu lives in a MenuFlyout, whose items are hosted in a
/// Popup OUTSIDE the ItemsControl's visual tree, so the previous
/// $parent[ItemsControl] command bindings resolved to null and every menu
/// tap silently did nothing (the row's own buttons kept working because
/// they sit inside the tree). Bindings through DataContext survive the
/// popup hop; the Owner property is the handle they use.</summary>
public sealed class EqProfileItemViewModel
{
    private readonly EqProfilesViewModel? _owner;

    public EqProfileItemViewModel(EqProfile profile, EqProfilesViewModel? owner = null)
    {
        Profile = profile;
        _owner = owner;
    }

    public EqProfile Profile { get; }

    /// <summary>The owning list's view model, for flyout/popup command
    /// bindings that cannot walk the visual tree. Null on rows built without
    /// an owner (the Settings scene pickers render names only).</summary>
    public EqProfilesViewModel? Owner => _owner;

    public string Name => Profile.Name;

    public bool IsActive => Profile.IsActive;

    public bool IsAuto => Profile.IsAuto;

    /// <summary>"Q 2" in whole dB culture-invariant; the Q itself is a ratio,
    /// not a locale quantity (CA1305).</summary>
    public string QText => Profile.Q.ToString("0.#", CultureInfo.InvariantCulture);

    public string Subtitle => Profile.IsAuto
        ? $"Q {QText} · follows the audiogram"
        : IsActive
            ? $"Q {QText} · active"
            : $"Q {QText}";
}

/// <summary>
/// The EQ page (bottom bar, Phase 4.3): every profile as a card — name, active
/// marker, auto badge — with a per-row menu (set active, edit, duplicate,
/// delete) and the (+) button that opens the editor on a blank profile.
/// Approved design rules live here: exactly one active profile (enforced by
/// the store), autos cannot be edited or deleted from this page (open
/// read-only / duplicate instead), and deletions ask for confirmation inline.
/// </summary>
public sealed partial class EqProfilesViewModel : ViewModelBase
{
    private readonly IEqProfileStore _store;
    private readonly EqEditorViewModel _editor;
    private readonly INavigationService _navigation;
    private readonly EqProfileService? _eqService;
    private readonly SynchronizationContext? _uiContext;

    public EqProfilesViewModel(
        IEqProfileStore store,
        EqEditorViewModel editor,
        INavigationService navigation,
        EqProfileService? eqService = null)
    {
        _store = store;
        _editor = editor;
        _navigation = navigation;
        _eqService = eqService;
        _uiContext = SynchronizationContext.Current;   // captured on the UI thread

        _store.Changed += OnStoreChanged;
        Reload();
    }

    public override string Title => "EQ";

    [ObservableProperty]
    public partial ObservableCollection<EqProfileItemViewModel> Profiles { get; set; } = [];

    /// <summary>The profile waiting for the user to confirm deletion (inline card).</summary>
    [ObservableProperty]
    public partial EqProfileItemViewModel? DeleteCandidate { get; set; }

    public string EmptyStateText => Profiles.Count == 0
        ? "No EQ profiles yet. Tap + to create one — or regenerate the auto profiles from Settings."
        : "";

    [RelayCommand]
    private void CreateNew()
    {
        OpenEditor(new EqProfile { Name = "" }, isNew: true);
    }

    [RelayCommand]
    private void OpenEditor(EqProfileItemViewModel item) => OpenEditor(item.Profile, isNew: false);

    private void OpenEditor(EqProfile profile, bool isNew)
    {
        _editor.Load(profile, isNew);
        _navigation.NavigateTo(_editor);
    }

    [RelayCommand]
    private void Activate(EqProfileItemViewModel item)
    {
        if (item.IsActive) return;
        item.Profile.IsActive = true;   // Save enforces the single-active invariant
        _store.Save(item.Profile);
    }

    [RelayCommand]
    private void Duplicate(EqProfileItemViewModel item)
    {
        // Copies are always user profiles, inactive, unsaved until the editor's
        // checkmark — one save path for "new" and "duplicated".
        OpenEditor(item.Profile.DeepCopy(), isNew: true);
    }

    [RelayCommand]
    private void RequestDelete(EqProfileItemViewModel item)
    {
        if (item.IsAuto) return;   // autos are removed from Settings, not here
        DeleteCandidate = item;
    }

    [RelayCommand]
    private void ConfirmDelete()
    {
        if (DeleteCandidate is null) return;
        _store.Delete(DeleteCandidate.Profile.Id);
        DeleteCandidate = null;
    }

    [RelayCommand]
    private void CancelDelete() => DeleteCandidate = null;

    /// <summary>Whether the one-tap recalibration is functional — needs the
    /// profile service (unit tests without it hide the button).</summary>
    public bool CanRecalibrate => _eqService is not null;

    [ObservableProperty]
    public partial string? RecalibrateNote { get; set; }

    /// <summary>Phase 5.4: the one-tap "Recalibrate from audiogram" that
    /// Settings used to bury — right where the presets live. Recomputes both
    /// "-auto" profiles from the current patient audiogram (identity and
    /// active flag preserved, deleted ones recreated) and pushes the active
    /// profile into the engine through the normal store path.</summary>
    [RelayCommand]
    private void RecalibrateFromAudiogram()
    {
        if (_eqService is null) return;
        _eqService.RegenerateAutos();
        // Patch 36: "the audiogram" is now a library — this reads the Main one,
        // exactly what the store's single-graph facade has always returned.
        RecalibrateNote = "Auto profiles recalibrated from the Main audiogram — Everyday -auto is active unless another profile is.";
    }

    private void OnStoreChanged(object? sender, EventArgs e)
    {
        if (SynchronizationContext.Current == _uiContext || _uiContext is null)
        {
            Reload();
        }
        else
        {
            _uiContext.Post(_ => Reload(), null);
        }
    }

    private void Reload()
    {
        Profiles = new ObservableCollection<EqProfileItemViewModel>(
            _store.LoadAll().Select(p => new EqProfileItemViewModel(p, this)));
        OnPropertyChanged(nameof(EmptyStateText));
    }
}
