using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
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
    public void Only_the_first_slider_is_visible_below_500_percent()
    {
        var (vm, _, _) = Build();

        Assert.Equal(100, vm.VolumePercent);
        Assert.False(vm.ShowStage2);
        Assert.False(vm.ShowStage3);
    }

    [Fact]
    public void Stage2_appears_at_500_and_stage3_at_1000()
    {
        var (vm, _, _) = Build();

        vm.Stage1 = 500;                            // first slider driven to its end
        Assert.True(vm.ShowStage2);
        Assert.False(vm.ShowStage3);
        Assert.Equal(500, vm.VolumePercent);

        vm.Stage2 = 1000;                           // second slider driven to its end
        Assert.True(vm.ShowStage3);
        Assert.Equal(1000, vm.VolumePercent);
    }

    [Fact]
    public void Stages_disappear_again_when_the_value_drops_below_their_start()
    {
        var (vm, _, _) = Build();

        vm.Stage3 = 1200;
        Assert.True(vm.ShowStage2);
        Assert.True(vm.ShowStage3);

        vm.Stage3 = 600;                            // drag back into stage-2 territory
        Assert.True(vm.ShowStage2);
        Assert.False(vm.ShowStage3);
        Assert.Equal(600, vm.VolumePercent);

        vm.Stage2 = 499;                            // and back into stage-1 territory
        Assert.False(vm.ShowStage2);
        Assert.Equal(499, vm.VolumePercent);
    }

    // ---- shared value, no feedback corruption ------------------------------

    [Fact]
    public void Moving_one_slider_syncs_the_other_two_proxies()
    {
        var (vm, _, _) = Build();

        vm.Stage3 = 1200;

        Assert.Equal(1200, vm.VolumePercent);
        Assert.Equal(500, vm.Stage1);               // pinned at its end
        Assert.Equal(1000, vm.Stage2);              // pinned at its end
        Assert.Equal(1200, vm.Stage3);

        vm.Stage2 = 700;

        Assert.Equal(700, vm.VolumePercent);
        Assert.Equal(500, vm.Stage1);
        Assert.Equal(700, vm.Stage2);
        Assert.Equal(1000, vm.Stage3);              // clamped to its range minimum
    }

    [Fact]
    public void Volume_never_exceeds_the_1500_percent_ceiling()
    {
        var (vm, _, _) = Build();

        vm.Stage3 = 1500;
        Assert.Equal(1500, vm.VolumePercent);
        Assert.True(vm.ShowStage3);

        vm.Stage3 = 2000;                           // defensive clamp, slider cannot do this
        Assert.Equal(1500, vm.VolumePercent);
    }

    // ---- gain reaches the pipeline -----------------------------------------

    [Fact]
    public void Volume_percent_becomes_the_linear_gain()
    {
        var (vm, _, gain) = Build();

        vm.Stage1 = 200;                            // +6 dB
        Assert.Equal(2f, gain.Gain);

        vm.Stage3 = 1500;                           // ceiling: 15.0×
        Assert.Equal(GainStage.MaxGain, gain.Gain);
        Assert.Equal(15f, gain.Gain);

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
    public void Stepping_clamps_at_the_1500_ceiling_and_mute()
    {
        var (vm, _, _) = Build();
        vm.VolumePercent = HomeViewModel.MaxVolumePercent;

        vm.VolumeStepUpCommand.Execute(null);
        Assert.Equal(HomeViewModel.MaxVolumePercent, vm.VolumePercent);

        vm.VolumePercent = 0;
        vm.VolumeStepDownCommand.Execute(null);
        Assert.Equal(0, vm.VolumePercent);
    }
}
