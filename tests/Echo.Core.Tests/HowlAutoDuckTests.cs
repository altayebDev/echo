// tests/Echo.Core.Tests/HowlAutoDuckTests.cs
using System;
using System.Collections.Generic;
using Echo.Core.Audio.Pipeline;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// The howl auto-duck (Patch 32) — the belt-and-braces behind the notch
/// guard. These tests synthesize the pathological case the plan described:
/// five of six notches holding at once (a real howl bank, fed as five
/// sustained tones the guard plants on) while the limiter rides its ceiling
/// (a near-full-scale sine). Asserted: engagement only after the 3 s
/// confirmation window, the 3 dB-per-second ratchet down to the −12 dB
/// floor, one howl + a riding limiter never ducking (music is loud too),
/// the duck HOLDING when the bank clears (no auto-restore pumping), release
/// on a volume press and on the engine stopping — and the Home chip naming
/// the duck and its undo.
/// </summary>
public sealed class HowlAutoDuckTests
{
    private const int SampleRate = 48000;
    private const int Burst = 480;   // matches the pipeline's 10 ms burst

    // ---- helpers -----------------------------------------------------------

    private static short[] Sine(double amplitude, double freqHz, int frames)
    {
        var buf = new short[frames];
        for (int i = 0; i < frames; i++)
            buf[i] = (short)Math.Clamp((int)Math.Round(amplitude * 32768 * Math.Sin(2 * Math.PI * freqHz * i / SampleRate)), -32768, 32767);
        return buf;
    }

    /// <summary>A synthetic howl bank: `notches` sustained tones, ≥ 1.1 kHz
    /// apart so each owns an independent ±16-bin prominence neighborhood.</summary>
    private static short[] HowlBank(int notches)
    {
        int[] freqs = [500, 1600, 3000, 4600, 6200];
        int frames = SampleRate * 3 / 2;                 // 1.5 s — comfortably past the dwell
        var mix = new double[frames];
        for (int t = 0; t < notches; t++)
            for (int i = 0; i < frames; i++)
                mix[i] += 0.15 * Math.Sin(2 * Math.PI * freqs[t] * i / SampleRate);

        var buf = new short[frames];
        for (int i = 0; i < frames; i++)
            buf[i] = (short)Math.Clamp((int)Math.Round(mix[i] * 32768), -32768, 32767);
        return buf;
    }

    private static void Feed(IAudioStage stage, short[] input)
    {
        int pos = 0;
        while (pos < input.Length)
        {
            int n = Math.Min(Burst, input.Length - pos);
            var chunk = new short[n];
            Array.Copy(input, pos, chunk, 0, n);
            Assert.Equal(n, stage.Process(chunk, n));
            pos += n;
        }
    }

    private static void Crowd(FeedbackSuppressorStage guard, int notches)
    {
        Feed(guard, HowlBank(notches));
        Assert.True(guard.ActiveNotchCount >= notches,
            $"guard planted only {guard.ActiveNotchCount} of {notches} synthetic howls");
    }

    private static void RideLimiter(SoftLimiterStage limiter)
    {
        // 1.5 s near full scale: the short-domain limiter's maximum ride
        // (≈ 1 dB of reduction — the chain cannot hand it more than ±1.0).
        Feed(limiter, Sine(0.95, 997, SampleRate * 3 / 2));
        Assert.True(-limiter.Limiter.GainReductionDb >= HowlAutoDuck.MinLimiterReductionDb,
            $"limiter not riding its ceiling: {limiter.Limiter.GainReductionDb:F2} dB reduction");
    }

    private static (HowlAutoDuck Duck, FeedbackSuppressorStage Guard, SoftLimiterStage Limiter, GainStage Gain)
        Build(Func<EngineState>? engineState = null, List<string>? logs = null)
    {
        var guard = new FeedbackSuppressorStage(SampleRate);
        var limiter = new SoftLimiterStage(SampleRate);
        var gain = new GainStage();
        var duck = new HowlAutoDuck(guard, limiter, gain,
            engineState: engineState,
            log: logs is null ? null : logs.Add,
            startTimer: false);                        // tests drive Poll() by hand
        return (duck, guard, limiter, gain);
    }

