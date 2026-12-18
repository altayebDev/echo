// tests/Echo.Core.Tests/SoftLimiterStageTests.cs
using Echo.Core.Audio.Pipeline;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// PCM16 bridge over the float-domain limiter. Quiet passages must survive the
/// stage untouched (the fast path skips even the PCM16 rounding), loud ones must
/// be reduced — and the frame count never changes.
/// </summary>
public sealed class SoftLimiterStageTests
{
    private static short[] ToShorts(float[] floats)
    {
        var shorts = new short[floats.Length];
        for (int i = 0; i < floats.Length; i++)
            shorts[i] = (short)Math.Clamp((int)MathF.Round(floats[i] * 32768f), -32768, 32767);
        return shorts;
    }

    [Fact]
    public void Quiet_samples_are_bit_identical()
    {
        var stage = new SoftLimiterStage(48000);
        var buffer = ToShorts(Enumerable.Range(0, 960).Select(i =>
            0.3f * MathF.Sin(2 * MathF.PI * 440 * i / 48000f)).ToArray());
        short[] original = (short[])buffer.Clone();

        int frames = stage.Process(buffer, buffer.Length);

        Assert.Equal(original.Length, frames);
        Assert.Equal(original, buffer);   // exact: below threshold, no rewrite at all
    }

    [Fact]
    public void Loud_burst_is_reduced_and_never_wraps()
    {
        var stage = new SoftLimiterStage(48000);
        var buffer = ToShorts(Enumerable.Range(0, 4800).Select(i =>
            0.98f * MathF.Sin(2 * MathF.PI * 1000 * i / 48000f)).ToArray());

        int frames = stage.Process(buffer, buffer.Length);

        Assert.Equal(4800, frames);
        int peak = buffer.Max(Math.Abs);
        Assert.InRange(peak, (int)(0.85f * 32768), (int)(0.92f * 32768));   // ducked below the 0.98 input
        Assert.All(buffer, s => Assert.True(Math.Abs(s) <= 32767));          // clamp domain, no wrap
    }

    [Fact]
    public void Zero_input_stays_zero()
    {
        var stage = new SoftLimiterStage(48000);
        var buffer = new short[480];

        int frames = stage.Process(buffer, buffer.Length);

        Assert.Equal(480, frames);
        Assert.All(buffer, s => Assert.Equal(0, s));
    }

    // ---- Patch 38: the Enabled switch ---------------------------------------

    [Fact]
    public void A_disabled_stage_is_bit_identical_even_at_full_scale()
    {
        var stage = new SoftLimiterStage(48000) { Enabled = false };
        var buffer = ToShorts(Enumerable.Range(0, 4800).Select(i =>
            0.98f * MathF.Sin(2 * MathF.PI * 997 * i / 48000f)).ToArray());   // the enabled stage shaves this
        short[] original = (short[])buffer.Clone();

        int frames = stage.Process(buffer, buffer.Length);

        Assert.Equal(original.Length, frames);
        Assert.Equal(original, buffer);            // untouched: no float round trip, no ceiling
        Assert.Equal(0f, stage.Limiter.GainReductionDb);   // envelope reset too: fresh on re-enable
    }
}
