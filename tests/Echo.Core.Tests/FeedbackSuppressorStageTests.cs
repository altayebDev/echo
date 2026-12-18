using System;
using Echo.Core.Audio.Pipeline;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// The howl guard (Patch 11): a Larsen howl is one spectral bin that is loud,
/// narrow and parked — nothing like speech or music. These tests synthesize the
/// acoustic situations that matter on the phone and assert the guard's contract:
/// broadband audio passes through bit-exact, a feedback tone gets a notch planted
/// on its frequency within ~100 ms, the notch eats the tone, two simultaneous
/// howls get two notches, and a notch is released after the tone stops.
/// </summary>
public sealed class FeedbackSuppressorStageTests
{
    private const int SampleRate = 48000;
    private const int Burst = 480;   // matches the pipeline's 10 ms burst

    // ---- helpers -----------------------------------------------------------

    private static short[] Sine(double amplitude, double freqHz, int frames, int sampleRate = SampleRate)
    {
        var buf = new short[frames];
        for (int i = 0; i < frames; i++)
            buf[i] = (short)Math.Clamp((int)Math.Round(amplitude * 32768 * Math.Sin(2 * Math.PI * freqHz * i / sampleRate)), -32768, 32767);
        return buf;
    }

    private static short[] Sum(short[] a, short[] b)
    {
        Assert.Equal(a.Length, b.Length);
        var sum = new short[a.Length];
        for (int i = 0; i < a.Length; i++)
            sum[i] = (short)Math.Clamp(a[i] + b[i], -32768, 32767);
        return sum;
    }

    private static short[] ToneMix(params (double Amp, double Freq)[] tones)
    {
        int frames = (int)(1.5 * SampleRate);   // 1.5 s — comfortably past detection dwell
        var mix = new double[frames];
        foreach (var (amp, freq) in tones)
        {
            for (int i = 0; i < frames; i++)
                mix[i] += amp * Math.Sin(2 * Math.PI * freq * i / SampleRate);
        }
        var buf = new short[frames];
        for (int i = 0; i < frames; i++)
            buf[i] = (short)Math.Clamp((int)Math.Round(mix[i] * 32768), -32768, 32767);
        return buf;
    }

    /// <summary>Deterministic pseudo-noise (xorshift), uniform in ±amplitude.</summary>
    private static short[] Noise(double amplitude, int frames, uint seed = 0x13579BDF)
    {
        var buf = new short[frames];
        uint state = seed;
        for (int i = 0; i < frames; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            double u = state / (double)uint.MaxValue * 2 - 1;   // [−1, 1)
            buf[i] = (short)Math.Round(amplitude * u * 32768);
        }
        return buf;
    }

    /// <summary>Feeds the signal through the stage in bursts and collects the
    /// processed output (Process works in place, so the bursts are copied in).</summary>
    private static short[] Run(FeedbackSuppressorStage stage, short[] input, int burst = Burst)
    {
        var output = new short[input.Length];
        int pos = 0;
        while (pos < input.Length)
        {
            int n = Math.Min(burst, input.Length - pos);
            var chunk = new short[n];
            Array.Copy(input, pos, chunk, 0, n);
            int got = stage.Process(chunk, n);
            Assert.Equal(n, got);
            Array.Copy(chunk, 0, output, pos, n);
            pos += n;
        }
        return output;
    }

