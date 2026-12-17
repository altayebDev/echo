// src/Echo.Core/ViewModels/AudiogramViewModel.cs
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;
using Echo.Core.Navigation;
using Echo.Core.Settings;

namespace Echo.Core.ViewModels;

/// <summary>One row of the audiogram table: a frequency and its left/right
/// thresholds in dB HL. Edits are clamped to the audiometric range and the
/// parent view model persists them immediately. (Patch 36: the row lives on
/// the audiogram editor page now — the list page shows profiles.)</summary>
public sealed partial class AudiogramRowViewModel : ObservableObject
{
    public AudiogramRowViewModel(int hz, int leftDb, int rightDb)
    {
        Hz = hz;
        _leftDb = leftDb;
        _rightDb = rightDb;
    }

    public int Hz { get; }

    /// <summary>Chart/table label per spec: 125, 250, 500, 1k, 2k, 3k, 4k,
    /// 6k, 8k — Western digits on every device locale.</summary>
    public string Label => Audiogram.Label(Hz);

    [ObservableProperty]
    private int _leftDb;

    [ObservableProperty]
    private int _rightDb;

    [RelayCommand]
    private void IncrementLeft() => Shift(+Audiogram.StepDb, 0);

    [RelayCommand]
    private void DecrementLeft() => Shift(-Audiogram.StepDb, 0);

    [RelayCommand]
    private void IncrementRight() => Shift(0, +Audiogram.StepDb);

    [RelayCommand]
    private void DecrementRight() => Shift(0, -Audiogram.StepDb);

    private void Shift(int leftDelta, int rightDelta)
    {
        if (leftDelta != 0)
        {
            LeftDb = Math.Clamp(LeftDb + leftDelta, Audiogram.MinDb, Audiogram.MaxDb);
        }

        if (rightDelta != 0)
        {
            RightDb = Math.Clamp(RightDb + rightDelta, Audiogram.MinDb, Audiogram.MaxDb);
        }
    }
}

/// <summary>One row of the audiogram list: the underlying profile plus its
/// presentation strings. Rows are rebuilt wholesale whenever the store
/// changes, so they never need per-property change tracking — the same
/// wholesale-reload rule the EQ list follows. The Owner handle exists for
/// the per-row overflow menu, whose items live in a popup outside the
/// ItemsControl's visual tree (Patch 26's lesson, re-applied here).</summary>
public sealed class AudiogramProfileItemViewModel
{
    private readonly AudiogramViewModel? _owner;

    public AudiogramProfileItemViewModel(AudiogramProfile profile, AudiogramViewModel? owner = null)
    {
        Profile = profile;
        _owner = owner;
    }

    public AudiogramProfile Profile { get; }

    /// <summary>The owning list's view model, for flyout/popup command
    /// bindings that cannot walk the visual tree.</summary>
    public AudiogramViewModel? Owner => _owner;

    public string Name => Profile.Name;

    /// <summary>The Main marker: the graph the prescription follows.</summary>
    public bool IsActive => Profile.IsActive;

    /// <summary>"saved 17 Dec, 14:05 · 3 of 9 bands measured" — the saved
    /// date is display text (localized month names intended), the counts are
    /// Western digits on every locale, exactly like the audiogram labels.</summary>
    public string Subtitle =>
        string.Create(CultureInfo.InvariantCulture,
            $"saved {Profile.UpdatedAtUtc.ToLocalTime():ddd d MMM, HH:mm} · ") +
        string.Format(CultureInfo.InvariantCulture, "{0} of {1} bands measured",
            Profile.MeasuredBandCount, Audiogram.Frequencies.Length);
}

/// <summary>
/// The audiogram page (drawer, Patch 36): every stored graph as a card —
/// name, Main marker, how much was measured — with a per-row menu (edit,
/// duplicate, delete), the "Set as Main" one-tap, and the (+) button that
/// creates a blank graph and opens the editor. Approved EQ-page rules apply:
/// exactly one Main profile (enforced by the store), deletions ask inline,
/// and the last remaining graph cannot be deleted — the prescription always
/// has a graph to read.
///
/// Patch 36's reason to exist: a finished hearing test saves as a NEW
/// profile and takes the Main spot, so earlier graphs survive for
/// comparison. "Recalibrate from audiogram" on the EQ page reads the Main
/// graph through the store's single-graph facade — this page only decides
/// WHICH graph is Main.
///
/// The measure card rides here (it moved up from under the chart, where
/// patch 35 put it): where a tone player exists (the Android head registers
/// one; the desktop head does not) the card opens the guided session; the
/// session's save lands as a new profile and the store's Changed event
/// rebuilds this list.
/// </summary>
public sealed partial class AudiogramViewModel : ViewModelBase
{
    private readonly IAudiogramStore _store;
    private readonly AudiogramEditorViewModel _editor;
    private readonly HearingTestViewModel? _hearingTest;
    private readonly INavigationService? _navigation;
    private readonly SynchronizationContext? _uiContext;

