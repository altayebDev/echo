using System.Globalization;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;

namespace Echo.Core.ViewModels;

public partial class HomeViewModel : ViewModelBase
{
    /// <summary>Each volume slider stage covers this many percent
    /// (0–1000, 1000–2000, 2000–3000 — Patch 40 doubled the old 500 % span
    /// so each stage carries 1000 %).</summary>
    public const int StageSpanPercent = 1000;

    /// <summary>The second stage's top end: twice the span (2000 %). Lives
    /// beside StageSpanPercent so the stage sliders in the view can bind via
    /// x:Static and the three ranges can never drift apart again.</summary>
    public const int Stage2TopPercent = 2 * StageSpanPercent;

    /// <summary>3 stages × 1000 % — matches GainStage.MaxGain (30.0×).</summary>
    public const int MaxVolumePercent = 3 * StageSpanPercent;

    // The slider bounds as doubles: Avalonia's RangeBase.Minimum/Maximum are
    // Double properties and its XAML compiler will not coerce an x:Static
    // Int32 into them (AVLN3000 — a plain Binding converts at runtime, a
    // static member reference must already be the right type). These mirror
    // the int consts above, so the single source of truth stays here.
    public static readonly double Stage1SliderMax = StageSpanPercent;
    public static readonly double Stage2SliderMin = StageSpanPercent;
    public static readonly double Stage2SliderMax = Stage2TopPercent;
    public static readonly double Stage3SliderMin = Stage2TopPercent;
    public static readonly double VolumeCeilingSliderMax = MaxVolumePercent;

    private readonly IAudioEngine _engine;
    private readonly GainStage? _gainStage;
    private readonly HowlAutoDuck? _howlDuck;
    private readonly AmbientAutoSwitchService? _ambient;
    private readonly IHeadsetMonitor? _headset;
    private readonly AudioInputSelector? _inputSelector;
    private readonly IAppSettings? _settings;
    private readonly SynchronizationContext? _uiContext;
    private readonly Timer? _headsetPoll;

    public HomeViewModel(IAudioEngine engine, GainStage? gainStage = null,
        HowlAutoDuck? howlDuck = null, AmbientAutoSwitchService? ambient = null,
        IHeadsetMonitor? headset = null, AudioInputSelector? inputSelector = null,
        IAppSettings? settings = null)
    {
        _engine = engine;
        _gainStage = gainStage;
        _howlDuck = howlDuck;
        _ambient = ambient;
        _headset = headset;
        _inputSelector = inputSelector;
        _settings = settings;
        _uiContext = SynchronizationContext.Current;   // captured on the UI thread
        _engine.StateChanged += OnEngineStateChanged;
        if (ambient is not null) ambient.StateChanged += OnAmbientStateChanged;
        if (inputSelector is not null) inputSelector.ModeChanged += OnInputModeChanged;
        // Patch 32: the duck chip listens to the controller (a registration
        // the Android head makes; heads without a guard pass null and the
        // chip stays hidden forever).
        if (howlDuck is not null) howlDuck.Changed += OnHowlDuckChanged;

        // Phase 5.4: the persisted volume ceiling narrows the gain stage's
        // range BEFORE the last volume is restored, so a ceiling lowered while
        // the user was away clamps the restored volume in the same breath.
        if (_gainStage is not null) _gainStage.Ceiling = VolumeCeilingPercent / 100f;
        VolumePercent = Math.Clamp(settings?.LastVolumePercent ?? 100, 0, VolumeCeilingPercent);

        Refresh();
        SyncProxies();
        ListeningControls.ToggleListening = () => ToggleEngineCommand.Execute(null);

        // Feedback guard (Patch 10): the pipeline feeds the microphone straight
        // to the output, and with no headphones attached the open speaker loops
        // it back into a howl. The warning refreshes on every engine state
        // change AND on this 2 s poll, so plugging headphones in clears it
        // without any other event. Cheap: one AudioManager query per tick, and
        // only while the engine runs (the callback no-ops when stopped).
        _headsetPoll = headset is null ? null : new Timer(_ => PollHeadset(), null, 2000, 2000);
    }

    public override string Title => "Home";

    /// <summary>Phase 5.3 input selector. Visible only on desktop heads —
    /// Android never registers a system-audio pipeline, so HasSystemAudio is
    /// false there and the card hides itself.</summary>
    public bool ShowInputSelector => _inputSelector is { HasSystemAudio: true };

    /// <summary>Phase 5.3 what the pipeline captures (Microphone on heads
    /// without the selector).</summary>
    public AudioInputMode InputMode => _inputSelector?.Mode ?? AudioInputMode.Microphone;

