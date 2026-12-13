// tests/Echo.Core.Tests/Audio/EqualizerTests.cs
using System;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Audio.Dsp;
using Echo.Core.Audio.Pipeline;
using Xunit;

namespace Echo.Core.Tests.Audio;

/// <summary>
/// Phase 4.1 DSP engine tests. The golden-value cases pin the RBJ cookbook
/// math against independently computed reference coefficients; the behavioural
/// cases pin what the EQ actually does to sine waves (steady-state gain,
/// stability, reset, thread-safe gain publishing).
/// </summary>
public class BiquadCoefficientTests
{
    // Reference values computed independently (Python, IEEE double) with
    //   A = 10^(G/40), w0 = 2π·f0/Fs, alpha = sin(w0)/(2Q),
    //   b0 = 1+alpha·A, b1 = b2 numerator…, all normalised by a0 = 1+alpha/A.
    [Theory]
    [InlineData(48000.0, 1000.0, 12.0, 2.0,
        1.047969465457896, -1.9509823520240142, 0.9198478363743071,
        -1.9509823520240142, 0.967817301832203)]
    [InlineData(44100.0, 250.0, -8.0, 2.0,
        0.991625410463288, -1.9709215636030435, 0.9805470789667219,
        -1.9709215636030435, 0.9721724894300101)]
    [InlineData(48000.0, 8000.0, 40.0, 2.0,
        3.0979900572058003, -0.9788081812403455, -1.1403736947251095,
        -0.9788081812403455, 0.9576163624806908)]
    public void Peaking_matches_the_RBJ_cookbook_reference(
        double sampleRate, double centerHz, double gainDb, double q,
        double b0, double b1, double b2, double a1, double a2)
    {
        BiquadCoefficients c = BiquadCoefficients.Peaking(sampleRate, centerHz, gainDb, q);

        Assert.Equal(b0, c.B0, 12);
        Assert.Equal(b1, c.B1, 12);
        Assert.Equal(b2, c.B2, 12);
        Assert.Equal(a1, c.A1, 12);
        Assert.Equal(a2, c.A2, 12);
    }

    [Fact]
    public void Peaking_rejects_a_band_at_or_above_nyquist()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => BiquadCoefficients.Peaking(16000, 8000, 10, 2.0));   // 8000 == Nyquist
        Assert.Throws<ArgumentOutOfRangeException>(
            () => BiquadCoefficients.Peaking(12000, 8000, 10, 2.0));   // 8000 >  Nyquist
    }

    [Fact]
    public void Peaking_rejects_non_positive_sample_rate_and_q()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BiquadCoefficients.Peaking(0, 1000, 10, 2.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => BiquadCoefficients.Peaking(48000, 1000, 10, 0.0));
    }
}

public class EqualizerTests
{
    [Fact]
    public void Band_frequencies_map_one_to_one_to_the_audiogram()
    {
        Assert.Equal(Audiogram.Frequencies, Equalizer.BandFrequencies);
        Assert.Equal(Audiogram.Frequencies.Length, Equalizer.BandCount);
    }

    [Fact]
    public void Starts_flat_and_unity_gains_leave_the_signal_untouched()
    {
        var eq = new Equalizer(48000);
        Assert.Equal(0f, eq.GetBandGain(0));

        float[] input = Sine(1000, 48000, 4800, 0.5f);
        float[] expected = (float[])input.Clone();

        eq.Process(input);

        for (int i = 0; i < input.Length; i++)
            Assert.True(Math.Abs(input[i] - expected[i]) < 1e-4,
                $"sample {i}: {input[i]} != {expected[i]}");
    }

    [Fact]
    public void Center_band_boost_reaches_the_requested_db()
    {
        var eq = new Equalizer(48000);
        eq.SetBandGain(band1000Hz, 15f);

        double measured = MeasuredGainDb(eq, 1000, 48000);
        Assert.InRange(measured, 14.6, 15.4);
    }

    [Fact]
    public void Center_band_cut_reaches_the_requested_db()
    {
        var eq = new Equalizer(48000);
        eq.SetBandGain(band1000Hz, -15f);

        double measured = MeasuredGainDb(eq, 1000, 48000);
        Assert.InRange(measured, -15.4, -14.6);
    }

    // Cookbook response of a Q=2 +15 dB bell at 1 kHz, measured two octaves
    // below (250 Hz) and ~2.6 octaves above (6 kHz): +0.399 dB / +0.153 dB.
    // The neighbouring bands must barely hear a band's boost.
    [Fact]
    public void Far_from_the_band_the_response_stays_close_to_unity()
    {
        var eq = new Equalizer(48000);
        eq.SetBandGain(band1000Hz, 15f);

        Assert.InRange(MeasuredGainDb(eq, 250, 48000), -0.1, 0.9);
        Assert.InRange(MeasuredGainDb(eq, 6000, 48000), -0.1, 0.65);
    }

