// tests/Echo.Core.Tests/SoftLimiterTests.cs
using Echo.Core.Audio.Dsp;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// Phase 4.4 soft limiter, float domain. Pins the three contract points:
/// bit-transparency below the knee, a ≈0.91 ceiling for anything louder, and
/// gain recovery after the envelope decays — plus no-NaN robustness on extreme
/// input.
/// </summary>
public sealed class SoftLimiterTests
{
    private const int Fs = 48000;

    private static float[] Sine(float freq, float amplitude, int samples, int sampleRate = Fs)
    {
        var outBuf = new float[samples];
        for (int i = 0; i < samples; i++)
            outBuf[i] = amplitude * MathF.Sin(2 * MathF.PI * freq * i / sampleRate);
        return outBuf;
    }

    [Fact]
    public void Quiet_signal_passes_through_bit_exact()
    {
        var limiter = new SoftLimiter(Fs);
        float[] input = Sine(440, 0.3f, 4800);   // 0.3 < knee lower edge (~0.45)

        for (int i = 0; i < input.Length; i++)
            Assert.Equal(input[i], limiter.ProcessSample(input[i]));   // exact: fast path
    }

    [Fact]
    public void Full_scale_sine_is_limited_to_the_ceiling()
    {
        var limiter = new SoftLimiter(Fs);
        float[] input = Sine(1000, 1.0f, 4800);
        float peak = 0f;

        for (int i = 0; i < input.Length; i++)
        {
            float y = limiter.ProcessSample(input[i]);
            Assert.True(MathF.Abs(y) <= 0.92f, $"sample {i}: {y}");
            peak = MathF.Max(peak, MathF.Abs(y));
        }

        // Zölzer knee + brickwall: full-scale input lands ≈ 0.86.
        Assert.InRange(peak, 0.85f, 0.92f);
    }

    [Fact]
    public void Extreme_input_stays_inside_the_ceiling_without_nan()
    {
        var limiter = new SoftLimiter(Fs);
        var rng = new Random(42);

        for (int i = 0; i < 48000; i++)
        {
            float x = (float)(rng.NextDouble() * 2.6 - 1.3);   // ±1.3 — beyond full scale
            float y = limiter.ProcessSample(x);
            Assert.False(float.IsNaN(y));
            Assert.True(MathF.Abs(y) <= 0.92f, $"sample {i}: {y}");
        }
    }

    [Fact]
    public void Immediate_second_burst_is_still_ducked()
    {
        var limiter = new SoftLimiter(Fs);
        foreach (float x in Sine(1000, 0.98f, 4800)) limiter.ProcessSample(x);   // 100 ms loud

        // Loud signal stops, a quieter one starts right away: the envelope is
        // still near full scale, so the first samples must come out attenuated.
        float[] tail = Sine(1000, 0.5f, 48);
        float tailPeak = 0f;
        foreach (float x in tail) tailPeak = MathF.Max(tailPeak, MathF.Abs(limiter.ProcessSample(x)));

        Assert.True(tailPeak < 0.46f, $"tailPeak {tailPeak}");   // 0.5 × ~0.87 gain
    }

    [Fact]
    public void Gain_recovers_after_the_release_time()
    {
        var limiter = new SoftLimiter(Fs);
        foreach (float x in Sine(1000, 0.98f, 4800)) limiter.ProcessSample(x);   // loud burst
        foreach (float x in Sine(0, 0f, 14400)) limiter.ProcessSample(x);        // 300 ms silence

        // 300 ms ≈ 2 envelope time constants + 6 gain time constants → back to unity.
        float[] input = Sine(1000, 0.5f, 480);
        float peak = 0f;
        foreach (float x in input) peak = MathF.Max(peak, MathF.Abs(limiter.ProcessSample(x)));

        Assert.InRange(peak, 0.49f, 0.51f);
    }

    [Fact]
    public void Gain_reduction_is_reported_for_diagnostics()
    {
        var limiter = new SoftLimiter(Fs);
        Assert.Equal(0f, limiter.GainReductionDb, 2);   // unity before any input

        foreach (float x in Sine(1000, 1.0f, 480)) limiter.ProcessSample(x);
        float reduction = limiter.GainReductionDb;
        Assert.InRange(reduction, -1.5f, -0.2f);   // ducked from unity, but not slammed
    }
}
