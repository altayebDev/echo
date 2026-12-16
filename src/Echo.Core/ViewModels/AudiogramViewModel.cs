using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;
using Echo.Core.Settings;

namespace Echo.Core.ViewModels;

/// <summary>One row of the audiogram table: a frequency and its left/right
/// thresholds in dB HL. Edits are clamped to the audiometric range and the
/// parent view model persists them immediately.</summary>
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

/// <summary>
/// The audiogram page — the patient's thresholds, always editable. Every
/// accepted edit persists immediately, so a crash can never lose corrected
/// values. A band left at 0 counts as "never measured"; the prescription fills
/// such bands from the measured neighbours (Patch 14), and the app carries no
/// separate normal-hearing audiogram anymore — dB HL is already referenced to
/// audiometric zero.
/// </summary>
public sealed partial class AudiogramViewModel : ViewModelBase
{
    private readonly IAudiogramStore _store;
    private readonly SettingsViewModel _settingsPage;

    // NOTE: this view model is itself resolved BY a NavigationItem factory, so it
    // must never take IEnumerable<NavigationItem> as a constructor parameter —
    // that re-enters the item being built and recurses forever (StackOverflow at
    // startup, invisible to logcat). Injecting the Settings page directly keeps
    // the dependency chain finite: AudiogramViewModel → SettingsViewModel →
    // IAppSettings.
    public AudiogramViewModel(IAudiogramStore store, SettingsViewModel settingsPage)
    {
        _store = store;
        _settingsPage = settingsPage;

        // The extended-frequency preference lives on the settings page (it is
        // also reachable from Settings itself); mirror it into this page.
        _settingsPage.PropertyChanged += OnSettingsPropertyChanged;

        Load();
    }

    public override string Title => "Audiogram";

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

    public string Heading => "Patient audiogram";

    public string Subtitle =>
        "Your measured thresholds in dB HL. Tap − / + to correct a value — changes save automatically. "
        + "A band left at 0 counts as not measured; the EQ fills it from its measured neighbours.";

    [ObservableProperty]
    public partial string SavedNote { get; set; } = "";

    [RelayCommand]
    private void Save() => Persist();

    [RelayCommand]
    private void ToggleShowExtended() => _settingsPage.ToggleShowExtendedCommand.Execute(null);

    private void Load()
    {
        Audiogram audiogram = _store.Load();
        Rows = new ObservableCollection<AudiogramRowViewModel>(
            audiogram.Rows.Select(r => new AudiogramRowViewModel(r.Hz, r.LeftDb, r.RightDb)));
        foreach (AudiogramRowViewModel row in Rows)
        {
            row.PropertyChanged += OnRowChanged;
        }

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

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AudiogramRowViewModel.LeftDb) or nameof(AudiogramRowViewModel.RightDb))
        {
            Persist();
        }
    }

    private void Persist()
    {
        var audiogram = new Audiogram(DateTimeOffset.UtcNow,
            Rows.Select(r => new FrequencyThresholds(r.Hz, r.LeftDb, r.RightDb)).ToList());
        _store.Save(audiogram);
        SavedNote = $"Saved {Local(audiogram.SavedAt)} · edits save automatically";
    }

    // Explicit CurrentCulture: display text, so localized day/month names are intended.
    private static string Local(DateTimeOffset t) => t.ToLocalTime().ToString("ddd d MMM, HH:mm", CultureInfo.CurrentCulture);
}