    [Fact]
    public void Same_gain_at_different_sample_rates_hits_the_same_response()
    {
        var at48k = new Equalizer(48000);
        var at44k = new Equalizer(44100);
        at48k.SetBandGain(band1000Hz, 12f);
        at44k.SetBandGain(band1000Hz, 12f);

        Assert.InRange(MeasuredGainDb(at48k, 1000, 48000), 11.6, 12.4);
        Assert.InRange(MeasuredGainDb(at44k, 1000, 44100), 11.6, 12.4);
    }

    [Theory]
    [InlineData(-40f)]
    [InlineData(40f)]
    public void Every_band_stays_stable_even_at_the_extreme_gains(float gainDb)
    {
        foreach (int sampleRate in new[] { 22050, 48000 })
        {
            for (int band = 0; band < Equalizer.BandCount; band++)
            {
                var eq = new Equalizer(sampleRate);
                eq.SetBandGain(band, gainDb);

                float[] impulse = new float[32768];
                impulse[0] = 1f;
                eq.Process(impulse);

                foreach (float v in impulse)
                    Assert.True(float.IsFinite(v), $"band {band} at {sampleRate} Hz produced a non-finite sample");

                double firstHalf = Energy(impulse, 0, impulse.Length / 2);
                double secondHalf = Energy(impulse, impulse.Length / 2, impulse.Length / 2);
                Assert.True(secondHalf < firstHalf,
                    $"band {band} at {sampleRate} Hz is not decaying: {secondHalf} >= {firstHalf}");

                double tail = MaxAbs(impulse, impulse.Length - 4096, 4096);
                Assert.True(tail < 1e-3,
                    $"band {band} at {sampleRate} Hz did not decay: tail peak {tail}");
            }
        }
    }

    [Fact]
    public void Reset_silences_the_filters_immediately()
    {
        // Ring the 1 kHz band up, then feed silence. Without a reset the old
        // state keeps ringing; with Reset() the output is exactly zero.
        var ringing = new Equalizer(48000);
        var reset = new Equalizer(48000);
        ringing.SetBandGain(band1000Hz, 18f);
        reset.SetBandGain(band1000Hz, 18f);

        float[] tone = Sine(1000, 48000, 4800, 0.5f);
        ringing.Process((float[])tone.Clone());
        reset.Process((float[])tone.Clone());

        float[] zeros = new float[64];
        float[] afterReset = (float[])zeros.Clone();
        float[] afterRing = (float[])zeros.Clone();

        reset.Reset();
        reset.Process(afterReset);
        ringing.Process(afterRing);

        Assert.Equal(zeros, afterReset);
        Assert.Contains(afterRing, v => v != 0f);   // sanity: the ringing engine really had state
    }

    [Fact]
    public void A_gain_change_takes_effect_without_tearing()
    {
        var eq = new Equalizer(48000);
        float[] input = Sine(1000, 48000, 9600, 0.25f);

        // Two bursts, like the pipeline: flat through the first burst, then the
        // UI thread publishes a new coefficient set between the bursts.
        float[] firstBurst = new float[4800];
        Array.Copy(input, 0, firstBurst, 0, 4800);
        eq.Process(firstBurst);

        eq.SetBandGain(band1000Hz, 15f);

        float[] secondBurst = new float[4800];
        Array.Copy(input, 4800, secondBurst, 0, 4800);
        eq.Process(secondBurst);

        double gainDb = RmsDb(secondBurst, 0) - RmsDb(input, 4800);
        Assert.InRange(gainDb, 14.6, 15.4);
    }

    [Fact]
    public void SetBandGain_clamps_to_the_documented_range()
    {
        var eq = new Equalizer(48000);

        eq.SetBandGain(0, 99f);
        Assert.Equal(Equalizer.MaxBandGainDb, eq.GetBandGain(0));

        eq.SetBandGain(0, -99f);
        Assert.Equal(Equalizer.MinBandGainDb, eq.GetBandGain(0));

        Assert.Throws<ArgumentOutOfRangeException>(() => eq.GetBandGain(9));
        Assert.Throws<ArgumentOutOfRangeException>(() => eq.SetBandGain(-1, 5f));
    }

    [Fact]
    public void The_two_extended_bands_are_125_hz_and_3k_hz()
    {
        // 125 Hz / 3 kHz live in the EQ even while hidden in the UI: the
        // prescription must cover the full audiogram either way.
        Assert.Equal(125, Equalizer.BandFrequencies[0]);
        Assert.Equal(3000, Equalizer.BandFrequencies[5]);
        Assert.Equal(Audiogram.ExtendedFrequencies,
            Equalizer.BandFrequencies.Where(Audiogram.IsExtended).ToArray());
    }

    [Fact]
    public void Extended_band_boost_reaches_the_requested_db()
    {
        var eq = new Equalizer(48000);
        eq.SetBandGain(0, 15f);   // 125 Hz band

        double measured = MeasuredGainDb(eq, 125, 48000);
        Assert.InRange(measured, 14.6, 15.4);
    }