    /// <summary>System audio needs headphones on: the loopback signal is
    /// already at listening level, so open speakers get the whole boost
    /// directly. The radio button disables itself until something is plugged
    /// in (and the poll below re-checks live).</summary>
    public bool CanSelectSystemAudio => _headset?.IsHeadsetConnected ?? true;

    /// <summary>RadioButton bindings for the two inputs. Setting one to true
    /// switches the selector (an uncheck of the other radio is ignored);
    /// SwitchTo applies the mode and ModeChanged drives the properties back.</summary>
    public bool IsMicrophoneInput
    {
        get => InputMode == AudioInputMode.Microphone;
        set
        {
            if (value && _inputSelector is not null) _inputSelector.SwitchTo(AudioInputMode.Microphone);
        }
    }

    public bool IsSystemAudioInput
    {
        get => InputMode == AudioInputMode.SystemAudio;
        set
        {
            // The VM holds the gate, not just the disabled radio button: a
            // system-audio switch without headphones on never reaches the
            // selector, whatever the UI does.
            if (value && _inputSelector is not null && CanSelectSystemAudio)
                _inputSelector.SwitchTo(AudioInputMode.SystemAudio);
        }
    }

    private void OnInputModeChanged(object? sender, AudioInputMode mode)
    {
        // Phase 5.4: the last-used input survives a restart (desktop). The
        // write is its own gate — restoring SystemAudio happens only from the
        // startup glue, which checks the headset first, exactly like the
        // radio button below.
        if (_settings is not null) _settings.LastInputMode = mode;

        void Apply()
        {
            OnPropertyChanged(nameof(IsMicrophoneInput));
            OnPropertyChanged(nameof(IsSystemAudioInput));
            PipelineDescription = mode == AudioInputMode.SystemAudio
                ? "System audio → lock-free ring → 9-band EQ → per-band compression → master volume → headphones"
                : "Microphone → lock-free ring → 9-band EQ → per-band compression → master volume → headphones";
        }
        if (SynchronizationContext.Current == _uiContext) Apply();
        else _uiContext?.Post(_ => Apply(), null);
    }

    [ObservableProperty]
    private string _engineStatus = "Stopped";

    [ObservableProperty]
    private string _pipelineDescription =
        "Microphone → lock-free ring → 9-band EQ → per-band compression → master volume → headphones";

    [ObservableProperty]
    private string? _lastError;

    /// <summary>Phase 5.1 ambient chip text — empty when the chip is hidden.</summary>
    [ObservableProperty]
    private string _ambientStatus = "";

    /// <summary>Amber feedback warning (Patch 10) — empty when hidden. The view
    /// shows it while amplification runs with no headphones attached: the open
    /// speaker + open microphone loop howls above roughly unity gain.</summary>
    [ObservableProperty]
    private string _feedbackWarning = "";

    /// <summary>Howl auto-duck chip (Patch 32) — empty when hidden. Shown
    /// while the belt-and-braces controller holds the master gain down: the
    /// notch bank was crowded and the limiter was riding its ceiling for long
    /// enough that lowering the loop gain beat planting a seventh notch that
    /// does not exist. Any volume control press clears it.</summary>
    [ObservableProperty]
    private string _howlDuckStatus = "";

    /// <summary>Phase 5.4 safety limit: the loudest volume the UI and the
    /// engine allow (100–3000 %; persisted in settings, re-clamped there on
    /// load). Read live from settings, so a ceiling lowered in this session
    /// clamps the very next slider move or step button — and the gain stage
    /// obeys immediately via its Ceiling, while the slider's reach updates on
    /// the next Home visit.</summary>
    public int VolumeCeilingPercent =>
        Math.Clamp(_settings?.MaxVolumePercent ?? MaxVolumePercent, 100, MaxVolumePercent);

