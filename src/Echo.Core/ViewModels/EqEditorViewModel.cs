// src/Echo.Core/ViewModels/EqEditorViewModel.cs
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;
using Echo.Core.Audio;
using Echo.Core.Audio.Dsp;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Navigation;

namespace Echo.Core.ViewModels;

/// <summary>One slider row of the EQ editor: a band frequency and its gain for
/// the ear sub-page currently being edited. The row never owns the value — it
/// mirrors the editor's per-ear arrays and reports edits back through the
/// callbacks (which drive the live preview). The − / + stepper buttons
/// (Patch 16) go through the same read/write path, one whole dB per tap.</summary>
public sealed partial class EqBandViewModel : ObservableObject
{
    private readonly Func<double> _read;
    private readonly Action<double> _write;

    public EqBandViewModel(int band, int hz, bool isExtended,
        Func<double> read, Action<double> write)
    {
        Band = band;
        Hz = hz;
        IsExtended = isExtended;
        _read = read;
        _write = write;
        _gainDb = read();
    }

    public int Band { get; }
    public int Hz { get; }
    public string Label => Audiogram.Label(Hz);
    public bool IsExtended { get; }

    /// <summary>The slider reads/writes the editor's current-ear array slot.
    /// The view snaps the slider to whole-dB ticks, so the double is integral.</summary>
    [ObservableProperty]
    private double _gainDb;

    partial void OnGainDbChanged(double value)
    {
        _write(value);
        OnPropertyChanged(nameof(ValueText));
    }

    /// <summary>One dB up — the (+) stepper. Clamped to the engine's band
    /// limits so the stored curve never drifts out of range.</summary>
    [RelayCommand]
    private void StepUp() => Step(+1);

    /// <summary>One dB down — the (−) stepper.</summary>
    [RelayCommand]
    private void StepDown() => Step(-1);

    private void Step(int delta) =>
        GainDb = Math.Clamp((int)Math.Round(GainDb) + delta,
            Equalizer.MinBandGainDb, Equalizer.MaxBandGainDb);

    /// <summary>Re-reads the array after an ear switch or profile load.</summary>
    public void Refresh() => GainDb = _read();

    /// <summary>Whole-dB display text, Western digits on every locale (CA1305).</summary>
    public string ValueText => ((int)Math.Round(GainDb)).ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The EQ editor (Phase 4.3). One page per profile with two ear sub-pages
/// (Left / Right radio switch — the bottom bar is hidden on this page anyway)
/// and a top row: back arrow, name box, checkmark save.
///
/// Editing rules from the approved design:
///  • Auto profiles open read-only — they regenerate from the audiograms and
///    must never be hand-edited. Duplicate instead.
///  • Saving an existing user profile asks inline: overwrite in place, or
///    keep the original and store the edits as a copy. A brand-new profile
///    saves directly under the name typed in the header.
///  • Live preview (only while amplification is running AND headphones are
///    attached) applies the currently edited ear's gains straight to the
///    pipeline EQ; leaving the editor hands the sound back to the active
///    profile — via navigation anywhere, save, or discard.
///  • "Set as the active profile" (Patch 16): saving with the toggle on makes
///    this profile the one the pipeline plays — the missing piece that kept
///    a freshly tuned profile usable only through live preview. Off for new
///    profiles, so a duplicate never steals the active spot unless asked.
///  • "Link both ears" (Patch 39): while checked, every band edit lands on
///    both ears at once and the copy button steps aside — with the ears
///    moving together there is nothing left to copy.
/// </summary>
public sealed partial class EqEditorViewModel : ViewModelBase
{
    private readonly IEqProfileStore _store;
    private readonly INavigationService _navigation;
    private readonly EqProfileService _service;
    private readonly SettingsViewModel _settings;
    private readonly IAudioEngine? _engine;
    private readonly EqualizerStage? _eqStage;
    private readonly IHeadsetMonitor? _headset;

    // Every preview flip is mirrored here so the ambient auto-switch service
    // can see "the editor holds the sound" without referencing this ViewModel
    // (which would close a DI cycle — see EqPreviewGate's doc).
    private readonly EqPreviewGate? _previewGate;

    // Editing state: a working copy plus the pristine snapshot for dirty checks.
    private EqProfile _working = new();
    private EqProfile _original = new();
    private bool _loading;

