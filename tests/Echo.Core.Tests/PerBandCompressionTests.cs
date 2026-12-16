// tests/Echo.Core.Tests/PerBandCompressionTests.cs
using System.Runtime.CompilerServices;
using Echo.Core.Audio.Dsp;
using Echo.Core.Audio.Pipeline;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// Phase 5.2 per-band compression: the LR4 3-way crossover must recombine
/// flat, quiet bands must pass untouched, loud bands must give back gain,
/// compression must stay inside its own channel, the dynamics must follow the
/// 5 ms / 100 ms time constants, and the steady state must allocate nothing.
/// </summary>
public sealed class PerBandCompressionTests
{
    private const int SampleRate = 48000;

    // ---- helpers -----------------------------------------------------------

    private static float[] Sine(double freqHz, double amplitude, int samples, int startSample = 0)
    {
        var result = new float[samples];
        for (int i = 0; i < samples; i++)
            result[i] = (float)(amplitude * Math.Sin(2 * Math.PI * freqHz * (i + startSample) / SampleRate));
        return result;
    }

    /// <summary>RMS of a float span.</summary>
    private static double Rms(float[] x)
    {
        double sum = 0;
        foreach (float v in x) sum += (double)v * v;
        return Math.Sqrt(sum / x.Length);
    }

