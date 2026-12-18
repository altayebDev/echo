using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// The staged volume: three sliders share one underlying value, each new stage
/// appears when the previous one reaches its end (500 %, 1000 %), and the value
/// reaches the GainStage as a linear multiplier (percent / 100).
/// </summary>
public sealed class HomeViewModelTests
{
    private sealed class FakeEngine : IAudioEngine
    {
        private EngineState _state = EngineState.Stopped;
        public EngineState State => _state;
        public PipelineMetrics Metrics => new(0, 0, 0);
        public Exception? LastError { get; set; }
        public int StartCount, StopCount;
        public event EventHandler? StateChanged;

        public void Start()
        {
            StartCount++;
            LastError = null;                       // fresh attempt clears the stale failure
            _state = EngineState.Running;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Stop()
        {
            StopCount++;
            _state = EngineState.Stopped;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void FailWith(string message)
        {
            LastError = new InvalidOperationException(message);
            _state = EngineState.Failed;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class FakeHeadset : IHeadsetMonitor
    {
        public bool Connected { get; set; } = false;
        public bool IsHeadsetConnected => Connected;
    }

    private static (HomeViewModel Vm, FakeEngine Engine, GainStage Gain) Build()
    {
        var engine = new FakeEngine();
        var gain = new GainStage();
        var vm = new HomeViewModel(engine, gain);
        return (vm, engine, gain);
    }

    private static (HomeViewModel Vm, FakeEngine Engine, FakeHeadset Headset) BuildWithHeadset(bool connected)
    {
        var engine = new FakeEngine();
        var headset = new FakeHeadset { Connected = connected };
        var vm = new HomeViewModel(engine, gainStage: null, ambient: null, headset: headset);
        return (vm, engine, headset);
    }

    // ---- staged slider reveal ---------------------------------------------

    [Fact]
    public void Only_the_first_slider_is_visible_below_1000_percent()
    {
        var (vm, _, _) = Build();

        Assert.Equal(100, vm.VolumePercent);
        Assert.False(vm.ShowStage2);
        Assert.False(vm.ShowStage3);
    }

    [Fact]
    public void Stage2_appears_at_1000_and_stage3_at_2000()
    {
        var (vm, _, _) = Build();

        vm.Stage1 = 1000;                           // first slider driven to its end
        Assert.True(vm.ShowStage2);
        Assert.False(vm.ShowStage3);
        Assert.Equal(1000, vm.VolumePercent);

        vm.Stage2 = 2000;                           // second slider driven to its end
        Assert.True(vm.ShowStage3);
        Assert.Equal(2000, vm.VolumePercent);
    }

    [Fact]
    public void Stages_disappear_again_when_the_value_drops_below_their_start()
    {
        var (vm, _, _) = Build();

        vm.Stage3 = 2200;
        Assert.True(vm.ShowStage2);
        Assert.True(vm.ShowStage3);

        vm.Stage3 = 1100;                           // drag back into stage-2 territory
        Assert.True(vm.ShowStage2);
        Assert.False(vm.ShowStage3);
        Assert.Equal(1100, vm.VolumePercent);

        vm.Stage2 = 999;                            // and back into stage-1 territory
        Assert.False(vm.ShowStage2);
        Assert.Equal(999, vm.VolumePercent);
    }

    // ---- shared value, no feedback corruption ------------------------------

    [Fact]
    public void Moving_one_slider_syncs_the_other_two_proxies()
    {
        var (vm, _, _) = Build();

        vm.Stage3 = 2200;

        Assert.Equal(2200, vm.VolumePercent);
        Assert.Equal(1000, vm.Stage1);              // pinned at its end
        Assert.Equal(2000, vm.Stage2);              // pinned at its end
        Assert.Equal(2200, vm.Stage3);

        vm.Stage2 = 1700;

        Assert.Equal(1700, vm.VolumePercent);
        Assert.Equal(1000, vm.Stage1);
        Assert.Equal(1700, vm.Stage2);
        Assert.Equal(2000, vm.Stage3);              // clamped to its range minimum
    }

    [Fact]
    public void A_narrowed_ceiling_caps_the_stages_reach()
    {
        var engine = new FakeEngine();
        var gain = new GainStage();
        var settings = new FakeSettings { MaxVolumePercent = 1500 };   // deliberately narrowed
        var vm = new HomeViewModel(engine, gain, settings: settings);

        Assert.Equal(1500, vm.Stage3Max);           // the stage-3 slider stops at the ceiling

        vm.Stage3 = 1500;                           // the stage's end is the ceiling
        Assert.Equal(1500, vm.VolumePercent);

        vm.VolumeStepUpCommand.Execute(null);       // +10 cannot push past it
        Assert.Equal(1500, vm.VolumePercent);
        Assert.Equal(15f, gain.Gain);               // and the engine obeys the same limit
    }

    // ---- gain reaches the pipeline -----------------------------------------

    [Fact]
    public void Volume_percent_becomes_the_linear_gain()
    {
        var (vm, _, gain) = Build();

        vm.Stage1 = 200;                            // +6 dB
        Assert.Equal(2f, gain.Gain);

        vm.Stage3 = 3000;                           // the top: 30.0×
        Assert.Equal(GainStage.MaxGain, gain.Gain);
        Assert.Equal(30f, gain.Gain);

        vm.Stage1 = 0;                              // mute
        Assert.Equal(0f, gain.Gain);
    }

    // ---- the red banner: a retry must clear it -----------------------------

    [Fact]
    public void Banner_shows_the_engine_failure()
    {
        var (vm, engine, _) = Build();

        // FailWith raises StateChanged synchronously; the view model refreshes
        // through its own event handler and surfaces the message.
        engine.FailWith("Bluetooth SCO link did not come up within 4 s");

        Assert.Equal("Failed", vm.EngineStatus);
        Assert.Equal(engine.LastError!.Message, vm.LastError);
    }

    [Fact]
    public void Pressing_start_again_from_Failed_makes_a_fresh_attempt()
    {
        var (vm, engine, _) = Build();
        engine.FailWith("SCO did not come up");
        Assert.NotNull(vm.LastError);               // the red banner is up

        vm.ToggleEngineCommand.Execute(null);       // engine.State == Failed → Start, not Stop

        Assert.Equal(1, engine.StartCount);
        Assert.Equal(0, engine.StopCount);
        Assert.Null(engine.LastError);              // the fresh attempt cleared it
        Assert.Null(vm.LastError);                  // → the red banner is gone
        Assert.Equal("Running", vm.EngineStatus);
    }

    [Fact]
    public void Pressing_start_from_Stopped_starts_and_pressing_again_stops()
    {
        var (vm, engine, _) = Build();

        vm.ToggleEngineCommand.Execute(null);
        Assert.Equal(1, engine.StartCount);

        vm.ToggleEngineCommand.Execute(null);
        Assert.Equal(1, engine.StopCount);
    }

    // ---- the feedback guard (Patch 10) --------------------------------------

    [Fact]
    public void Starting_without_headphones_raises_the_feedback_warning()
    {
        var (vm, engine, _) = BuildWithHeadset(connected: false);

        vm.ToggleEngineCommand.Execute(null);       // → Running, StateChanged → Refresh

        Assert.True(vm.IsRunning);
        Assert.Contains("No headphones", vm.FeedbackWarning);
        Assert.Contains("howl", vm.FeedbackWarning);
    }

    [Fact]
    public void Plugging_headphones_in_clears_the_warning_on_the_next_poll()
    {
        var (vm, engine, headset) = BuildWithHeadset(connected: false);
        vm.ToggleEngineCommand.Execute(null);
        Assert.NotEmpty(vm.FeedbackWarning);

        headset.Connected = true;                   // the user plugs in mid-run
        vm.PollHeadset();                           // the 2 s poll fires

        Assert.Equal("", vm.FeedbackWarning);
    }

    [Fact]
    public void Stopping_the_engine_clears_the_warning()
    {
        var (vm, engine, _) = BuildWithHeadset(connected: false);
        vm.ToggleEngineCommand.Execute(null);
        Assert.NotEmpty(vm.FeedbackWarning);

        vm.ToggleEngineCommand.Execute(null);       // → Stopped, StateChanged → Refresh

        Assert.Equal("", vm.FeedbackWarning);
    }

    [Fact]
    public void Headphones_connected_from_the_start_means_no_warning()
    {
        var (vm, engine, _) = BuildWithHeadset(connected: true);

        vm.ToggleEngineCommand.Execute(null);

        Assert.True(vm.IsRunning);
        Assert.Equal("", vm.FeedbackWarning);
    }

    // ---- volume nudge buttons (Patch 19) ----------------------------------

    [Fact]
    public void Step_buttons_walk_the_tick_grid_by_10()
    {
        var (vm, _, gain) = Build();
        Assert.Equal(100, vm.VolumePercent);        // starts at unity

        vm.VolumeStepUpCommand.Execute(null);
        Assert.Equal(110, vm.VolumePercent);
        Assert.Equal(1.1f, gain.Gain);

        vm.VolumeStepDownCommand.Execute(null);
        vm.VolumeStepDownCommand.Execute(null);
        Assert.Equal(90, vm.VolumePercent);
        Assert.Equal(0.9f, gain.Gain);
    }

    [Fact]
    public void Reset_returns_to_exactly_unity()
    {
        var (vm, _, gain) = Build();
        vm.VolumePercent = 437;                     // a drag that missed every mark

        vm.VolumeResetCommand.Execute(null);

        Assert.Equal(100, vm.VolumePercent);
        Assert.Equal(1.0f, gain.Gain);
        Assert.Equal(100, vm.Stage1);               // stage proxies follow
        Assert.False(vm.ShowStage2);
    }

    [Fact]
    public void Stepping_clamps_at_the_3000_ceiling_and_mute()
    {
        var (vm, _, _) = Build();
        vm.VolumePercent = HomeViewModel.MaxVolumePercent;

        vm.VolumeStepUpCommand.Execute(null);
        Assert.Equal(HomeViewModel.MaxVolumePercent, vm.VolumePercent);

        vm.VolumePercent = 0;
        vm.VolumeStepDownCommand.Execute(null);
        Assert.Equal(0, vm.VolumePercent);
    }

    // ---- Phase 5.3 input selector ------------------------------------------

    /// <summary>A real selector over two pipelines on recording fakes — the
    /// same shape the desktop head registers. Source is a local duplicate of
    /// the selector tests' fake (that class lives in a different namespace's
    /// file and is private there).</summary>
    private static AudioInputSelector BuildSelector(List<string> log)
    {
        RecordingLoopbackSource mic = new("mic", log);
        RecordingLoopbackSource sys = new("sys", log);
        RecordingLoopbackSink sink = new("sink", log);
        return new AudioInputSelector(
            new AudioPipeline(mic, sink, AudioFormat.Mono16Bit48k, stages: []),
            new AudioPipeline(sys, sink, AudioFormat.Mono16Bit48k, stages: []),
            []);
    }

    private sealed class RecordingLoopbackSource(string name, List<string> log) : IMicrophoneSource
    {
        public AudioFormat Format => AudioFormat.Mono16Bit48k;
        public void Start() => log.Add($"{name}.Start");
        public void Stop() => log.Add($"{name}.Stop");
        public int Read(short[] buffer, int frames, int timeoutMs)
        {
            Array.Clear(buffer, 0, frames);
            return frames;
        }
    }

    private sealed class RecordingLoopbackSink(string name, List<string> log) : IHeadsetSink
    {
        public AudioFormat Format => AudioFormat.Mono16Bit48k;
        public void Start() => log.Add($"{name}.Start");
        public void Stop() => log.Add($"{name}.Stop");
        public void Write(short[] buffer, int frames) { }
    }

    [Fact]
    public void The_input_card_hides_without_a_loopback_pipeline()
    {
        var (vm, _, _) = Build();                              // no selector at all
        Assert.False(vm.ShowInputSelector);
        Assert.False(vm.IsSystemAudioInput);
        Assert.True(vm.CanSelectSystemAudio);                  // no monitor → no gate

        var log = new List<string>();
        var micOnly = new AudioInputSelector(
            new AudioPipeline(new RecordingLoopbackSource("mic", log),
                new RecordingLoopbackSink("sink", log), AudioFormat.Mono16Bit48k, stages: []),
            systemAudio: null, stages: []);                    // the Android shape
        var vmNoLoopback = new HomeViewModel(micOnly, inputSelector: micOnly);
        Assert.False(vmNoLoopback.ShowInputSelector);          // hidden on Android
    }

    [Fact]
    public void Selecting_system_audio_switches_the_engine_and_the_description()
    {
        var log = new List<string>();
        var selector = BuildSelector(log);
        var vm = new HomeViewModel(selector, inputSelector: selector);

        Assert.True(vm.ShowInputSelector);
        Assert.True(vm.IsMicrophoneInput);
        Assert.StartsWith("Microphone", vm.PipelineDescription);

        vm.IsSystemAudioInput = true;                          // the radio click

        Assert.True(vm.IsSystemAudioInput);
        Assert.False(vm.IsMicrophoneInput);
        Assert.Equal(AudioInputMode.SystemAudio, selector.Mode);
        Assert.StartsWith("System audio", vm.PipelineDescription);
        Assert.DoesNotContain("sys.Start", log);             // engine was stopped: the switch only steers the next Start

        vm.IsMicrophoneInput = true;
        Assert.Equal(AudioInputMode.Microphone, selector.Mode);
        Assert.StartsWith("Microphone", vm.PipelineDescription);
    }

    [Fact]
    public void System_audio_is_gated_on_a_connected_headset()
    {
        var selector = BuildSelector([]);
        var headset = new FakeHeadset { Connected = false };
        var vm = new HomeViewModel(selector, headset: headset, inputSelector: selector);

        Assert.False(vm.CanSelectSystemAudio);                 // radio disabled
        vm.IsSystemAudioInput = true;
        Assert.True(vm.IsMicrophoneInput);                     // the gate holds the switch
        Assert.Equal(AudioInputMode.Microphone, selector.Mode);

        headset.Connected = true;
        vm.RefreshFeedbackWarning();                           // the 2 s poll tick
        Assert.True(vm.CanSelectSystemAudio);
        vm.IsSystemAudioInput = true;
        Assert.True(vm.IsSystemAudioInput);
        Assert.Equal(AudioInputMode.SystemAudio, selector.Mode);
    }

    [Fact]
    public void The_feedback_warning_spares_loopback_mode()
    {
        var selector = BuildSelector([]);
        var headset = new FakeHeadset { Connected = false };
        var vm = new HomeViewModel(selector, headset: headset, inputSelector: selector);

        vm.ToggleEngineCommand.Execute(null);                  // mic mode, no headset
        Assert.Contains("howl", vm.FeedbackWarning);

        headset.Connected = true;
        vm.IsSystemAudioInput = true;                          // live switch to loopback
        Assert.Equal("", vm.FeedbackWarning);                  // no mic in that loop

        headset.Connected = false;
        vm.RefreshFeedbackWarning();                           // pull the plug mid-loopback
        Assert.Equal("", vm.FeedbackWarning);                  // still no acoustic loop
    }

    // ---- Phase 5.4: persisted volume, safety ceiling, persisted input mode ----

    private sealed class FakeSettings : IAppSettings
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }
        public Guid? EverydaySceneProfileId { get; set; }
        public Guid? PartySceneProfileId { get; set; }
        public float AmbientSensitivityOffsetDb { get; set; }
        public int LastVolumePercent { get; set; } = 100;
        public int MaxVolumePercent { get; set; } = 3000;   // Patch 40's shipped full range
        public float MaxEqBoostDb { get; set; } = 40f;
        public bool CompressionEnabled { get; set; } = true;
        public bool HowlGuardEnabled { get; set; } = true;
        public bool HowlAutoDuckEnabled { get; set; } = true;
        public bool LimiterEnabled { get; set; } = true;
        public AudioInputMode LastInputMode { get; set; }
        public bool AllowPhoneMic { get; set; }   // interface member; tests default to off
    }

    [Fact]
    public void The_persisted_volume_and_ceiling_restore_on_construction()
    {
        var engine = new FakeEngine();
        var gain = new GainStage();
        var settings = new FakeSettings { LastVolumePercent = 800, MaxVolumePercent = 1200 };

        var vm = new HomeViewModel(engine, gain, settings: settings);

        Assert.Equal(800, vm.VolumePercent);          // not the 100 % default
        Assert.Equal(8f, gain.Gain);                  // …and it reaches the engine
        Assert.Equal(1200, vm.VolumeCeilingPercent);  // the slider's reach
        Assert.Equal(12f, gain.Ceiling);              // …and the engine obeys the ceiling too
        Assert.Equal(1200, vm.Stage3Max);
    }

    [Fact]
    public void A_persisted_volume_above_the_ceiling_clamps_on_restore()
    {
        var engine = new FakeEngine();
        var gain = new GainStage();
        // The ceiling was lowered to 800 % after the user last set 1300 %.
        var settings = new FakeSettings { LastVolumePercent = 1300, MaxVolumePercent = 800 };

        var vm = new HomeViewModel(engine, gain, settings: settings);

        Assert.Equal(800, vm.VolumePercent);
        Assert.Equal(8f, gain.Gain);
    }

    [Fact]
    public void Volume_changes_persist_for_the_next_launch()
    {
        var engine = new FakeEngine();
        var gain = new GainStage();
        var settings = new FakeSettings();
        var vm = new HomeViewModel(engine, gain, settings: settings);

        vm.VolumePercent = 500;

        Assert.Equal(500, settings.LastVolumePercent);
    }

    [Fact]
    public void Sliders_and_steps_stop_at_the_persisted_ceiling()
    {
        var engine = new FakeEngine();
        var gain = new GainStage();
        var settings = new FakeSettings { MaxVolumePercent = 600 };
        var vm = new HomeViewModel(engine, gain, settings: settings);

        vm.VolumePercent = 590;
        vm.VolumeStepUpCommand.Execute(null);
        Assert.Equal(600, vm.VolumePercent);          // +10 stops at the ceiling…
        vm.VolumeStepUpCommand.Execute(null);
        Assert.Equal(600, vm.VolumePercent);          // …and stays there
        Assert.Equal(6f, gain.Gain);

        vm.VolumePercent = 600;                       // a slider drag past the ceiling
        vm.Stage3 = 1500;                             // (the stage-3 slider can be dragged high)
        Assert.Equal(600, vm.VolumePercent);
    }

    [Fact]
    public void The_input_mode_persists_for_the_next_launch()
    {
        var log = new List<string>();
        var selector = BuildSelector(log);
        var settings = new FakeSettings();
        var vm = new HomeViewModel(new FakeEngine(), inputSelector: selector, settings: settings);

        selector.SwitchTo(AudioInputMode.SystemAudio);

        Assert.Equal(AudioInputMode.SystemAudio, settings.LastInputMode);
        Assert.Equal(AudioInputMode.SystemAudio, vm.InputMode);
    }
}