    /// <summary>Drives the controller into the engaged state at −3 dB.</summary>
    private static void Engage(HowlAutoDuck duck)
    {
        duck.Poll();
        duck.Poll();
        duck.Poll();                                   // third crowded tick engages
    }

    private sealed class StubEngine : IAudioEngine
    {
        public EngineState State => EngineState.Stopped;
        public PipelineMetrics Metrics => new(0, 0, 0);
        public Exception? LastError => null;
        public event EventHandler? StateChanged { add { } remove { } }
        public void Start() { }
        public void Stop() { }
    }

    // ---- engagement --------------------------------------------------------

    [Fact]
    public void A_crowded_bank_with_a_riding_limiter_engages_after_three_ticks()
    {
        var (duck, guard, limiter, gain) = Build();
        int raises = 0;
        duck.Changed += (_, e) => { raises++; Assert.True(e.Engaged); };

        Crowd(guard, 5);
        RideLimiter(limiter);

        duck.Poll();
        Assert.Equal(1f, gain.Duck);                   // confirmation tick 1: no duck yet
        duck.Poll();
        Assert.Equal(1f, gain.Duck);                   // tick 2: still confirming

        duck.Poll();                                   // tick 3: engage at −3 dB

        Assert.True(duck.IsEngaged);
        Assert.Equal(3f, duck.DuckDb);
        Assert.Equal(MathF.Pow(10f, -3f / 20f), gain.Duck);
        Assert.Equal(1, raises);
    }

    [Fact]
    public void One_howl_and_a_riding_limiter_never_duck()
    {
        // Loud is not the trigger — crowded is. A single howl tone the guard
        // notches cleanly (or loud music through the limiter) must never move
        // the user's volume.
        var (duck, guard, limiter, gain) = Build();
        int raises = 0;
        duck.Changed += (_, _) => raises++;

        Crowd(guard, 1);
        RideLimiter(limiter);

        for (int i = 0; i < 6; i++) duck.Poll();

        Assert.False(duck.IsEngaged);
        Assert.Equal(1f, gain.Duck);
        Assert.Equal(0, raises);
    }

    [Fact]
    public void A_crowded_bank_without_a_riding_limiter_never_ducks()
    {
        // The bank crowding is the howl discriminator; the limiter confirms
        // the signal is actually slamming. Without both, no duck.
        var (duck, guard, _, gain) = Build();

        Crowd(guard, 5);                               // notches ≥ 5, limiter idle

        for (int i = 0; i < 6; i++) duck.Poll();

        Assert.False(duck.IsEngaged);
        Assert.Equal(1f, gain.Duck);
    }

    // ---- the ramp ----------------------------------------------------------

    [Fact]
    public void The_ratchet_descends_three_db_a_tick_and_stops_at_the_floor()
    {
        var (duck, guard, limiter, gain) = Build();
        Crowd(guard, 5);
        RideLimiter(limiter);

        Engage(duck);                                  // −3 dB
        duck.Poll();                                   // −6
        Assert.Equal(6f, duck.DuckDb);
        duck.Poll();                                   // −9
        duck.Poll();                                   // −12 — the floor
        Assert.Equal(HowlAutoDuck.MaxDuckDb, duck.DuckDb);

        duck.Poll();                                   // bank still crowded…
        duck.Poll();                                   // …but the floor holds
        Assert.Equal(HowlAutoDuck.MaxDuckDb, duck.DuckDb);
        Assert.Equal(MathF.Pow(10f, -12f / 20f), gain.Duck);
    }

    [Fact]
    public void The_duck_holds_when_the_bank_clears()
    {
        // The plan's contract: "let the user raise it again". Once engaged,
        // a cleared bank holds the duck — no auto-restore pumping the howl
        // back up while the user listens.
        var (duck, guard, limiter, gain) = Build();
        Crowd(guard, 5);
        RideLimiter(limiter);

        Engage(duck);
        float ducked = gain.Duck;

        Feed(guard, new short[SampleRate * 2]);        // 2 s of quiet room: holds (1.5 s) expire
        Assert.Equal(0, guard.ActiveNotchCount);

        int raises = 0;
        duck.Changed += (_, _) => raises++;
        duck.Poll();                                   // bank clear → hold

        Assert.True(duck.IsEngaged);
        Assert.Equal(3f, duck.DuckDb);
        Assert.Equal(ducked, gain.Duck);
        Assert.Equal(0, raises);
    }

