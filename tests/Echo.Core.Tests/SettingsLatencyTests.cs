// tests/Echo.Core.Tests/SettingsLatencyTests.cs
using Echo.Core.Audiometry;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// Settings page latency diagnostics (Phase 4.4): the button reports a reliable
/// measurement, refuses to run while amplification is active, and turns an
/// unreliable result into user guidance instead of raw numbers.
/// </summary>
public sealed class SettingsLatencyTests
{
    private sealed class FakeViewOptions : IAppSettings
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }   // interface member; tests default to false
        public Guid? EverydaySceneProfileId { get; set; }   // interface member; tests default to null
        public Guid? PartySceneProfileId { get; set; }
        // Phase 5.4 members — plain settable properties; defaults match the store.
        public float AmbientSensitivityOffsetDb { get; set; }
        public int LastVolumePercent { get; set; } = 100;
        public int MaxVolumePercent { get; set; } = 3000;
        public float MaxEqBoostDb { get; set; } = 40f;
        public bool CompressionEnabled { get; set; } = true;
        public bool HowlGuardEnabled { get; set; } = true;
        public bool HowlAutoDuckEnabled { get; set; } = true;
        public bool LimiterEnabled { get; set; } = true;
        public AudioInputMode LastInputMode { get; set; }
        public bool AllowPhoneMic { get; set; }   // interface member; tests default to off
    }

    private sealed class FakeProbe : ILatencyProbe
    {
        public LatencyResult Result { get; set; } = new(118, 112, 124, 5, true);
        public int Calls { get; private set; }
        public LatencyResult Measure()
        {
            Calls++;
            return Result;
        }
    }

    private sealed class ControllableEngine : IAudioEngine
    {
        public EngineState State { get; set; } = EngineState.Stopped;
        public PipelineMetrics Metrics => new(0, 0, 0);
        public Exception? LastError => null;
#pragma warning disable CS0067 // required by IAudioEngine; the fake never raises it
        public event EventHandler? StateChanged;
#pragma warning restore CS0067
        public void Start() { }
        public void Stop() { }
    }

    private static SettingsViewModel Build(ILatencyProbe? probe, IAudioEngine? engine) =>
        new(new FakeViewOptions(),
            latencyProbe: probe, engine: engine);

    [Fact]
    public async Task Reliable_measurement_is_reported()
    {
        var probe = new FakeProbe();
        var vm = Build(probe, new ControllableEngine());

        await vm.MeasureLatencyCommand.ExecuteAsync(null);

        Assert.Equal(1, probe.Calls);
        Assert.NotNull(vm.LatencyStatus);
        Assert.Contains("118 ms", vm.LatencyStatus);
        Assert.Contains("Round trip", vm.LatencyStatus);
        Assert.False(vm.MeasuringLatency);
    }

    [Fact]
    public async Task Measurement_refuses_to_run_while_amplification_is_active()
    {
        var probe = new FakeProbe();
        var vm = Build(probe, new ControllableEngine { State = EngineState.Running });

        await vm.MeasureLatencyCommand.ExecuteAsync(null);

        Assert.Equal(0, probe.Calls);
        Assert.NotNull(vm.LatencyStatus);
        Assert.Contains("Stop amplification", vm.LatencyStatus);
    }

    [Fact]
    public async Task Unreliable_measurement_becomes_user_guidance()
    {
        var probe = new FakeProbe { Result = new LatencyResult(60, 20, 130, 2, false) };
        var vm = Build(probe, new ControllableEngine());

        await vm.MeasureLatencyCommand.ExecuteAsync(null);

        Assert.NotNull(vm.LatencyStatus);
        Assert.Contains("Not reliable", vm.LatencyStatus);
        Assert.Contains("volume", vm.LatencyStatus);
    }

    [Fact]
    public async Task Probe_failure_is_surfaced_as_text()
    {
        var probe = new FakeProbe { Result = new LatencyResult(0, 0, 0, 0, false, "no capture device") };
        var vm = Build(probe, new ControllableEngine());

        await vm.MeasureLatencyCommand.ExecuteAsync(null);

        Assert.NotNull(vm.LatencyStatus);
        Assert.Contains("Measurement failed", vm.LatencyStatus);
        Assert.Contains("no capture device", vm.LatencyStatus);
        Assert.False(vm.MeasuringLatency);
    }

    [Fact]
    public async Task Missing_probe_reports_unavailability()
    {
        var vm = Build(null, new ControllableEngine());

        await vm.MeasureLatencyCommand.ExecuteAsync(null);

        Assert.NotNull(vm.LatencyStatus);
        Assert.Contains("not available", vm.LatencyStatus);
        Assert.False(vm.MeasuringLatency);
    }
}
