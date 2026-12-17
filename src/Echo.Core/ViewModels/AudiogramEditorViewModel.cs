// src/Echo.Core/ViewModels/AudiogramEditorViewModel.cs
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;
using Echo.Core.Navigation;
using Echo.Core.Settings;

namespace Echo.Core.ViewModels;

/// <summary>
/// The audiogram editor (Patch 36): one page per stored graph — the chart,
/// the 9-row stepper table, the name. The editing rules the single-graph page
/// established carry over unchanged: every accepted edit persists immediately
/// (a crash can never lose corrected values), hidden extended-frequency rows
/// still receive edits, and a band left at 0 counts as "never measured".
///
/// The patch-36 additions live around the table: the edited profile carries
/// its own identity (edits go through SaveProfile, never touching the Main
/// flag), and when the profile is NOT the Main graph the chart overlays the
/// Main graph as thin dashed gray curves — the comparison the library exists
/// for, visible while tuning. External writes (a hearing-test save, a Main
/// handover from the list) reload the page through the store's Changed event;
/// this VM's own writes suppress that reload, so a tap never rebuilds the row
/// under the finger.
/// </summary>
public sealed partial class AudiogramEditorViewModel : ViewModelBase
{
    private readonly IAudiogramStore _store;
    private readonly SettingsViewModel _settingsPage;
    private readonly INavigationService? _navigation;
    private readonly SynchronizationContext? _uiContext;

    /// <summary>The profile being edited. The store returns fresh instances on
    /// every read, so after any external write this is re-acquired by Id.</summary>
    private AudiogramProfile _profile = new();

    /// <summary>Set while this VM persists its own edit: the Changed event that
    /// comes back is this write, the rows already mirror it, and a reload would
    /// rebuild the row view model under the finger that just tapped.</summary>
    private bool _persisting;

    /// <summary>Set while Load() assigns properties: assigning Name fires
    /// OnNameChanged, which must not persist mid-load.</summary>
    private bool _loading;

    public AudiogramEditorViewModel(IAudiogramStore store, SettingsViewModel settingsPage,
        INavigationService? navigation = null)
    {
        _store = store;
        _settingsPage = settingsPage;
        _navigation = navigation;
        _uiContext = SynchronizationContext.Current;   // captured on the UI thread

        // The extended-frequency preference lives on the settings page (it is
        // also reachable from the page menu); mirror it into this page.
        _settingsPage.PropertyChanged += OnSettingsPropertyChanged;

        // Any external write (a hearing-test save, a Main handover, a delete)
        // must be reflected: reload the edited profile — or walk back when it
        // was deleted from under this page.
        _store.Changed += OnStoreChanged;
    }

    public override string Title => "Edit audiogram";

    /// <summary>Called by the audiogram list right before navigating here.</summary>
    public void Load(AudiogramProfile profile)
    {
        _profile = profile;
        _loading = true;
        try
        {
            Name = profile.Name;
        }
        finally
        {
            _loading = false;
        }

        RebuildRows();
        RebuildCompare();
        SavedNote = $"Saved {Local(profile.UpdatedAtUtc)} · edits save automatically";
    }

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    partial void OnNameChanged(string value)
    {
        if (_loading) return;
        // An empty box must never orphan the list row's label: the profile
        // carries the fallback, the box keeps whatever the user typed.
        _profile.Name = string.IsNullOrWhiteSpace(value) ? "Audiogram" : value.Trim();
        Persist();
    }

    [ObservableProperty]
    public partial ObservableCollection<AudiogramRowViewModel> Rows { get; set; } = [];

    /// <summary>The rows the chart and table display: all nine when extended
    /// frequencies are shown, otherwise only the seven standard ones. The row
    /// view models themselves are reused either way, so edits persist
    /// identically in both modes; hidden rows still exist (and still feed the
    /// prescription) — visibility is a pure display concern.</summary>
    [ObservableProperty]
    public partial ObservableCollection<AudiogramRowViewModel> VisibleRows { get; set; } = [];

    /// <summary>Whether 125 Hz / 3 kHz are shown, proxied from the settings
    /// page so the page menu and the Settings toggle always agree.</summary>
    public bool ShowExtended => _settingsPage.ShowExtended;

    /// <summary>The three-dots caption must reflect the current state — a static
    /// "Show …" label gave no feedback once the bands were already visible.</summary>
    public string ShowExtendedMenuHeader =>
        ShowExtended ? "Hide 125 Hz & 3 kHz" : "Show 125 Hz & 3 kHz";

    /// <summary>The Main graph's rows for the comparison overlay — null when
    /// the edited profile IS the Main graph (nothing to compare against).</summary>
    [ObservableProperty]
    public partial IReadOnlyList<AudiogramRowViewModel>? CompareRows { get; set; }

    public bool ShowCompare => CompareRows is not null;