    public EqEditorViewModel(
        IEqProfileStore store,
        INavigationService navigation,
        EqProfileService service,
        SettingsViewModel settings,
        IAudioEngine? engine = null,
        EqualizerStage? eqStage = null,
        IHeadsetMonitor? headset = null,
        EqPreviewGate? previewGate = null)
    {
        _store = store;
        _navigation = navigation;
        _service = service;
        _settings = settings;
        _engine = engine;
        _eqStage = eqStage;
        _headset = headset;
        _previewGate = previewGate;

        // The extended-frequency preference lives on the settings page; mirror
        // it so hidden bands hide here too (same pattern as AudiogramViewModel).
        _settings.PropertyChanged += OnSettingsPropertyChanged;

        // Safety net: leaving via the drawer (hamburger) bypasses GoBack — the
        // sound must still return to the active profile, prompts must reset.
        _navigation.CurrentViewModelChanged += OnNavigationChanged;

        RebuildBands();
    }

    public override string Title => "Edit EQ";

    /// <summary>Called by the EQ page right before navigating here.</summary>
    public void Load(EqProfile source, bool isNew)
    {
        _working = source.DeepCopy();
        _working.Id = isNew ? Guid.NewGuid() : source.Id;
        _working.Name = source.Name;
        _working.Source = isNew ? EqProfileSource.User : source.Source;
        _working.IsActive = isNew ? false : source.IsActive;   // a copy never steals the active spot
        _working.CreatedAtUtc = isNew ? DateTimeOffset.UtcNow : source.CreatedAtUtc;
        _original = source.DeepCopy();
        _original.Id = _working.Id;
        _original.Name = source.Name;
        _original.CreatedAtUtc = _working.CreatedAtUtc;
        IsNew = isNew;
        IsReadOnly = !isNew && source.IsAuto;
        IsRightEar = false;
        ActivateOnSave = !isNew && source.IsActive;   // mirrors the stored state; new profiles start off
        ReleasePreview();

        Name = _working.Name;
        Q = _working.Q;
        SavePromptVisible = false;
        DiscardPromptVisible = false;
        SaveMessage = null;
        CopyNote = null;
        LinkEars = false;   // a fresh session starts unlinked (per-session aid)
        PreviewBlockedMessage = null;

        RebuildBands();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading))]
    [NotifyPropertyChangedFor(nameof(ReadOnlyNote))]
    [NotifyPropertyChangedFor(nameof(IsUserEditable))]
    public partial bool IsReadOnly { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading))]
    public partial bool IsNew { get; set; }

    public string Heading => IsNew ? "New EQ profile" : "Edit EQ profile";

    public string ReadOnlyNote => IsReadOnly
        ? "Auto profile — values regenerate from the audiogram. Use Duplicate to tune your own version."
        : "";

    public bool IsUserEditable => !IsReadOnly;

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BandwidthText))]
    public partial double Q { get; set; } = 2.0;

    /// <summary>Bandwidth caption: the slider runs wide (Q 1) → narrow (Q 4).</summary>
    public string BandwidthText =>
        $"Q {Q.ToString("0.0#", CultureInfo.InvariantCulture)} · " +
        Q switch { < 1.5 => "widest", < 2.25 => "wide", < 3.0 => "medium", < 3.6 => "narrow", _ => "narrowest" };

    /// <summary>Left (false) / Right (true) ear sub-page switch.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyEarButtonText))]
    public partial bool IsRightEar { get; set; }

    /// <summary>The rows the editor shows: all nine when extended frequencies
    /// are shown, otherwise the seven standard ones. Hidden bands keep their
    /// values and still reach the engine.</summary>
    [ObservableProperty]
    public partial ObservableCollection<EqBandViewModel> Bands { get; set; } = [];

    // ---- Live preview -----------------------------------------------------

    [ObservableProperty]
    public partial bool IsPreviewing { get; set; }

    [ObservableProperty]
    public partial string? PreviewBlockedMessage { get; set; }

    // ---- Save-flow prompts (inline cards, same pattern as the audiogram page)

    [ObservableProperty]
    public partial bool SavePromptVisible { get; set; }

    [ObservableProperty]
    public partial string SaveCopyName { get; set; } = "";

    [ObservableProperty]
    public partial bool DiscardPromptVisible { get; set; }

    [ObservableProperty]
    public partial string? SaveMessage { get; set; }

    /// <summary>"Set as the active profile": saving with this on hands the
    /// active spot (and the engine's sound) to the profile being saved.
    /// Mirrors the profile's stored state when loaded; off for new profiles,
    /// so a duplicate never steals the active spot unless asked.</summary>
    [ObservableProperty]
    public partial bool ActivateOnSave { get; set; }

    [RelayCommand]
    private void SwitchLeft() => SwitchEar(left: true);

    [RelayCommand]
    private void SwitchRight() => SwitchEar(left: false);

    private void SwitchEar(bool left)
    {
        if (IsRightEar == !left) return;
        IsRightEar = !left;
        CopyNote = null;   // the note describes the copy into the ear just left — gone now
        foreach (EqBandViewModel band in Bands)
        {
            band.Refresh();   // rows now mirror the other ear's array slots
        }

        if (IsPreviewing)
        {
            ApplyPreviewAll();   // the preview follows the ear being edited
        }
    }

    // ---- Copy ear to ear (Patch 33) · linked ears (Patch 39) ---------------

    /// <summary>One-line confirmation under the ear switch: what was just
    /// copied where. An ear switch or a reload clears it, so it never
    /// describes a stale copy.</summary>
    [ObservableProperty]
    public partial string? CopyNote { get; set; }

    /// <summary>The copy button's caption: direction = from the ear being
    /// viewed onto the other ear, so the label always says what a press does.</summary>
    public string CopyEarButtonText => IsRightEar ? "Copy right → left" : "Copy left → right";

    /// <summary>Linked ears (Patch 39): while on, every band edit — slider
    /// drag or − / + stepper — writes the same band on BOTH ears' arrays, so
    /// a shared curve needs no copy presses. Enabling it moves nothing by
    /// itself (the link speaks through the next edit); to start linked
    /// editing from the viewed ear's existing curve, press copy first, then
    /// check this. While the link is on the copy button is disabled — every
    /// edit already lands on both ears, there is nothing left to copy.
    /// Off again on the next Load: linking is a per-session aid, not a
    /// stored preference.</summary>
    [ObservableProperty]
    public partial bool LinkEars { get; set; }

    partial void OnLinkEarsChanged(bool value) => CopyToOtherEarCommand.NotifyCanExecuteChanged();

    /// <summary>The copy button's gate (Patch 39's request a): meaningless
    /// while the ears are linked — a press would write what the next edit
    /// writes anyway — so the link takes it out.</summary>
    private bool CanCopyToOtherEar() => !LinkEars;

    /// <summary>Copies the viewed ear's nine band gains onto the other ear —
    /// for ears that hear the same, or as the starting point for tuning one
    /// ear from the other. The press changes nothing audible: the preview
    /// plays the viewed ear while the copy writes the other one, and the mono
    /// pipeline already plays the louder ear's value per band. The copied
    /// curve flows through the same dirty-check, discard prompt and
    /// overwrite-or-copy save flow as any hand edit.</summary>
    [RelayCommand(CanExecute = nameof(CanCopyToOtherEar))]
    private void CopyToOtherEar()
    {
        // The CanExecute gate disables the BUTTON (the UI polls it); Execute
        // itself does not consult it in this toolkit, so the body repeats the
        // guard — same shape as the read-only refusal below.
        if (IsReadOnly || LinkEars) return;

        int[] from = CurrentEarGains;
        int[] to = IsRightEar ? _working.LeftBandGainDb : _working.RightBandGainDb;
        Array.Copy(from, to, from.Length);

        CopyNote = IsRightEar
            ? "Right ear's band gains copied onto the left ear."
            : "Left ear's band gains copied onto the right ear.";
    }

    [RelayCommand]
    private void TogglePreview()
    {
        if (IsPreviewing)
        {
            ReleasePreview();
            return;
        }

        if (_eqStage is null)
        {
            PreviewBlockedMessage = "This device has no live audio engine to preview through.";
            return;
        }

        if (_engine is null || _engine.State is not EngineState.Running)
        {
            PreviewBlockedMessage = "Amplification is not running. Start it on the Home page — the preview listens to live audio.";
            return;
        }

        if (_headset is { IsHeadsetConnected: false })
        {
            PreviewBlockedMessage = "Connect headphones first. Previewing routes the microphone to the output — open speakers would feed back as a howl.";
            return;
        }

        PreviewBlockedMessage = null;
        IsPreviewing = true;
        ApplyPreviewAll();
    }

    [RelayCommand]
    private void Save()
    {
        if (IsReadOnly) return;

        if (string.IsNullOrWhiteSpace(Name))
        {
            SaveMessage = "Give the profile a name first.";
            return;
        }

        _working.Name = Name.Trim();

        if (IsNew)
        {
            Commit(_working);   // a new profile saves directly under its typed name
            return;
        }

        // Existing user profile: ask inline — overwrite in place, or keep the
        // original and store the edits as a copy. (Autos never get here.)
        SaveCopyName = $"{_original.Name} copy";
        SavePromptVisible = true;
    }

    [RelayCommand]
    private void Overwrite()
    {
        SavePromptVisible = false;
        Commit(_working);
    }

    [RelayCommand]
    private void SaveAsCopy()
    {
        SavePromptVisible = false;
        string copyName = string.IsNullOrWhiteSpace(SaveCopyName)
            ? $"{_original.Name} copy"
            : SaveCopyName.Trim();
        // A copy never steals the active spot — the same rule as Duplicate,
        // even when the edited original was (and stays) the active profile.
        Commit(_working.DeepCopy(copyName), allowActivation: false);
    }

    [RelayCommand]
    private void CancelSavePrompt() => SavePromptVisible = false;

    [RelayCommand]
    private void GoBack()
    {
        if (IsDirty && !IsReadOnly)
        {
            DiscardPromptVisible = true;
            return;
        }

        Leave();
    }

    [RelayCommand]
    private void ConfirmDiscard() => Leave();

    [RelayCommand]
    private void KeepEditing() => DiscardPromptVisible = false;

    /// <summary>Whether the working copy differs from the loaded profile.</summary>
    public bool IsDirty =>
        !string.Equals(Name.Trim(), _original.Name, StringComparison.Ordinal)
        || Math.Abs(Q - _original.Q) > 0.001
        || !_working.LeftBandGainDb.SequenceEqual(_original.LeftBandGainDb)
        || !_working.RightBandGainDb.SequenceEqual(_original.RightBandGainDb);

    private void Commit(EqProfile profile, bool allowActivation = true)
    {
        if (allowActivation && ActivateOnSave)
        {
            profile.IsActive = true;   // Save enforces the single-active invariant
        }

        profile.UpdatedAtUtc = DateTimeOffset.UtcNow;
        _store.Save(profile);
        ReleasePreview();          // hands the sound back (the service re-applies on Changed too)
        _navigation.GoBack();
    }

    private void Leave()
    {
        DiscardPromptVisible = false;
        ReleasePreview();
        _navigation.GoBack();
    }

    /// <summary>Stops previewing and restores the active profile's sound.</summary>
    private void ReleasePreview()
    {
        IsPreviewing = false;
        _service.ApplyActiveToEngine();
    }

    private void OnNavigationChanged(object? sender, ViewModelBase page)
    {
        if (ReferenceEquals(page, this)) return;
        ReleasePreview();
        SavePromptVisible = false;
        DiscardPromptVisible = false;
    }

    private int[] CurrentEarGains => IsRightEar ? _working.RightBandGainDb : _working.LeftBandGainDb;

    private void ApplyPreviewAll()
    {
        if (_eqStage is null) return;
        Equalizer eq = _eqStage.Equalizer;
        eq.SetQ(Q);
        int[] gains = CurrentEarGains;
        for (int band = 0; band < gains.Length; band++)
        {
            eq.SetBandGain(band, gains[band]);
        }
    }

    private void OnWorkingGainChanged(int band, double value)
    {
        if (_loading) return;
        int rounded = (int)Math.Round(value);
        CurrentEarGains[band] = rounded;

        // The link (Patch 39): while the ears are tied, the same band slot on
        // the far ear takes the value just written here. The preview needs no
        // second write — both arrays now agree, and an ear switch re-applies
        // whichever curve it shows.
        if (LinkEars)
        {
            int[] otherEar = IsRightEar ? _working.LeftBandGainDb : _working.RightBandGainDb;
            otherEar[band] = rounded;
        }

        if (IsPreviewing && _eqStage is not null)
        {
            _eqStage.Equalizer.SetBandGain(band, (float)value);
        }
    }

    private double ReadWorkingGain(int band) => CurrentEarGains[band];

    private void OnQChangedFromView(double value)
    {
        _working.Q = value;
        if (IsPreviewing && _eqStage is not null)
        {
            _eqStage.Equalizer.SetQ(value);
        }
    }

    /// <summary>Mirrors the preview state into the shared gate so the ambient
    /// auto-switch service parks scene switches while the preview runs and
    /// applies them the moment it releases (the gate raises its Changed event
    /// on every flip, exactly like the old editor.PropertyChanged watch).</summary>
    partial void OnIsPreviewingChanged(bool value) => _previewGate?.IsPreviewing = value;

    partial void OnQChanged(double value) => OnQChangedFromView(value);

    partial void OnNameChanged(string value) => _working.Name = value;

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SettingsViewModel.ShowExtended)) return;
        RebuildBands();
    }

    /// <summary>Rebuilds the band rows from Audiogram.Frequencies, filtered by
    /// the extended-frequency preference. Rows always read their value from
    /// the current ear's array, so a rebuild never loses edits.</summary>
    private void RebuildBands()
    {
        _loading = true;
        try
        {
            var rows = new List<EqBandViewModel>();
            bool showExtended = _settings.ShowExtended;
            for (int band = 0; band < Audiogram.Frequencies.Length; band++)
            {
                int hz = Audiogram.Frequencies[band];
                if (!showExtended && Audiogram.IsExtended(hz)) continue;

                int capturedBand = band;   // per-row closure over its own index
                rows.Add(new EqBandViewModel(band, hz, Audiogram.IsExtended(hz),
                    () => ReadWorkingGain(capturedBand),
                    v => OnWorkingGainChanged(capturedBand, v)));
            }

            Bands = new ObservableCollection<EqBandViewModel>(rows);
        }
        finally
        {
            _loading = false;
        }
    }
}