    /// <summary>Goertzel amplitude estimate at one frequency over a window.</summary>
    private static double GoertzelAmplitude(short[] buf, int start, int count, double freqHz, int sampleRate = SampleRate)
    {
        double coeff = 2 * Math.Cos(2 * Math.PI * freqHz / sampleRate);
        double s1 = 0, s2 = 0;
        for (int i = start; i < start + count; i++)
        {
            double s0 = buf[i] + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        double power = s1 * s1 + s2 * s2 - coeff * s1 * s2;
        return Math.Sqrt(Math.Max(power, 0)) / count * 2;
    }

    private static bool AnyWithin(float[] freqs, double targetHz, double toleranceHz)
    {
        foreach (float f in freqs)
            if (Math.Abs(f - targetHz) <= toleranceHz) return true;
        return false;
    }

    // ---- passthrough -------------------------------------------------------

    [Fact]
    public void Digital_silence_passes_through_untouched()
    {
        var stage = new FeedbackSuppressorStage(SampleRate);
        var input = new short[Burst * 40];   // 400 ms of zeros

        short[] output = Run(stage, input);

        Assert.Equal(0, stage.ActiveNotchCount);
        Assert.Equal(input, output);
    }

    [Fact]
    public void Background_noise_level_never_grows_a_notch()
    {
        var stage = new FeedbackSuppressorStage(SampleRate);
        // Room noise around −33 dBFS: its per-bin levels sit under the guard's
        // absolute floor, and broadband noise has no parked narrow peak.
        var input = Noise(amplitude: 0.05, frames: SampleRate * 2);   // 2 s

        short[] output = Run(stage, input);

        Assert.Equal(0, stage.ActiveNotchCount);
        Assert.Equal(input, output);   // no notch → bit-exact passthrough, not even float rounding
    }

    [Fact]
    public void Loud_broadband_noise_still_passes_without_notches()
    {
        var stage = new FeedbackSuppressorStage(SampleRate);
        // Street-level broadband sound: hot enough to cross the level floor, but
        // its energy is spread across hundreds of bins — no parked narrow peak,
        // so the prominence gate must reject it everywhere.
        var input = Noise(amplitude: 0.3, frames: SampleRate * 2, seed: 0x7E57C0DE);

        short[] output = Run(stage, input);

        Assert.Equal(0, stage.ActiveNotchCount);
        Assert.Equal(input, output);
    }

    // ---- howl suppression ----------------------------------------------------

    [Fact]
    public void Feedback_tone_gets_a_notch_on_its_frequency()
    {
        var stage = new FeedbackSuppressorStage(SampleRate);
        const double freq = 1200;   // between bins 25/26 (46.9 Hz/bin) — off-bin, like the real thing

        short[] input = Sine(0.1, freq, SampleRate * 3 / 2);   // 1.5 s at −20 dBFS
        short[] output = Run(stage, input);

        Assert.Equal(1, stage.ActiveNotchCount);
        Assert.True(AnyWithin(stage.GetNotchFrequencies(), freq, 100),
            $"notch near {freq} Hz expected, got [{string.Join(", ", stage.GetNotchFrequencies())}]");
    }

    [Fact]
    public void Low_band_howl_gets_a_notch()
    {
        var stage = new FeedbackSuppressorStage(SampleRate);
        // Patch 14 prescribes +33 dB at 125 Hz, so a Larsen loop in the low
        // band is reachable — and the old 300 Hz detection floor left the
        // guard blind to it. 125 Hz sits between bins 2 (93.75 Hz) and
        // 3 (140.6 Hz): off-bin, like the real thing.
        const double freq = 125;

        short[] input = Sine(0.1, freq, SampleRate * 3 / 2);   // 1.5 s at −20 dBFS
        short[] output = Run(stage, input);

        Assert.True(stage.ActiveNotchCount >= 1, "no notch for a 125 Hz howl — band still closed?");
        Assert.True(AnyWithin(stage.GetNotchFrequencies(), freq, 110),
            $"notch near {freq} Hz expected, got [{string.Join(", ", stage.GetNotchFrequencies())}]");
    }

    [Fact]
    public void Low_band_notch_eats_the_howl()
    {
        var stage = new FeedbackSuppressorStage(SampleRate);
        const double freq = 125;

        short[] input = Sine(0.1, freq, SampleRate * 2);   // 2 s: ~0.1 s to detect, rest suppressed
        short[] output = Run(stage, input);

        int tail = output.Length - Burst;
        double before = GoertzelAmplitude(input, tail, Burst, freq);
        double after = GoertzelAmplitude(output, tail, Burst, freq);

        Assert.True(stage.ActiveNotchCount == 1, "low-band howl was not caught");
        // The notch may park a bin away from the tone (93.75/140.6 vs 125 Hz)
        // — patch 15 widens low-band notches precisely so that still cuts.
        Assert.True(after < before * 0.5,
            $"expected ≥ 6 dB suppression at 125 Hz, got {20 * Math.Log10(after / before):F1} dB");
    }

    [Fact]
    public void Planted_notch_eats_the_howl()
    {
        var stage = new FeedbackSuppressorStage(SampleRate);
        const double freq = 1200;

        short[] input = Sine(0.1, freq, SampleRate * 2);   // 2 s: ~0.1 s to detect, rest suppressed
        short[] output = Run(stage, input);

        // Compare the 1200 Hz component in the same final window of input and
        // output — same slice of audio, before and after the guard.
        int tail = output.Length - Burst;
        double before = GoertzelAmplitude(input, tail, Burst, freq);
        double after = GoertzelAmplitude(output, tail, Burst, freq);

        Assert.True(stage.ActiveNotchCount == 1, "howl was not caught");
        Assert.True(after < before * 0.35,
            $"expected ≥ 9 dB suppression, got {20 * Math.Log10(after / before):F1} dB");
    }

    [Fact]
    public void Amplification_outside_the_howl_is_preserved()
    {
        var stage = new FeedbackSuppressorStage(SampleRate);
        // The howl at 1200 Hz rides on a broadband "speech" floor; the guard may
        // eat the howl, but the floor it sits on must survive almost untouched.
        short[] howl = Sine(0.2, 1200, SampleRate * 2);
        short[] floor = Noise(0.05, SampleRate * 2);
        short[] input = Sum(howl, floor);

        short[] output = Run(stage, input);

        Assert.Equal(1, stage.ActiveNotchCount);
        // All four measurements read the SAME final window of audio, input vs
        // output — comparing different windows of a random floor would measure
        // noise statistics, not the guard.
        int tail = output.Length - Burst;
        double floorIn = GoertzelAmplitude(input, tail, Burst, 500);
        double floorOut = GoertzelAmplitude(output, tail, Burst, 500);
        double residualHowl = GoertzelAmplitude(output, tail, Burst, 1200);
        double residualHowlIn = GoertzelAmplitude(input, tail, Burst, 1200);

        // Broadband floor survives (within a few dB — the notch skirts are narrow)
        Assert.True(floorOut > floorIn * 0.5,
            $"floor attenuated by {20 * Math.Log10(floorIn / floorOut):F1} dB — notch too wide?");
        // The howl is the thing that dies
        Assert.True(residualHowl < residualHowlIn * 0.35, "howl not suppressed");
    }

    [Fact]
    public void Two_simultaneous_howls_get_two_notches()
    {
        var stage = new FeedbackSuppressorStage(SampleRate);
        short[] input = ToneMix((0.1, 1200), (0.1, 3600));   // > 1500 Hz apart: independent neighborhoods

        short[] output = Run(stage, input);

        Assert.Equal(2, stage.ActiveNotchCount);
        float[] freqs = stage.GetNotchFrequencies();
        Assert.True(AnyWithin(freqs, 1200, 100), $"no notch near 1200 Hz, got [{string.Join(", ", freqs)}]");
        Assert.True(AnyWithin(freqs, 3600, 100), $"no notch near 3600 Hz, got [{string.Join(", ", freqs)}]");
    }

    [Fact]
    public void Notch_is_released_after_the_howl_stops()
    {
        var stage = new FeedbackSuppressorStage(SampleRate, holdMs: 200);   // short hold so the test is quick
        var tone = Sine(0.1, 1200, SampleRate / 2);   // 0.5 s of howl
        var silence = new short[SampleRate / 2];      // then 0.5 s of quiet room

        short[] fed = Sum(tone, silence);
        short[] output = Run(stage, fed, burst: Burst);

        Assert.Equal(1, stage.ActiveNotchCount);   // while the tone plays
        Assert.Contains(stage.GetNotchFrequencies(), f => Math.Abs(f - 1200) <= 100);

        // 0.5 s of silence: hold (200 ms) expires well inside that window.
        short[] quiet = new short[SampleRate];
        Run(stage, quiet);

        Assert.Equal(0, stage.ActiveNotchCount);
    }

    // ---- plumbing ----------------------------------------------------------

    [Fact]
    public void Arbitrary_burst_sizes_are_handled()
    {
        var stage = new FeedbackSuppressorStage(SampleRate);
        short[] input = ToneMix((0.1, 1200), (0.1, 3600));

        // The pipeline always feeds 480, but nothing in the contract promises it.
        int[] bursts = [1, 7, 480, 1024, 3];
        int pos = 0, i = 0;
        while (pos < input.Length)
        {
            int n = Math.Min(bursts[i++ % bursts.Length], input.Length - pos);
            var chunk = new short[n];
            Array.Copy(input, pos, chunk, 0, n);
            Assert.Equal(n, stage.Process(chunk, n));
            pos += n;
        }

        Assert.True(stage.ActiveNotchCount >= 2, "howls not detected across irregular bursts");
    }

    [Fact]
    public void Reset_clears_notches_and_memory()
    {
        var stage = new FeedbackSuppressorStage(SampleRate);
        Run(stage, Sine(0.1, 1200, SampleRate));   // plant a notch

        Assert.Equal(1, stage.ActiveNotchCount);
        stage.Reset();
        Assert.Equal(0, stage.ActiveNotchCount);
        Assert.Empty(stage.GetNotchFrequencies());

        // After reset the guard starts from zero: history fill (~4 hops) plus
        // the 12-frame dwell means a fresh probe shorter than 16 hops (~333 ms)
        // must not plant anything.
        Run(stage, Sine(0.1, 1200, 2880));   // 60 ms = 11 hops
        Assert.Equal(0, stage.ActiveNotchCount);
    }

    [Fact]
    public void Constructor_rejects_broken_configuration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FeedbackSuppressorStage(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FeedbackSuppressorStage(SampleRate, frameSize: 1000));   // not a power of two
        Assert.Throws<ArgumentOutOfRangeException>(() => new FeedbackSuppressorStage(SampleRate, hop: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FeedbackSuppressorStage(SampleRate, dwellFrames: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FeedbackSuppressorStage(SampleRate, holdMs: 0));
    }

    // ---- Patch 38: the Enabled switch ---------------------------------------

    [Fact]
    public void A_disabled_guard_plants_nothing_and_passes_bit_exactly()
    {
        var stage = new FeedbackSuppressorStage(SampleRate) { Enabled = false };
        short[] howl = ToneMix((0.4, 1500));           // a howl the enabled guard would notch
        short[] original = (short[])howl.Clone();

        Run(stage, howl);

        Assert.Equal(0, stage.ActiveNotchCount);       // no detection
        Assert.Equal(original, howl);                  // and no suppression: bit-exact
    }

    [Fact]
    public void Disabling_a_running_guard_empties_the_notch_bank()
    {
        var stage = new FeedbackSuppressorStage(SampleRate);
        Run(stage, ToneMix((0.4, 1500)));
        Assert.True(stage.ActiveNotchCount >= 1, "guard should have planted a notch before the disable");

        stage.Enabled = false;                         // the Settings toggle, mid-session
        Run(stage, Sine(0.2, 997, Burst));             // one burst — the clear rides the audio side

        Assert.Equal(0, stage.ActiveNotchCount);       // bank out of the chain immediately
        Assert.Empty(stage.GetNotchFrequencies());

        stage.Enabled = true;                          // re-enable starts from zero
        Run(stage, new short[Burst]);
        Assert.Equal(0, stage.ActiveNotchCount);
    }
}