    // NOTE: this view model is itself resolved BY a NavigationItem factory, so it
    // must never take IEnumerable<NavigationItem> as a constructor parameter —
    // that re-enters the item being built and recurses forever (StackOverflow at
    // startup, invisible to logcat). The editor is injected as the concrete
    // singleton view model, the same way EqProfilesViewModel takes its editor.
    //
    // hearingTest / navigation are optional because they are platform-shaped:
    // the Android head registers the tone player and the session VM, the
    // desktop head registers neither — the container falls back to the default
    // null and the measure card hides itself (CanMeasure).
    public AudiogramViewModel(IAudiogramStore store, AudiogramEditorViewModel editor,
        HearingTestViewModel? hearingTest = null, INavigationService? navigation = null)
    {
        _store = store;
        _editor = editor;
        _hearingTest = hearingTest;
        _navigation = navigation;
        _uiContext = SynchronizationContext.Current;   // captured on the UI thread

        // A save from the guided hearing test (or any other writer) lands
        // while this page may not be current — rebuild the list so the new
        // profile and the Main marker are current the moment the user walks back.
        _store.Changed += OnStoreChanged;

        Reload();
    }

    public override string Title => "Audiogram";

    [ObservableProperty]
    public partial ObservableCollection<AudiogramProfileItemViewModel> Profiles { get; set; } = [];

    /// <summary>The profile waiting for the user to confirm deletion (inline card).</summary>
    [ObservableProperty]
    public partial AudiogramProfileItemViewModel? DeleteCandidate { get; set; }

    public string Heading => "Audiograms";

    public string Subtitle =>
        "Every graph you measured or typed. The Main one drives the EQ prescription — "
        + "a new measurement becomes Main and the previous graph stays for comparison.";

    public string EmptyStateText => Profiles.Count == 0
        ? "No audiograms yet. Tap + to add one — or measure your own below."
        : "";

    /// <summary>Whether the guided measurement is available — a tone player and
    /// the session VM exist only where a platform head registers them (the
    /// same gate the EQ page's recalibrate card uses for its service).</summary>
    public bool CanMeasure => _hearingTest is not null;

    /// <summary>Opens the guided hearing test. The session always starts clean:
    /// ResetToIntro aborts an in-flight tone and clears a stale summary, so a
    /// re-entry never shows a previous run.</summary>
    [RelayCommand]
    private void Measure()
    {
        if (_hearingTest is null || _navigation is null) return;
        _hearingTest.ResetToIntro();
        _navigation.NavigateTo(_hearingTest);
    }

    [RelayCommand]
    private void CreateNew()
    {
        // A blank graph exists the moment (+) is tapped — auto-persist means
        // the editor has nothing to save-or-discard, so the profile is born
        // here. A fresh install's second graph is "Audiogram 2", etc.
        string name = string.Create(CultureInfo.InvariantCulture,
            $"Audiogram {_store.LoadAll().Count + 1}");
        var profile = new AudiogramProfile
        {
            Name = name,
            Rows = Audiogram.Seed().Rows,   // all-zero rows: "never measured", honest
        };
        _store.SaveProfile(profile);
        OpenEditor(new AudiogramProfileItemViewModel(profile, this));
    }

    [RelayCommand]
    private void OpenEditor(AudiogramProfileItemViewModel item)
    {
        _editor.Load(item.Profile);
        _navigation?.NavigateTo(_editor);
    }

    /// <summary>"Set as Main": hands the prescription (and the recalibrate
    /// button) to this graph. The store enforces the single-Main invariant.</summary>
    [RelayCommand]
    private void Activate(AudiogramProfileItemViewModel item)
    {
        if (item.IsActive) return;
        _store.Activate(item.Profile.Id);
    }

    [RelayCommand]
    private void Duplicate(AudiogramProfileItemViewModel item)
    {
        // Copies are inactive and saved under a fresh name immediately —
        // auto-persist means there is no editor checkmark to defer to.
        AudiogramProfile copy = item.Profile.DeepCopy();
        _store.SaveProfile(copy);
        OpenEditor(new AudiogramProfileItemViewModel(copy, this));
    }

    [RelayCommand]
    private void RequestDelete(AudiogramProfileItemViewModel item)
    {
        if (Profiles.Count <= 1) return;   // the last graph is not deletable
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
        Profiles = new ObservableCollection<AudiogramProfileItemViewModel>(
            _store.LoadAll().Select(p => new AudiogramProfileItemViewModel(p, this)));
        OnPropertyChanged(nameof(EmptyStateText));

        // A reload that drops the candidate (deleted elsewhere, or the store
        // reseeded) must not leave a stale confirm card behind.
        if (DeleteCandidate is not null && Profiles.All(p => p.Profile.Id != DeleteCandidate.Profile.Id))
        {
            DeleteCandidate = null;
        }
    }
}
