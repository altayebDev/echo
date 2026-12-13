using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;
using Echo.Core.Navigation;

namespace Echo.Core.ViewModels;

/// <summary>One row of the audiogram table: a frequency and its left/right
/// thresholds in dB HL. The parent view model decides whether an edit is
/// allowed (the normal-hearing audiogram is gated behind the Settings window);
/// a blocked edit leaves the value untouched and fires the parent's callback.</summary>
public sealed partial class AudiogramRowViewModel : ObservableObject
{
    private readonly Func<bool> _mayEdit;
    private readonly Action _onEditBlocked;

    public AudiogramRowViewModel(int hz, int leftDb, int rightDb, Func<bool> mayEdit, Action onEditBlocked)
    {
        Hz = hz;
        _mayEdit = mayEdit;
        _onEditBlocked = onEditBlocked;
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
        if (!_mayEdit())
        {
            _onEditBlocked();
            return;
        }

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

/// <summary>
/// The audiogram page. The patient's thresholds are always editable; the
/// normal-hearing reference is read-only until Settings opens a 24-hour
/// editing window (IEditingWindow). Every accepted edit persists immediately,
/// so a crash can never lose corrected values.
/// </summary>
public sealed partial class AudiogramViewModel : ViewModelBase
{
    private readonly IAudiogramStore _store;
    private readonly IEditingWindow _editingWindow;
    private readonly INavigationService _navigation;
    private readonly SettingsViewModel _settingsPage;

    // NOTE: this view model is itself resolved BY a NavigationItem factory, so it
    // must never take IEnumerable<NavigationItem> as a constructor parameter —
    // that re-enters the item being built and recurses forever (StackOverflow at
    // startup, invisible to logcat). Injecting the Settings page directly keeps
    // the dependency chain finite: AudiogramViewModel → SettingsViewModel →
    // IEditingWindow.
    public AudiogramViewModel(
        IAudiogramStore store,
        IEditingWindow editingWindow,
        INavigationService navigation,
        SettingsViewModel settingsPage)
    {
        _store = store;
        _editingWindow = editingWindow;
        _navigation = navigation;
        _settingsPage = settingsPage;

        // The extended-frequency preference lives on the settings page (it is
        // also reachable from Settings itself); mirror it into this page.
        _settingsPage.PropertyChanged += OnSettingsPropertyChanged;

        Load(AudiogramKind.Patient);   // the patient audiogram is the landing page
    }

    public override string Title => "Audiogram";

    /// <summary>Raised when the user taps a stepper on the locked normal-hearing
    /// audiogram; the view answers with the "go to Settings" popup.</summary>
    public event EventHandler? EditBlocked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPatient))]
    [NotifyPropertyChangedFor(nameof(IsNormal))]
    [NotifyPropertyChangedFor(nameof(Heading))]
    [NotifyPropertyChangedFor(nameof(Subtitle))]
    public partial AudiogramKind Kind { get; set; }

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
    /// "Show …" label gave no feedback once the bands were already visible.
    /// The header flips between Show and Hide with the preference.</summary>
    public string ShowExtendedMenuHeader =>
        ShowExtended ? "Hide 125 Hz & 3 kHz" : "Show 125 Hz & 3 kHz";

    /// <summary>Normal-hearing thresholds drawn as a dashed reference curve
    /// behind the patient's; null while the normal audiogram itself is shown.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<FrequencyThresholds>? Reference { get; set; }

    [ObservableProperty]
    public partial string? BlockedMessage { get; set; }

    [ObservableProperty]
    public partial string SavedNote { get; set; } = "";

    public bool IsPatient => Kind == AudiogramKind.Patient;
    public bool IsNormal => Kind == AudiogramKind.Normal;

    public string Heading => IsPatient ? "Patient audiogram" : "Normal hearing";
    public string Subtitle => IsPatient
        ? "Your measured thresholds in dB HL. Tap − / + to correct a value — changes save immediately."
        : "Average normal-hearing thresholds, read-only. The prescription (Phase 4) keeps hearing near this curve.";

    [RelayCommand]
    private void ShowPatient() => Load(AudiogramKind.Patient);

    [RelayCommand]
    private void ShowNormal() => Load(AudiogramKind.Normal);

    [RelayCommand]
    private void Save() => Persist();

    [RelayCommand]
    private void DismissBlocked() => BlockedMessage = null;

    [RelayCommand]
    private void OpenSettings() => _navigation.NavigateTo(_settingsPage);

    [RelayCommand]
    private void ToggleShowExtended() => _settingsPage.ToggleShowExtendedCommand.Execute(null);

    private void Load(AudiogramKind kind)
    {
        Kind = kind;
        BlockedMessage = null;

        Audiogram audiogram = _store.Load(kind);
        Rows = new ObservableCollection<AudiogramRowViewModel>(
            audiogram.Rows.Select(r => new AudiogramRowViewModel(
                r.Hz, r.LeftDb, r.RightDb, MayEdit, OnEditBlocked)));
        foreach (AudiogramRowViewModel row in Rows)
        {
            row.PropertyChanged += OnRowChanged;
        }

        Reference = kind == AudiogramKind.Patient ? _store.Load(AudiogramKind.Normal).Rows : null;

        SavedNote = $"Saved {Local(audiogram.SavedAt)} · edits save automatically";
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

    private bool MayEdit() => IsPatient || _editingWindow.CanEditNormal;

    private void OnEditBlocked()
    {
        BlockedMessage = "The normal-hearing audiogram is read-only. Open Settings and allow editing — it stays open for 24 hours, then closes by itself.";
        EditBlocked?.Invoke(this, EventArgs.Empty);
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AudiogramRowViewModel.LeftDb) or nameof(AudiogramRowViewModel.RightDb))
        {
            Persist();
        }
    }

    private void Persist()
    {
        var audiogram = new Audiogram(Kind, DateTimeOffset.UtcNow,
            Rows.Select(r => new FrequencyThresholds(r.Hz, r.LeftDb, r.RightDb)).ToList());
        _store.Save(audiogram);
        SavedNote = $"Saved {Local(audiogram.SavedAt)} · edits save automatically";
    }

    // Explicit CurrentCulture: display text, so localized day/month names are intended.
    private static string Local(DateTimeOffset t) => t.ToLocalTime().ToString("ddd d MMM, HH:mm", CultureInfo.CurrentCulture);
}
