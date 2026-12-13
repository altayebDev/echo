using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;
using Echo.Core.Audio.Pipeline;

namespace Echo.Core.ViewModels;

public partial class HomeViewModel : ViewModelBase
{
    /// <summary>Each volume slider stage covers this many percent (0–500, 500–1000, 1000–1500).</summary>
    public const int StageSpanPercent = 500;

    /// <summary>3 stages × 500 % — matches GainStage.MaxGain (15.0×).</summary>
    public const int MaxVolumePercent = 3 * StageSpanPercent;

    private readonly IAudioEngine _engine;
    private readonly GainStage? _gainStage;
    private readonly AmbientAutoSwitchService? _ambient;
    private readonly SynchronizationContext? _uiContext;

    public HomeViewModel(IAudioEngine engine, GainStage? gainStage = null,
        AmbientAutoSwitchService? ambient = null)
    {
        _engine = engine;
        _gainStage = gainStage;
        _ambient = ambient;
        _uiContext = SynchronizationContext.Current;   // captured on the UI thread
        _engine.StateChanged += OnEngineStateChanged;
        if (ambient is not null) ambient.StateChanged += OnAmbientStateChanged;
        Refresh();
        SyncProxies();
        ListeningControls.ToggleListening = () => ToggleEngineCommand.Execute(null);
    }

    public override string Title => "Home";

    [ObservableProperty]
    private string _engineStatus = "Stopped";

    [ObservableProperty]
    private string _pipelineDescription =
        "Microphone → lock-free ring → 9-band EQ → master volume → headphones";

    [ObservableProperty]
    private string? _lastError;

    /// <summary>Phase 5.1 ambient chip text — empty when the chip is hidden.</summary>
    [ObservableProperty]
    private string _ambientStatus = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStage2))]
    [NotifyPropertyChangedFor(nameof(ShowStage3))]
    private int _volumePercent = 100;   // 100 % = unity gain (1.0)

    // The three visible sliders share one underlying volume. Each proxy always
    // sits strictly inside its own slider's [Minimum, Maximum], so Avalonia never
    // coerces an out-of-range value and echoes the coerced result back over the
    // source of truth (the classic multi-range-slider feedback bug).
    [ObservableProperty]
    private int _stage1;   // 0–500

    [ObservableProperty]
    private int _stage2;   // 500–1000

    [ObservableProperty]
    private int _stage3;   // 1000–1500

    private bool _syncingProxies;

    /// <summary>The second slider appears once the first reaches its 500 % end.</summary>
    public bool ShowStage2 => VolumePercent >= StageSpanPercent;

    /// <summary>The third slider appears once the second reaches its 1000 % end.</summary>
    public bool ShowStage3 => VolumePercent >= 2 * StageSpanPercent;

    // Slider → GainStage. 0 = mute, 100 = unity (no change), 1500 = 15.0× ceiling.
    partial void OnVolumePercentChanged(int value)
    {
        _gainStage?.Gain = Math.Clamp(value, 0, MaxVolumePercent) / 100f;
        SyncProxies();
    }

    partial void OnStage1Changed(int value) => SetVolumeFromSlider(value);
    partial void OnStage2Changed(int value) => SetVolumeFromSlider(value);
    partial void OnStage3Changed(int value) => SetVolumeFromSlider(value);

    private void SetVolumeFromSlider(int value)
    {
        if (_syncingProxies || value == VolumePercent) return;
        VolumePercent = Math.Clamp(value, 0, MaxVolumePercent);
    }

    private void SyncProxies()
    {
        if (_syncingProxies) return;
        _syncingProxies = true;
        try
        {
            Stage1 = Math.Min(VolumePercent, StageSpanPercent);
            Stage2 = Math.Clamp(VolumePercent, StageSpanPercent, 2 * StageSpanPercent);
            Stage3 = Math.Clamp(VolumePercent, 2 * StageSpanPercent, 3 * StageSpanPercent);
        }
        finally
        {
            _syncingProxies = false;
        }
    }

    public bool IsRunning => _engine.State
        is EngineState.Running or EngineState.Starting or EngineState.Stopping;

    [RelayCommand]
    private void ToggleEngine()
    {
        try
        {
            // Failed counts as stopped: pressing Start again makes a fresh
            // attempt — which also clears the stale error banner.
            if (_engine.State is EngineState.Stopped or EngineState.Failed) _engine.Start();
            else _engine.Stop();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
        Refresh();
    }

    private void OnEngineStateChanged(object? sender, EventArgs e)
    {
        if (SynchronizationContext.Current == _uiContext) Refresh();
        else _uiContext?.Post(_ => Refresh(), null);
    }

    private void Refresh()
    {
        EngineStatus = _engine.State.ToString();
        LastError = _engine.LastError?.Message;
        OnPropertyChanged(nameof(IsRunning));
        RefreshAmbientStatus();
    }

    private void OnAmbientStateChanged(object? sender, EventArgs e)
    {
        if (SynchronizationContext.Current == _uiContext) RefreshAmbientStatus();
        else _uiContext?.Post(_ => RefreshAmbientStatus(), null);
    }

    /// <summary>The Phase 5.1 ambient chip: visible only while the engine runs
    /// AND auto-switching is on — otherwise the string is empty and the view
    /// hides the caption (IsVisible on a non-empty string).</summary>
    private void RefreshAmbientStatus()
    {
        if (_ambient is null || !_ambient.IsEnabled || !IsRunning)
        {
            AmbientStatus = "";
            return;
        }

        string active = _ambient.ActiveProfileName ?? "no profile";
        AmbientStatus = $"Ambient: {_ambient.SceneLabel} · {active}";
    }
}