    /// <summary>One line above the chart saying what the dashed gray curves are,
    /// and which graph they belong to.</summary>
    public string CompareNote => CompareRows is null
        ? ""
        : $"Dashed gray: “{_mainName}”, the Main audiogram — the solid curves are this graph.";

    private string _mainName = "";

    [ObservableProperty]
    public partial string SavedNote { get; set; } = "";

    [RelayCommand]
    private void ToggleShowExtended() => _settingsPage.ToggleShowExtendedCommand.Execute(null);

    /// <summary>The "Save now" menu item. Every accepted edit already persists,
    /// so this is an explicit no-op write for peace of mind — one save path,
    /// the same Persist() the steppers and the name box use.</summary>
    [RelayCommand]
    private void SaveNow() => Persist();

    [RelayCommand]
    private void GoBack() => _navigation?.GoBack();

    private void OnStoreChanged(object? sender, EventArgs e)
    {
        if (_persisting) return;   // our own write — the rows already carry the values

        if (SynchronizationContext.Current == _uiContext || _uiContext is null)
        {
            Reload();
        }
        else
        {
            _uiContext.Post(_ => Reload(), null);
        }
    }

    /// <summary>Re-acquires the edited profile after an external write. A
    /// profile deleted while its editor is open has nothing to show — walk back.</summary>
    private void Reload()
    {
        AudiogramProfile? current = _store.LoadAll().FirstOrDefault(p => p.Id == _profile.Id);
        if (current is null)
        {
            // Deleted from under this page. GoBack only when this page is the
            // one on screen — the Changed event also fires while the editor
            // sits in the navigation journal, and GoBack would then pop
            // whatever page the user is actually looking at.
            if (_navigation is not null && ReferenceEquals(_navigation.Current, this))
            {
                _navigation.GoBack();
            }

            return;
        }

        _profile = current;
        _loading = true;
        try
        {
            Name = current.Name;
        }
        finally
        {
            _loading = false;
        }

        RebuildRows();
        RebuildCompare();
        SavedNote = $"Saved {Local(current.UpdatedAtUtc)} · edits save automatically";
    }

    private void RebuildRows()
    {
        Rows = new ObservableCollection<AudiogramRowViewModel>(
            _profile.Rows.Select(r => new AudiogramRowViewModel(r.Hz, r.LeftDb, r.RightDb)));
        foreach (AudiogramRowViewModel row in Rows)
        {
            row.PropertyChanged += OnRowChanged;
        }

        RebuildVisibleRows();
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SettingsViewModel.ShowExtended)) return;
        OnPropertyChanged(nameof(ShowExtended));
        OnPropertyChanged(nameof(ShowExtendedMenuHeader));   // keep the menu caption in sync (also when flipped from Settings)
        RebuildVisibleRows();
    }

    private void RebuildVisibleRows() =>
        VisibleRows = new ObservableCollection<AudiogramRowViewModel>(
            _settingsPage.ShowExtended ? Rows : Rows.Where(r => !Audiogram.IsExtended(r.Hz)));

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AudiogramRowViewModel.LeftDb) or nameof(AudiogramRowViewModel.RightDb))
        {
            Persist();
        }
    }

    /// <summary>Every accepted edit lands here: the working profile's rows (and
    /// name, via OnNameChanged) are persisted through SaveProfile — which keeps
    /// the profile's Main flag exactly as it is — and the store's Changed event
    /// regenerates the auto EQ profiles when this profile happens to be Main.</summary>
    private void Persist()
    {
        _profile.Rows = Rows.Select(r => new FrequencyThresholds(r.Hz, r.LeftDb, r.RightDb)).ToList();
        _profile.UpdatedAtUtc = DateTimeOffset.UtcNow;

        _persisting = true;
        try
        {
            _store.SaveProfile(_profile);
        }
        finally
        {
            _persisting = false;
        }

        SavedNote = $"Saved {Local(_profile.UpdatedAtUtc)} · edits save automatically";
    }

    /// <summary>Re-reads the Main graph for the comparison overlay. Called on
    /// Load and after every external write — an own persist never changes which
    /// profile is Main, so it needs no rebuild.</summary>
    private void RebuildCompare()
    {
        AudiogramProfile? main = _store.LoadAll().FirstOrDefault(p => p.IsActive);
        if (main is null || main.Id == _profile.Id)
        {
            _mainName = "";
            CompareRows = null;
            OnPropertyChanged(nameof(CompareNote));
            return;
        }

        _mainName = main.Name;
        CompareRows = main.Rows
            .Select(r => new AudiogramRowViewModel(r.Hz, r.LeftDb, r.RightDb))
            .ToList();
        OnPropertyChanged(nameof(CompareNote));
    }

    // Explicit CurrentCulture: display text, so localized day/month names are intended.
    private static string Local(DateTimeOffset t) => t.ToLocalTime().ToString("ddd d MMM, HH:mm", CultureInfo.CurrentCulture);
}