    [Fact]
    public void Sample_rate_below_twice_the_top_band_is_rejected()
    {
        // The 8 kHz band needs fs > 16 kHz; a 12 kHz engine would place it at
        // or above Nyquist and could never be built correctly.
        Assert.Throws<ArgumentOutOfRangeException>("sampleRate", () => new Equalizer(12000));
        Assert.Throws<ArgumentOutOfRangeException>("sampleRate", () => new Equalizer(16000));
    }

    // ---- helpers ---------------------------------------------------------

    private const int band1000Hz = 3;   // Audiogram.Frequencies: 125, 250, 500, [1000], 2000, 3k, 4k, 6k, 8k

    private static float[] Sine(double hz, int sampleRate, int frames, float amplitude)
    {
        var buffer = new float[frames];
        for (int i = 0; i < frames; i++)
            buffer[i] = amplitude * MathF.Sin((float)(2.0 * Math.PI * hz * i / sampleRate));
        return buffer;
    }

    /// <summary>Runs 9600 samples through the EQ, returns the dB change of the
    /// steady-state tail (last 4800 samples) versus the same input window.</summary>
    private static double MeasuredGainDb(Equalizer eq, double hz, int sampleRate)
    {
        float[] input = Sine(hz, sampleRate, 9600, 0.25f);
        float[] processed = (float[])input.Clone();
        eq.Process(processed);

        const int tail = 4800;
        return RmsDb(processed, tail) - RmsDb(input, tail);
    }

    private static double RmsDb(float[] buffer, int start)
    {
        double sum = 0;
        for (int i = start; i < buffer.Length; i++)
            sum += (double)buffer[i] * buffer[i];
        return 10.0 * Math.Log10(sum / (buffer.Length - start) + 1e-20);
    }

    private static double Energy(float[] buffer, int start, int count)
    {
        double sum = 0;
        for (int i = start; i < start + count; i++)
            sum += (double)buffer[i] * buffer[i];
        return sum;
    }

    private static double MaxAbs(float[] buffer, int start, int count)
    {
        double max = 0;
        for (int i = start; i < start + count; i++)
            max = Math.Max(max, Math.Abs(buffer[i]));
        return max;
    }
}

public class EqualizerStageTests
{
    [Fact]
    public void Stage_boosts_a_sine_in_the_short_domain()
    {
        var stage = new EqualizerStage(48000);
        stage.Equalizer.SetBandGain(3, 12f);   // 1 kHz band

        const int frames = 9600;
        var input = new short[frames];
        for (int i = 0; i < frames; i++)
            input[i] = (short)Math.Round(8000 * Math.Sin(2.0 * Math.PI * 1000 * i / 48000));
        var buffer = (short[])input.Clone();

        int returned = stage.Process(buffer, frames);

        Assert.Equal(frames, returned);
        double gainDb = 20.0 * Math.Log10(TailRms(buffer) / TailRms(input));
        Assert.InRange(gainDb, 11.5, 12.5);
    }

    [Fact]
    public void Stage_saturates_instead_of_wrapping()
    {
        var stage = new EqualizerStage(48000);
        stage.Equalizer.SetBandGain(1, 40f);   // 250 Hz band, ×100 in linear terms

        const int frames = 9600;
        var buffer = new short[frames];
        for (int i = 0; i < frames; i++)
            buffer[i] = (short)Math.Round(28000 * Math.Sin(2.0 * Math.PI * 250 * i / 48000));

        stage.Process(buffer, frames);

        Assert.Equal(short.MaxValue, buffer.Max());
        Assert.Equal(short.MinValue, buffer.Min());   // both rails hit — clipped, never wrapped
    }

    [Fact]
    public void Unity_stage_is_near_passthrough()
    {
        var stage = new EqualizerStage(48000);   // all bands at 0 dB

        const int frames = 4800;
        var buffer = new short[frames];
        var expected = new short[frames];
        for (int i = 0; i < frames; i++)
        {
            double v = 12345 * Math.Sin(2.0 * Math.PI * 440 * i / 48000)
                     + 6000 * Math.Sin(2.0 * Math.PI * 3000 * i / 48000);
            expected[i] = buffer[i] = (short)Math.Clamp((int)Math.Round(v), short.MinValue, short.MaxValue);
        }

        stage.Process(buffer, frames);

        for (int i = 0; i < frames; i++)
            Assert.True(Math.Abs(buffer[i] - expected[i]) <= 1,
                $"sample {i}: {buffer[i]} != {expected[i]}");
    }

    private static double TailRms(short[] buffer)
    {
        double sum = 0;
        for (int i = buffer.Length - 4800; i < buffer.Length; i++)
            sum += (double)buffer[i] * buffer[i];
        return Math.Sqrt(sum / 4800);
    }
}