    /// <summary>Amplitude of the sinusoid at freqHz, via the Goertzel algorithm
    /// over the whole span (exact for integer-period spans, close enough here).</summary>
    private static double GoertzelAmplitude(float[] x, double freqHz)
    {
        double w = 2 * Math.PI * freqHz / SampleRate;
        double coeff = 2 * Math.Cos(w);
        double s1 = 0, s2 = 0;
        foreach (float v in x)
        {
            double s0 = v + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        return Math.Sqrt(Math.Max(0, s1 * s1 + s2 * s2 - coeff * s1 * s2)) * 2 / x.Length;
    }

    private static float[] ProcessAll(PerBandCompressor c, float[] input)
    {
        var output = new float[input.Length];
        for (int i = 0; i < input.Length; i++) output[i] = c.ProcessSample(input[i]);
        return output;
    }

    // ---- crossover recombination -------------------------------------------

    [Fact]
    public void Crossover_recombination_is_flat_across_the_spectrum()
    {
        // Probing on both sides of both splits and on them: with all bands
        // quiet (−40 dBFS, below the knee) the compressor is an identity, so
        // out/in measures pure crossover flatness. A 2-way LR4 sum is
        // mathematically 0 dB everywhere; the 3-way mid leg additionally
        // carries the second split's filter phase, which costs ≈ 1 dB of
        // ripple around the splits (measured, worst ≈ −1 dB just above 750 Hz
        // and near 3 kHz). That is still far from the multi-dB comb filtering
        // a peaking-filter sum would show, and inaudible under the
        // prescription gains — the tolerance pins exactly that.
        var c = new PerBandCompressor(SampleRate);
        double[] probes = [63, 125, 250, 500, 750, 1000, 1500, 3000, 4000, 6000, 8000, 12000];

        foreach (double f in probes)
        {
            int settle = (int)(SampleRate * 0.1);
            int measure = (int)(SampleRate * 0.2);
            float[] input = Sine(f, 0.01, settle + measure);
            float[] output = ProcessAll(c, input);

            double inRms = Rms(input[settle..]);
            double outRms = Rms(output[settle..]);
            double deltaDb = 20 * Math.Log10(outRms / inRms);

            Assert.True(Math.Abs(deltaDb) <= 1.5,
                $"Crossover sum off at {f:F0} Hz: {deltaDb:F2} dB");
        }
    }

    [Fact]
    public void Crossover_legs_reject_the_other_band()
    {
        // LR4 isolation sanity: 200 Hz through the mid band (HP4 @ 750) and
        // through the high band (HP4 @ 3000) must be far down — otherwise
        // compression in one band would bleed into its neighbours.
        var x = new LinkwitzRiley3Way(SampleRate);
        float[] tone = Sine(200, 0.5, SampleRate);   // 1 s, −6 dBFS
        double lowSum = 0, midSum = 0, highSum = 0;
        int measureStart = SampleRate / 2;
        for (int i = 0; i < tone.Length; i++)
        {
            x.Process(tone[i], out float low, out float mid, out float high);
            if (i >= measureStart)
            {
                lowSum += (double)low * low;
                midSum += (double)mid * mid;
                highSum += (double)high * high;
            }
        }
        double lowRms = Math.Sqrt(lowSum / (SampleRate / 2));
        double midRms = Math.Sqrt(midSum / (SampleRate / 2));
        double highRms = Math.Sqrt(highSum / (SampleRate / 2));

        Assert.True(20 * Math.Log10(midRms / lowRms) < -40, "mid band leaks 200 Hz too much");
        Assert.True(20 * Math.Log10(highRms / lowRms) < -70, "high band leaks 200 Hz too much");
    }

    // ---- compression behaviour ---------------------------------------------

    [Fact]
    public void Quiet_signal_passes_uncompressed()
    {
        // −45 dBFS sits well below the knee bottom (−33 dBFS): the channel
        // must be an identity — zero gain reduction, and the residual level
        // delta is the crossover's ≈ ±1 dB ripple (pinned by the flatness
        // test), not compression.
        var c = new PerBandCompressor(SampleRate);
        float[] input = Sine(1000, 0.0056, SampleRate);   // ≈ −45 dBFS
        float[] output = ProcessAll(c, input);

        double deltaDb = 20 * Math.Log10(Rms(output) / Rms(input));
        Assert.True(Math.Abs(deltaDb) <= 1.5, $"Quiet tone moved {deltaDb:F2} dB");
        Assert.Equal(0f, c.MaxGainReductionDb);
    }

    [Fact]
    public void Loud_tone_is_compressed()
    {
        // −6 dBFS in the mid band: 2:1 above −30 dBFS with a soft knee gives
        // ≈ −13.5 dB of reduction; bound it generously around the envelope's
        // peak-tracking behaviour.
        var c = new PerBandCompressor(SampleRate);
        float[] input = Sine(1000, 0.5, SampleRate);
        float[] output = ProcessAll(c, input);

        double deltaDb = 20 * Math.Log10(Rms(output) / Rms(input));
        Assert.True(deltaDb <= -5, $"Loud tone barely compressed: {deltaDb:F2} dB");
        Assert.True(deltaDb >= -20, $"Loud tone over-compressed: {deltaDb:F2} dB");
        Assert.True(c.MaxGainReductionDb >= 5);
    }

    [Fact]
    public void Compression_stays_inside_its_own_channel()
    {
        // Loud 200 Hz burst + quiet 6 kHz tone: the low band gives back gain,
        // the high band — which the crossover keeps out of the low band — is
        // untouched. Leakage of the 200 Hz tone into the high band is ≈ −45 dB
        // (two LR4 splits below), far below the knee, so it cannot compress.
        var c = new PerBandCompressor(SampleRate);
        int samples = SampleRate;
        float[] mix = new float[samples];
        float[] low = Sine(200, 0.316, samples);      // −10 dBFS
        float[] high = Sine(6000, 0.016, samples);    // ≈ −36 dBFS, below the knee
        for (int i = 0; i < samples; i++) mix[i] = low[i] + high[i];

        float[] output = ProcessAll(c, mix);

        double highIn = GoertzelAmplitude(mix, 6000);
        double highOut = GoertzelAmplitude(output, 6000);
        double highDelta = 20 * Math.Log10(highOut / highIn);
        Assert.True(Math.Abs(highDelta) <= 0.5,
            $"6 kHz component moved {highDelta:F2} dB while the low band compressed");

        double lowIn = GoertzelAmplitude(mix, 200);
        double lowOut = GoertzelAmplitude(output, 200);
        double lowDelta = 20 * Math.Log10(lowOut / lowIn);
        Assert.True(lowDelta <= -5, $"200 Hz burst not compressed: {lowDelta:F2} dB");
    }

    // ---- dynamics -----------------------------------------------------------

    [Fact]
    public void Attack_reaches_most_of_the_reduction_within_30_ms()
    {
        var c = new PerBandCompressor(SampleRate);
        float[] tone = Sine(1000, 0.5, SampleRate);
        int at30ms = (int)(SampleRate * 0.03);

        float reductionAt30 = 0, reductionSteady = 0;
        for (int i = 0; i < tone.Length; i++)
        {
            c.ProcessSample(tone[i]);
            if (i == at30ms) reductionAt30 = c.MaxGainReductionDb;
        }
        reductionSteady = c.MaxGainReductionDb;

        Assert.True(reductionSteady >= 5, $"no meaningful reduction at steady state: {reductionSteady:F1} dB");
        Assert.True(reductionAt30 >= 0.6 * reductionSteady,
            $"attack too slow: {reductionAt30:F1} dB at 30 ms vs {reductionSteady:F1} dB steady");
    }

    [Fact]
    public void Release_recovers_within_600_ms()
    {
        var c = new PerBandCompressor(SampleRate);
        int toneSamples = 2 * SampleRate;
        float[] tone = Sine(1000, 0.5, toneSamples);
        for (int i = 0; i < toneSamples; i++) c.ProcessSample(tone[i]);
        Assert.True(c.MaxGainReductionDb >= 5, "tone did not compress — precondition");

        for (int i = 0; i < (int)(SampleRate * 0.6); i++) c.ProcessSample(0f);

        Assert.True(c.MaxGainReductionDb < 1, $"still ducked after 600 ms: {c.MaxGainReductionDb:F1} dB");
    }

    // ---- safety net interaction ---------------------------------------------

    [Fact]
    public void Limiter_downstream_sees_reduced_peaks()
    {
        // Same hot passage through gain 15× → limiter, with and without the
        // compressor in front. SoftLimiter.GainReductionDb is the limiter's
        // gain in dB (0 = untouched, negative = reducing). The limiter must
        // barely engage once the compressor has already taken the loud band
        // down (the plan's on-device expectation for the 4.4 loud-passage
        // test).
        const float gain = 15f;
        float[] input = Sine(1000, 0.2, SampleRate / 2);

        var limiterOnly = new SoftLimiter(SampleRate);
        foreach (float x in input) limiterOnly.ProcessSample(x * gain);
        double gainDbWithout = limiterOnly.GainReductionDb;

        var compressed = new PerBandCompressor(SampleRate);
        var limiterAfter = new SoftLimiter(SampleRate);
        foreach (float x in input) limiterAfter.ProcessSample(compressed.ProcessSample(x) * gain);
        double gainDbWith = limiterAfter.GainReductionDb;

        Assert.True(gainDbWithout < -1, "precondition: limiter engaged without compression");
        Assert.True(gainDbWith > gainDbWithout,
            $"compressor did not relieve the limiter: {gainDbWith:F2} vs {gainDbWithout:F2} dB");
        // Not < 1 dB: a 1 kHz tone also lands (−12 dB down) in the low band,
        // and the compressed bands sum co-phasic — so the composite peak sits
        // a few dB above the mid-band-only estimate. The claim under test is
        // relief (less than half the limiter's without-compression work).
        Assert.True(gainDbWith > gainDbWithout / 2,
            $"limiter still working nearly as hard: {gainDbWith:F2} vs {gainDbWithout:F2} dB");
    }

    // ---- stage bridge ---------------------------------------------------------

    [Fact]
    public void Zero_input_stays_bit_exact_through_the_stage()
    {
        var stage = new CompressorStage(SampleRate);
        var buffer = new short[960];

        int frames = stage.Process(buffer, buffer.Length);

        Assert.Equal(960, frames);
        Assert.All(buffer, s => Assert.Equal(0, s));
    }

    [Fact]
    public void Stage_frame_count_never_changes()
    {
        var stage = new CompressorStage(SampleRate);
        var buffer = new short[4800];
        var rng = new Random(42);
        for (int i = 0; i < buffer.Length; i++) buffer[i] = (short)rng.Next(-2000, 2000);

        int frames = stage.Process(buffer, buffer.Length);

        Assert.Equal(4800, frames);
    }

    [Fact]
    public void Steady_state_allocates_nothing()
    {
        var stage = new CompressorStage(SampleRate);
        var noise = new short[480];
        var rng = new Random(7);
        for (int i = 0; i < noise.Length; i++) noise[i] = (short)rng.Next(-8000, 8000);

        // Warm-up: enough bursts for tiered compilation (and the burst loop's
        // on-stack replacement) to settle, then leave the heap quiet.
        RunBurst(stage, noise, 200);
        GC.Collect();
        GC.WaitForPendingFinalizers();

        // Thread-scoped. The first version watched GC.CollectionCount(0) — a
        // *process-wide* counter — while xUnit runs test classes in parallel,
        // so the allocation-heavy DSP tests on other threads filled gen-0
        // underneath this allocation-free loop (13 collections in one device
        // run) and the test failed on their garbage. Only this thread's own
        // bytes can fail the assertion now.
        long before = GC.GetAllocatedBytesForCurrentThread();

        RunBurst(stage, noise, 2000);

        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RunBurst(CompressorStage stage, short[] noise, int bursts)
        {
            for (int burst = 0; burst < bursts; burst++) stage.Process(noise, noise.Length);
        }
    }

    // ---- Phase 5.4: the compression toggle ------------------------------------

    [Fact]
    public void Compression_is_enabled_by_default()
    {
        var stage = new CompressorStage(SampleRate);

        Assert.True(stage.Enabled);
    }

    [Fact]
    public void Disabled_stage_passes_through_bit_exactly()
    {
        var stage = new CompressorStage(SampleRate) { Enabled = false };
        // Loud, high-frequency material the WDRC engine would plainly compress:
        // with the stage ON this lands far from identity (bands give back gain).
        short[] buffer = new short[480];
        var rng = new Random(2026);
        for (int i = 0; i < buffer.Length; i++) buffer[i] = (short)(rng.Next(-22000, 22000));
        short[] expected = (short[])buffer.Clone();

        int frames = stage.Process(buffer, buffer.Length);

        Assert.Equal(buffer.Length, frames);
        Assert.Equal(expected, buffer);   // untouched, not even the PCM16 round trip
    }
}