    // ---- release -----------------------------------------------------------

    [Fact]
    public void Raising_the_volume_releases_the_duck()
    {
        var (duck, guard, limiter, gain) = Build();
        Crowd(guard, 5);
        RideLimiter(limiter);
        Engage(duck);
        Assert.True(duck.IsEngaged);

        bool? raised = null;
        duck.Changed += (_, e) => raised = e.Engaged;

        duck.NotifyUserVolumeChanged();

        Assert.False(duck.IsEngaged);
        Assert.Equal(0f, duck.DuckDb);
        Assert.Equal(1f, gain.Duck);
        Assert.False(raised);                          // the chip clears too
    }

    [Fact]
    public void A_stopped_engine_releases_the_duck_and_says_so_in_the_log()
    {
        EngineState state = EngineState.Running;
        var logs = new List<string>();
        var (duck, guard, limiter, gain) = Build(() => state, logs);
        Crowd(guard, 5);
        RideLimiter(limiter);
        Engage(duck);
        Assert.True(duck.IsEngaged);

        state = EngineState.Stopped;
        duck.Poll();

        Assert.False(duck.IsEngaged);
        Assert.Equal(1f, gain.Duck);
        Assert.Contains(logs, l => l.Contains("howl auto-duck: released (engine stopped)"));
    }

    // ---- the Home chip -----------------------------------------------------

    [Fact]
    public void The_home_chip_names_the_duck_and_a_volume_press_clears_it()
    {
        var (duck, guard, limiter, gain) = Build();
        var vm = new HomeViewModel(new StubEngine(), gain, howlDuck: duck);

        Crowd(guard, 5);
        RideLimiter(limiter);
        Engage(duck);

        Assert.Contains("Howl dampened", vm.HowlDuckStatus);
        Assert.Contains("-3 dB", vm.HowlDuckStatus);
        Assert.Contains("Raise it back", vm.HowlDuckStatus);

        vm.VolumePercent = 150;                        // any volume control press

        Assert.Equal("", vm.HowlDuckStatus);
        Assert.Equal(1f, gain.Duck);
    }

    [Fact]
    public void A_head_without_the_duck_controller_never_shows_the_chip()
    {
        // Desktop (and every unit test before Patch 32): no guard, no duck —
        // the chip binding must stay permanently empty.
        var vm = new HomeViewModel(new StubEngine(), new GainStage());

        Assert.Equal("", vm.HowlDuckStatus);
    }

    // ---- Patch 38: the Enabled switch ---------------------------------------

    [Fact]
    public void A_disabled_duck_never_engages_even_when_the_bank_is_crowded()
    {
        var (duck, guard, limiter, gain) = Build();
        Crowd(guard, 5);
        RideLimiter(limiter);
        duck.Enabled = false;                          // the Settings toggle

        int raises = 0;
        duck.Changed += (_, _) => raises++;
        for (int i = 0; i < 6; i++) duck.Poll();       // long past the 3-tick window

        Assert.False(duck.IsEngaged);
        Assert.Equal(0f, duck.DuckDb);
        Assert.Equal(1f, gain.Duck);                   // the volume never moved
        Assert.Equal(0, raises);
    }

    [Fact]
    public void Disabling_a_held_duck_releases_it_on_the_next_poll()
    {
        var logs = new List<string>();
        var (duck, guard, limiter, gain) = Build(logs: logs);
        Crowd(guard, 5);
        RideLimiter(limiter);
        Engage(duck);
        Assert.True(duck.IsEngaged);
        Assert.NotEqual(1f, gain.Duck);

        bool? raised = null;
        duck.Changed += (_, e) => raised = e.Engaged;
        duck.Enabled = false;
        duck.Poll();

        Assert.False(duck.IsEngaged);
        Assert.Equal(0f, duck.DuckDb);
        Assert.Equal(1f, gain.Duck);                   // back to unity, like a volume press
        Assert.False(raised);                          // the Home chip clears
        Assert.Contains(logs, l => l.Contains("howl auto-duck: released (howl auto-duck disabled)"));

        duck.Poll();                                   // and it stays disarmed
        Assert.Equal(1f, gain.Duck);
    }
}
