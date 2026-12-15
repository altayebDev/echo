// tests/Echo.Core.Tests/Audio/DownmixTests.cs
using Echo.Core.Audio;
using Xunit;

namespace Echo.Core.Tests.Audio;

/// <summary>
/// Phase 5.3 loopback downmix: N interleaved channels → mono PCM16 by plain
/// channel average — stereo is exactly (L+R)/2, mono is a pass-through, and
/// float packets above full scale clamp instead of wrapping into a polarity
/// flip. The WASAPI capture thread calls this per packet; these tests pin it
/// sample-exactly.
/// </summary>
public sealed class DownmixTests
{
    private const float Scale = 32768f;

    [Fact]
    public void Float_stereo_is_exactly_the_left_right_average()
    {
        var dest = new short[4];

        Downmix.FloatToMono16(
            [0.5f, -0.25f, -1f, 0.75f, 0f, 0f, 0.5f, 0.5f],
            frames: 4, channels: 2, destination: dest);

        Assert.Equal((short)MathF.Round(0.125f * Scale), dest[0]);    // (0.5 − 0.25)/2
        Assert.Equal((short)MathF.Round(-0.125f * Scale), dest[1]);   // (−1 + 0.75)/2
        Assert.Equal(0, dest[2]);
        Assert.Equal((short)MathF.Round(0.5f * Scale), dest[3]);      // (0.5 + 0.5)/2
    }

    [Fact]
    public void Float_mono_is_the_32768_scale()
    {
        var dest = new short[3];

        Downmix.FloatToMono16([0.5f, -0.25f, 1f], frames: 3, channels: 1, destination: dest);

        Assert.Equal(16384, dest[0]);
        Assert.Equal(-8192, dest[1]);
        Assert.Equal(short.MaxValue, dest[2]);   // full scale positive clamps at 32767 — the PCM16 convention the stages share
    }

    [Fact]
    public void Float_packets_above_full_scale_clamp_instead_of_wrapping()
    {
        var dest = new short[2];

        // Stereo pair at opposite extremes averages to silence — no clipping.
        // Two channels each above 1.0 average to 1.3 → clamps at short.MaxValue.
        Downmix.FloatToMono16([1.0f, -1.0f, 1.2f, 1.4f], frames: 2, channels: 2, destination: dest);

        Assert.Equal(0, dest[0]);
        Assert.Equal(short.MaxValue, dest[1]);
        Downmix.FloatToMono16([-2.4f, -2.6f], frames: 1, channels: 2, destination: dest);
        Assert.Equal(short.MinValue, dest[0]);
    }

    [Fact]
    public void Five_point_one_averages_all_six_channels_equally()
    {
        var dest = new short[1];
        // +6, −3, 0, 3, −6, 0 → mean 0
        Downmix.FloatToMono16([6f, -3f, 0f, 3f, -6f, 0f], frames: 1, channels: 6, destination: dest);
        Assert.Equal(0, dest[0]);

        // all equal → that value, scaled
        Downmix.FloatToMono16([0.25f, 0.25f, 0.25f, 0.25f, 0.25f, 0.25f], frames: 1, channels: 6, destination: dest);
        Assert.Equal((short)MathF.Round(0.25f * Scale), dest[0]);
    }

    [Fact]
    public void Int16_stereo_is_the_rounded_average_and_mono_is_bit_exact()
    {
        var dest = new short[3];

        Downmix.Int16ToMono16([1000, -500, -7, -8, 30000, 30000],
            frames: 3, channels: 2, destination: dest);

        Assert.Equal(250, dest[0]);        // (1000 − 500)/2
        Assert.Equal(-8, dest[1]);         // round((−7 − 8)/2) = −8 — MathF.Round's midpoint-to-even, deterministic
        Assert.Equal(30000, dest[2]);

        var mono = new short[2];
        Downmix.Int16ToMono16([-32768, 32767], frames: 2, channels: 1, destination: mono);
        Assert.Equal(-32768, mono[0]);     // mono int16 is an identity copy
        Assert.Equal(32767, mono[1]);
    }

    [Fact]
    public void Malformed_inputs_are_rejected()
    {
        Assert.Throws<ArgumentException>(() =>
            Downmix.FloatToMono16(new float[3], frames: 2, channels: 2, destination: new short[2]));
        Assert.Throws<ArgumentException>(() =>
            Downmix.Int16ToMono16(new short[2], frames: 3, channels: 1, destination: new short[3]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Downmix.FloatToMono16(new float[2], frames: 1, channels: 0, destination: new short[1]));
    }
}
