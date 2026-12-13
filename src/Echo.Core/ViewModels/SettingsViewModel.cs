using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;

namespace Echo.Core.ViewModels;

/// <summary>Settings. Phase 5 brings full persistence and presets; for now the
/// page hosts the 24-hour editing window for the normal-hearing audiogram,
/// the extended-frequency visibility preference (125 Hz / 3 kHz), the auto
/// EQ profile controls and the Phase 5.1 ambient auto-switch toggle.
/// SettingsViewModel owns the IViewOptions-backed preferences so every card
/// and the pages that mirror them share one source of truth.</summary>
public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly IEditingWindow _editingWindow;
    private readonly IViewOptions _viewOptions;
    private readonly EqProfileService? _eqService;
    private readonly ILatencyProbe? _latencyProbe;
    private readonly IAudioEngine? _engine;
    private readonly AmbientAutoSwitchService? _ambient;

    public SettingsViewModel(IEditingWindow editingWindow, IViewOptions viewOptions,
        EqProfileService? eqService = null,
        ILatencyProbe? latencyProbe = null,
        IAudioEngine? engine = null,
        AmbientAutoSwitchService? ambient = null)
    {
        _editingWindow = editingWindow;
        _viewOptions = viewOptions;
        _eqService = eqService;
        _latencyProbe = latencyProbe;
        _engine = engine;
        _ambient = ambient;
        RefreshWindow();
        ShowExtended = _viewOptions.ShowExtendedFrequencies;
        if (ambient is not null)
        {
            AmbientAutoSwitch = ambient.IsEnabled;
            ambient.StateChanged += OnAmbientStateChanged;
            RefreshAmbientNote();
        }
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

    // ---- Ambient auto-switch (Phase 5.1) ------------------------------------

    /// <summary>Whether the ambient auto-switch card is functional on this
    /// head — false in unit tests / heads without a classifier stage.</summary>
    public bool HasAmbient => _ambient is not null;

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
        _ambient.IsEnabled = AmbientAutoSwitch;   // persists via IViewOptions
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
                          + "Activating a profile you tuned yourself also switches this off.";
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