    /// <summary>The stage-3 slider's reach follows the ceiling (stage 1 and 2
    /// keep their fixed 1000/2000 ranges — the ceiling can only shrink the
    /// top end, and ShowStage2/3 already hide stages the volume can't reach).</summary>
    public int Stage3Max => VolumeCeilingPercent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStage2))]
    [NotifyPropertyChangedFor(nameof(ShowStage3))]
    private int _volumePercent = 100;   // 100 % = unity gain (1.0)

    // The three visible sliders share one underlying volume. Each proxy always
    // sits strictly inside its own slider's [Minimum, Maximum], so Avalonia never
    // coerces an out-of-range value and echoes the coerced result back over the
    // source of truth (the classic multi-range-slider feedback bug).
    [ObservableProperty]
    private int _stage1;   // 0–1000

    [ObservableProperty]
    private int _stage2;   // 1000–2000

    [ObservableProperty]
    private int _stage3;   // 2000–3000

    private bool _syncingProxies;

    /// <summary>The second slider appears once the first reaches its 1000 % end.</summary>
    public bool ShowStage2 => VolumePercent >= StageSpanPercent;

    /// <summary>The third slider appears once the second reaches its 2000 % end.</summary>
    public bool ShowStage3 => VolumePercent >= 2 * StageSpanPercent;

    // Slider → GainStage. 0 = mute, 100 = unity (no change), ceiling = the
    // persisted safety limit (default 3000 = 30.0×). Every control funnels
    // through here — sliders, −/+ steps, the 100 % reset — which also makes
    // it the one place to tell the duck the user spoke (Patch 32): raising
    // the volume after an auto-duck releases the duck and clears its chip.
    partial void OnVolumePercentChanged(int value)
    {
        _howlDuck?.NotifyUserVolumeChanged();
        int clamped = Math.Clamp(value, 0, VolumeCeilingPercent);
        _gainStage?.Gain = clamped / 100f;
        if (_settings is not null) _settings.LastVolumePercent = clamped;
        SyncProxies();
    }

    partial void OnStage1Changed(int value) => SetVolumeFromSlider(value);
    partial void OnStage2Changed(int value) => SetVolumeFromSlider(value);
    partial void OnStage3Changed(int value) => SetVolumeFromSlider(value);

    private void SetVolumeFromSlider(int value)
    {
        if (_syncingProxies || value == VolumePercent) return;
        VolumePercent = Math.Clamp(value, 0, VolumeCeilingPercent);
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

    /// <summary>Step for the volume −/+ buttons (Patch 19), in percent points.
    /// 10 matches the sliders' TickFrequency, so every press lands on a tick
    /// mark — the same grid the slider now snaps to.</summary>
    public const int VolumeStepPercent = 10;

    /// <summary>One step louder. Clamped at the persisted ceiling.</summary>
    [RelayCommand]
    private void VolumeStepUp() =>
        VolumePercent = Math.Clamp(VolumePercent + VolumeStepPercent, 0, VolumeCeilingPercent);

    /// <summary>One step quieter. Clamped at mute.</summary>
    [RelayCommand]
    private void VolumeStepDown() =>
        VolumePercent = Math.Clamp(VolumePercent - VolumeStepPercent, 0, MaxVolumePercent);

    /// <summary>Back to unity (100 %) — the exact passthrough point that is
    /// fiddly to hit by dragging a 240 px slider across 1000 %.</summary>
    [RelayCommand]
    private void VolumeReset() => VolumePercent = 100;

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
        RefreshFeedbackWarning();
    }

    private void OnAmbientStateChanged(object? sender, EventArgs e)
    {
        if (SynchronizationContext.Current == _uiContext) RefreshAmbientStatus();
        else _uiContext?.Post(_ => RefreshAmbientStatus(), null);
    }

    /// <summary>The duck chip mirrors the controller's state. Fires on the
    /// timer thread — marshalled to the UI context like every other
    /// cross-thread arrival in this view model.</summary>
    private void OnHowlDuckChanged(object? sender, HowlDuckEventArgs e)
    {
        void Apply()
        {
            HowlDuckStatus = e.Engaged
                ? $"Howl dampened -{e.DuckDb.ToString("F0", CultureInfo.InvariantCulture)} dB — Echo is lowering the volume to break the whistle. Raise it back when the sound stays clean."
                : "";
        }
        if (SynchronizationContext.Current == _uiContext) Apply();
        else _uiContext?.Post(_ => Apply(), null);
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

    /// <summary>One headset poll tick. Runs on a thread-pool thread; the
    /// decision is marshalled to the UI context the VM was built on. Public so
    /// tests can drive the poll without waiting on the real 2 s timer.</summary>
    public void PollHeadset()
    {
        if (SynchronizationContext.Current == _uiContext || _uiContext is null)
        {
            RefreshFeedbackWarning();
        }
        else
        {
            _uiContext.Post(_ => RefreshFeedbackWarning(), null);
        }
    }

    /// <summary>The feedback warning: shown while amplification runs with no
    /// headphones attached. Phase 5.3: only in microphone mode — the loopback
    /// source captures what the computer plays, so there is no open mic in
    /// that loop and no acoustic howl. Stop listening (or plug in) and it
    /// clears — both paths land here, via the engine's StateChanged and the
    /// 2 s poll, which also re-checks the system-audio gate below.</summary>
    public void RefreshFeedbackWarning()
    {
        OnPropertyChanged(nameof(CanSelectSystemAudio));   // headset plugged/unplugged → radio gate
        bool risky = IsRunning && InputMode == AudioInputMode.Microphone
            && _headset is { IsHeadsetConnected: false };
        FeedbackWarning = risky
            ? "No headphones connected — open speakers feed the microphone back into a howl. Connect headphones, or keep the volume low."
            : "";
    }
}
