// tests/Echo.Core.Tests/SettingsSignalChainTests.cs
using System;
using System.IO;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// Patch 38: the Settings page's signal-chain card. Every loudness-handing
/// processor (limiter, per-band compression, howl guard, howl auto-duck)
/// gets a toggle that (a) persists through IAppSettings, (b) flips its live
/// stage the moment it moves, and (c) hides itself on heads that do not
/// register the stage. Asserted: the flip reaches both the store and the
/// stage, the constructor mirrors persisted state WITHOUT touching the live
/// stages (App.OnFrameworkInitializationCompleted owns the startup apply),
/// and heads without stages keep the persistence-only contract.
/// </summary>
public sealed class SettingsSignalChainTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "echo-tests-" + Guid.NewGuid().ToString("N"));

    private JsonAppSettingsStore Store() => new(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp dir races are fine */ }
    }

    [Fact]
    public void Toggling_a_switch_flips_the_live_stage_and_persists()
    {
        var store = Store();
        var guard = new FeedbackSuppressorStage(48000);
        var limiter = new SoftLimiterStage(48000);
        var gain = new GainStage();
        var duck = new HowlAutoDuck(guard, limiter, gain, startTimer: false);
        var compressor = new CompressorStage(48000);
        var vm = new SettingsViewModel(store,
            compressor: compressor, howlGuard: guard, limiter: limiter, howlDuck: duck);

        Assert.True(vm.HowlGuardEnabled);              // the shipped sound: all four on
        Assert.True(vm.HowlAutoDuckEnabled);
        Assert.True(vm.LimiterEnabled);
        Assert.True(vm.CompressionEnabled);

        vm.HowlGuardEnabled = false;
        Assert.False(guard.Enabled);                   // the live chain obeys immediately
        Assert.False(store.HowlGuardEnabled);          // …and the choice survives a restart

        vm.HowlAutoDuckEnabled = false;
        Assert.False(duck.Enabled);
        Assert.False(store.HowlAutoDuckEnabled);

        vm.LimiterEnabled = false;
        Assert.False(limiter.Enabled);
        Assert.False(store.LimiterEnabled);

        vm.CompressionEnabled = false;
        Assert.False(compressor.Enabled);
        Assert.False(store.CompressionEnabled);

        vm.HowlGuardEnabled = true;                    // and back on again
        Assert.True(guard.Enabled);
        Assert.True(store.HowlGuardEnabled);
    }

    [Fact]
    public void The_ctor_mirrors_persisted_state_without_touching_the_live_stages()
    {
        var store = Store();
        store.HowlGuardEnabled = false;
        store.HowlAutoDuckEnabled = false;
        store.LimiterEnabled = false;
        store.CompressionEnabled = false;

        var guard = new FeedbackSuppressorStage(48000);
        var limiter = new SoftLimiterStage(48000);
        var gain = new GainStage();
        var duck = new HowlAutoDuck(guard, limiter, gain, startTimer: false);
        var vm = new SettingsViewModel(store,
            howlGuard: guard, limiter: limiter, howlDuck: duck);

        Assert.False(vm.HowlGuardEnabled);             // the page shows the persisted choice…
        Assert.False(vm.HowlAutoDuckEnabled);
        Assert.False(vm.LimiterEnabled);
        Assert.True(guard.Enabled);                    // …but the stages keep their defaults:
        Assert.True(limiter.Enabled);                  // the startup apply is App.axaml.cs's job
        Assert.True(duck.Enabled);                     // (the same contract the 5.4 leftovers use)
    }

    [Fact]
    public void A_head_without_the_stages_hides_the_rows_but_still_persists()
    {
        var store = Store();
        var vm = new SettingsViewModel(store);         // desktop tests: no audio stages at all

        Assert.False(vm.HasHowlGuard);
        Assert.False(vm.HasHowlAutoDuck);
        Assert.False(vm.HasLimiter);
        Assert.False(vm.HasCompression);

        vm.LimiterEnabled = false;                     // the toggle row is hidden, but the
        vm.HowlGuardEnabled = false;                   // bindings still write through safely
        Assert.False(store.LimiterEnabled);
        Assert.False(store.HowlGuardEnabled);
    }
}
