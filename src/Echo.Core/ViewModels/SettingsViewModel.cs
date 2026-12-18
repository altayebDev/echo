using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;

namespace Echo.Core.ViewModels;

/// <summary>Settings. The page hosts the extended-frequency visibility
/// preference (125 Hz / 3 kHz), the auto EQ profile controls, the Phase 5.1
/// ambient auto-switch toggle with its quiet/loud scene-profile assignments
/// and sensitivity, and — closing the old hint's Phase 5 promise (5.4) —
/// the safety-limits card (master-volume ceiling, EQ boost ceiling) and the
/// compression toggle.
/// SettingsViewModel owns the IAppSettings-backed preferences so every card
/// and the pages that mirror them share one source of truth. The audio-stage
/// singletons are optional (unit tests pass null): when present, a ceiling
/// change is applied to the live engine immediately, not just persisted.</summary>
public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly IAppSettings _viewOptions;
    private readonly EqProfileService? _eqService;
    private readonly ILatencyProbe? _latencyProbe;
    private readonly IAudioEngine? _engine;
    private readonly AmbientAutoSwitchService? _ambient;
    private readonly IEqProfileStore? _profileStore;
    private readonly GainStage? _gainStage;
    private readonly CompressorStage? _compressor;
    private readonly AmbientClassifierStage? _classifier;
    private readonly FeedbackSuppressorStage? _howlGuard;
    private readonly SoftLimiterStage? _limiter;
    private readonly HowlAutoDuck? _howlDuck;

    public SettingsViewModel(IAppSettings viewOptions,
        EqProfileService? eqService = null,
        ILatencyProbe? latencyProbe = null,
        IAudioEngine? engine = null,
        AmbientAutoSwitchService? ambient = null,
        IEqProfileStore? profileStore = null,
        GainStage? gainStage = null,
        CompressorStage? compressor = null,
        AmbientClassifierStage? classifier = null,
        FeedbackSuppressorStage? howlGuard = null,
        SoftLimiterStage? limiter = null,
        HowlAutoDuck? howlDuck = null)
    {
        _viewOptions = viewOptions;
        _eqService = eqService;
        _latencyProbe = latencyProbe;
        _engine = engine;
        _ambient = ambient;
        _profileStore = profileStore;
        _gainStage = gainStage;
        _compressor = compressor;
        _classifier = classifier;
        _howlGuard = howlGuard;
        _limiter = limiter;
        _howlDuck = howlDuck;
        ShowExtended = _viewOptions.ShowExtendedFrequencies;

        // Field writes, not property writes: the ctor mirrors persisted state
        // and must not fire the change hooks (which write settings and touch
        // the live engine back).
        _volumeCeilingPercent = Math.Clamp(viewOptions.MaxVolumePercent, 100, HomeViewModel.MaxVolumePercent);
        _maxEqBoostDb = (int)Math.Clamp(viewOptions.MaxEqBoostDb, 0f, 40f);
        _ambientSensitivityDb = (int)Math.Clamp(viewOptions.AmbientSensitivityOffsetDb,
            -AmbientClassifierStage.MaxSensitivityOffsetDb, AmbientClassifierStage.MaxSensitivityOffsetDb);
        _compressionEnabled = viewOptions.CompressionEnabled;
        _howlGuardEnabled = viewOptions.HowlGuardEnabled;
        _howlAutoDuckEnabled = viewOptions.HowlAutoDuckEnabled;
        _limiterEnabled = viewOptions.LimiterEnabled;
        _usePhoneMic = viewOptions.AllowPhoneMic;

        if (ambient is not null)
        {
            AmbientAutoSwitch = ambient.IsEnabled;
            ambient.StateChanged += OnAmbientStateChanged;
            RefreshAmbientNote();
        }

        if (_profileStore is not null)
        {
            _profileStore.Changed += OnProfileStoreChanged;
            RefreshScenePickers();
        }
    }

    public override string Title => "Settings";

    public string Hint => "Your preferences persist across launches — volume, input, profiles, limits. " +
                          "The safety limits below cap how loud Echo can ever go.";

    /// <summary>Whether the audiogram chart/table also show the extended
    /// frequencies (125 Hz and 3 kHz). Persisted via IAppSettings; the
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
    /// patient audiogram — also the way back after deleting them.</summary>
    [RelayCommand]
    private void RegenerateAutoEq()
    {
        _eqService?.RegenerateAutos();
        EqNote = "Auto profiles regenerated from the current audiogram (Everyday -auto is active unless another profile is).";
    }

    /// <summary>Deletes both "-auto" profiles. They are derived data: they come
    /// back automatically the next time the audiogram changes.</summary>
    [RelayCommand]
    private void DeleteAutoEq()
    {
        _eqService?.DeleteAutos();
        EqNote = "Auto profiles removed. They will come back when the audiogram changes, or via Regenerate.";
    }

    // ---- Ambient auto-switch (Phase 5.1) ------------------------------------

    /// <summary>Whether the ambient auto-switch card is functional on this
    /// head — false in unit tests / heads without a classifier stage.</summary>
    public bool HasAmbient => _ambient is not null;

    /// <summary>Whether the sensitivity slider is functional — needs the
    /// classifier stage (Phase 5.4).</summary>
    public bool HasAmbientSensitivity => _classifier is not null;

    /// <summary>Toggle state mirror of the service's persisted flag.</summary>
    [ObservableProperty]
    public partial bool AmbientAutoSwitch { get; set; }

    [ObservableProperty]
    public partial string? AmbientNote { get; set; }

    [RelayCommand]
    private void ToggleAmbientAuto()
    {
        if (_ambient is null) return;
        AmbientAutoSwitch = !AmbientAutoSwitch;
        _ambient.IsEnabled = AmbientAutoSwitch;   // persists via IAppSettings
        RefreshAmbientNote();
    }

    private void OnAmbientStateChanged(object? sender, EventArgs e)
    {
        AmbientAutoSwitch = _ambient?.IsEnabled ?? false;   // manual overrides shut it off — follow
        RefreshAmbientNote();
    }

    private void RefreshAmbientNote()
    {
        if (_ambient is null) return;

        if (!_ambient.IsEnabled)
        {
            AmbientNote = "Off — Echo never changes profiles on its own. "
                          + "Activating a profile that is not one of the two scene profiles also switches this off.";
            return;
        }

        string scene = _ambient.Scene == Audio.Pipeline.AmbientScene.Loud
            ? "Loud environment detected"
            : "Quiet environment detected";
        string active = _ambient.ActiveProfileName is null
            ? "no active profile"
            : $"{_ambient.ActiveProfileName} is active";
        AmbientNote = $"{scene} · {active}.";
    }

    // ---- Scene profile assignments (Patch 16) -------------------------------

    /// <summary>Whether the quiet/loud pickers are functional on this head —
    /// needs both the ambient service and the profile store.</summary>
    public bool HasScenePickers => _ambient is not null && _profileStore is not null;

    /// <summary>Every profile as a picker row (autos first, mirrors the EQ
    /// page). Rebuilt wholesale whenever the store changes.</summary>
    [ObservableProperty]
    public partial ObservableCollection<EqProfileItemViewModel>? SceneProfiles { get; set; }

    [ObservableProperty]
    public partial EqProfileItemViewModel? SelectedQuietProfile { get; set; }

    [ObservableProperty]
    public partial EqProfileItemViewModel? SelectedLoudProfile { get; set; }

    /// <summary>Rebuilds the picker rows and re-resolves the selections from
    /// the persisted assignments (assigned profile by Id, else the named
    /// "-auto"). Runs on construction and after every profile-store change.</summary>
    private void RefreshScenePickers()
    {
        if (_profileStore is null) return;

        IReadOnlyList<EqProfileItemViewModel> items =
            _profileStore.LoadAll().Select(p => new EqProfileItemViewModel(p)).ToList();
        SceneProfiles = new ObservableCollection<EqProfileItemViewModel>(items);

        Guid? quietId = _ambient?.QuietProfileId;
        Guid? loudId = _ambient?.LoudProfileId;
        SelectedQuietProfile = ItemById(items, quietId, EqProfileService.EverydayAutoName);
        SelectedLoudProfile = ItemById(items, loudId, EqProfileService.PartyAutoName);
    }

    private static EqProfileItemViewModel? ItemById(
        IReadOnlyList<EqProfileItemViewModel> items, Guid? id, string fallbackAutoName) =>
        items.FirstOrDefault(p => p.Profile.Id == id)
        ?? items.FirstOrDefault(p => p.Profile.IsAuto && p.Name == fallbackAutoName);

    partial void OnSelectedQuietProfileChanged(EqProfileItemViewModel? value)
    {
        if (_ambient is null) return;
        // Picking the scene's own generated "-auto" profile clears the
        // assignment (null = follow the audiogram again); picking any other
        // profile assigns it by Id.
        Guid? id = value is not null && !(value.Profile.IsAuto && value.Profile.Name == EqProfileService.EverydayAutoName)
            ? value.Profile.Id
            : null;
        if (id != _ambient.QuietProfileId)
        {
            _ambient.QuietProfileId = id;   // persists via IAppSettings
        }
    }

    partial void OnSelectedLoudProfileChanged(EqProfileItemViewModel? value)
    {
        if (_ambient is null) return;
        Guid? id = value is not null && !(value.Profile.IsAuto && value.Profile.Name == EqProfileService.PartyAutoName)
            ? value.Profile.Id
            : null;
        if (id != _ambient.LoudProfileId)
        {
            _ambient.LoudProfileId = id;   // persists via IAppSettings
        }
    }

    private void OnProfileStoreChanged(object? sender, EventArgs e) => RefreshScenePickers();

    // ---- Safety limits (Phase 5.4) -------------------------------------------

    /// <summary>Master-volume ceiling, percent (100–3000). Persisted; also
    /// narrows the gain stage immediately, so live audio obeys before the
    /// user ever leaves this page. Home re-reads the ceiling per clamp.</summary>
    [ObservableProperty]
    private int _volumeCeilingPercent;

    partial void OnVolumeCeilingPercentChanged(int value)
    {
        int clamped = Math.Clamp(value, 100, HomeViewModel.MaxVolumePercent);
        _viewOptions.MaxVolumePercent = clamped;
        if (_gainStage is not null) _gainStage.Ceiling = clamped / 100f;
        OnPropertyChanged(nameof(VolumeCeilingText));
    }

    /// <summary>Live readout riding the master-volume ceiling's thumb —
    /// "3000 %" at the shipped top. Western digits on every locale (CA1305,
    /// the same invariant-digits contract as the audiogram labels).</summary>
    public string VolumeCeilingText =>
        VolumeCeilingPercent.ToString(CultureInfo.InvariantCulture) + " %";

    /// <summary>EQ boost ceiling, whole dB (0–40). Persisted and re-applied
    /// to the engine right away — the active profile's boosts drop to the
    /// new ceiling without waiting for the next profile change.</summary>
    [ObservableProperty]
    private int _maxEqBoostDb;

    partial void OnMaxEqBoostDbChanged(int value)
    {
        _viewOptions.MaxEqBoostDb = Math.Clamp(value, 0f, 40f);
        _eqService?.ApplyActiveToEngine();
        OnPropertyChanged(nameof(EqBoostCeilingText));
    }

    /// <summary>Live readout riding the EQ boost ceiling's thumb — the
    /// missing number this round asked for: "+15 dB" at the whistle-line
    /// default, the "+" because the ceiling measures boosts above flat
    /// (0 dB = no band may boost at all). Western digits on every locale.</summary>
    public string EqBoostCeilingText =>
        "+" + MaxEqBoostDb.ToString(CultureInfo.InvariantCulture) + " dB";

    // ---- Processing preferences (Phase 5.4) ----------------------------------

    /// <summary>Whether the compression toggle is functional — needs the
    /// compressor stage (unit tests / heads without it hide the card).</summary>
    public bool HasCompression => _compressor is not null;

    /// <summary>Per-band compression (Phase 5.2's WDRC) on/off. Persisted;
    /// flips the live stage immediately so the change is audible at once.</summary>
    [ObservableProperty]
    private bool _compressionEnabled;

    partial void OnCompressionEnabledChanged(bool value)
    {
        _viewOptions.CompressionEnabled = value;
        if (_compressor is not null) _compressor.Enabled = value;
    }

    // ---- Signal chain (Patch 38) ---------------------------------------------

    /// <summary>The four processors that can hand loudness back to the user
    /// (limiter, per-band compression, howl guard, howl auto-duck) each ship
    /// on and each flip its live stage the moment the toggle moves, the same
    /// contract the compression toggle established in 5.4. Heads without a
    /// stage hide their toggle via the Has… flags below — the desktop head
    /// has no howl guard or auto-duck (headphones do not howl); Android has
    /// all four.</summary>
    public bool HasHowlGuard => _howlGuard is not null;

    public bool HasHowlAutoDuck => _howlDuck is not null;

    public bool HasLimiter => _limiter is not null;

    /// <summary>Howl guard (Phase 5.1's adaptive notches) on/off. Persisted;
    /// flips the live stage immediately — a disable also empties the notch
    /// bank on the audio thread, so the guard is fully out of the chain
    /// within one burst (~10 ms).</summary>
    [ObservableProperty]
    private bool _howlGuardEnabled;

    partial void OnHowlGuardEnabledChanged(bool value)
    {
        _viewOptions.HowlGuardEnabled = value;
        if (_howlGuard is not null) _howlGuard.Enabled = value;
    }

    /// <summary>Howl auto-duck (Patch 32's −3 dB/s ramp) on/off. Persisted;
    /// flips the live controller immediately — a disable releases any held
    /// duck to unity on its next poll (≤ 1 s) and clears the Home chip.</summary>
    [ObservableProperty]
    private bool _howlAutoDuckEnabled;

    partial void OnHowlAutoDuckEnabledChanged(bool value)
    {
        _viewOptions.HowlAutoDuckEnabled = value;
        if (_howlDuck is not null) _howlDuck.Enabled = value;
    }

    /// <summary>Safety limiter (Phase 4.4's peak ceiling) on/off. Persisted;
    /// flips the live stage immediately.</summary>
    [ObservableProperty]
    private bool _limiterEnabled;

    partial void OnLimiterEnabledChanged(bool value)
    {
        _viewOptions.LimiterEnabled = value;
        if (_limiter is not null) _limiter.Enabled = value;
    }

    /// <summary>Ambient sensitivity, whole dB (−12…+12; 0 = the shipped
    /// thresholds). Persisted; slides the live classifier's thresholds too.</summary>
    [ObservableProperty]
    private int _ambientSensitivityDb;

    partial void OnAmbientSensitivityDbChanged(int value)
    {
        float clamped = Math.Clamp(value,
            -AmbientClassifierStage.MaxSensitivityOffsetDb, AmbientClassifierStage.MaxSensitivityOffsetDb);
        _viewOptions.AmbientSensitivityOffsetDb = clamped;
        if (_classifier is not null) _classifier.SensitivityOffsetDb = clamped;
        OnPropertyChanged(nameof(AmbientSensitivityText));
    }

    /// <summary>Live readout riding the sensitivity's thumb, signed: "+6 dB"
    /// is eager, "-3 dB" waits for genuinely loud rooms, "0 dB" the shipped
    /// threshold. Western digits on every locale.</summary>
    public string AmbientSensitivityText =>
        AmbientSensitivityDb.ToString("+0;-0;0", CultureInfo.InvariantCulture) + " dB";

    // ---- Microphone routing (Patch 26, device report round) -------------------

    /// <summary>Whether Echo may prefer the phone's built-in microphone over
    /// a connected headset's. Persisted; the Android capture head reads it
    /// on every Start, so the change is audible from the next Start listening
    /// (the same restart contract as a mid-run headset plug-in). There is no
    /// live stage to flip — the choice happens where the AudioRecord opens.</summary>
    [ObservableProperty]
    private bool _usePhoneMic;

    partial void OnUsePhoneMicChanged(bool value)
    {
        _viewOptions.AllowPhoneMic = value;
    }

    // ---- Latency diagnostics (Phase 4.4) -------------------------------------

    [ObservableProperty]
    public partial string? LatencyStatus { get; set; }

    /// <summary>True while the ~2 s probe runs — the measure button disables itself.</summary>
    [ObservableProperty]
    public partial bool MeasuringLatency { get; set; }

    [RelayCommand]
    private async Task MeasureLatencyAsync()
    {
        if (_latencyProbe is null)
        {
            LatencyStatus = "Latency measurement is not available on this device.";
            return;
        }

        if (_engine is { State: not EngineState.Stopped })
        {
            LatencyStatus = "Stop amplification first (Home) — the measurement plays its own test pings.";
            return;
        }

        MeasuringLatency = true;
        LatencyStatus = "Measuring — you will hear a few short pings. Keep the device still.";
        try
        {
            LatencyResult r = await Task.Run(_latencyProbe.Measure);
            LatencyStatus = r.Error is not null
                ? $"Measurement failed: {r.Error}"
                : r.Reliable
                    ? $"Round trip ≈ {r.MedianMs} ms (min {r.MinMs}, max {r.MaxMs}) across {r.ValidPings} pings."
                    : $"Not reliable — only {r.ValidPings} clean pings (min {r.MinMs}, max {r.MaxMs}). Raise the speaker volume, keep the device still, and try again.";
        }
        catch (Exception ex)
        {
            LatencyStatus = $"Measurement failed: {ex.Message}";
        }
        finally
        {
            MeasuringLatency = false;
        }
    }
}
