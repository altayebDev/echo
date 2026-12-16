// tests/Echo.Core.Tests/Audio/LinearUpsamplerTests.cs
using System;
using System.Collections.Generic;
using Echo.Core.Audio;
using Xunit;

namespace Echo.Core.Tests.Audio;

/// <summary>
/// Patch 27: the SCO-native capture bridge. The upsampler must produce an
/// exact integer-ratio stream — both ramp endpoints included — that is
/// byte-identical whether the input arrives whole or in 10 ms capture chunks,
/// because the echo-mic thread feeds it per blocking Read. These tests pin
/// the API the Android head compiles against (Step, MaxOutputFrames,
/// chunk-continuity) before that head ever runs.
/// </summary>
public sealed class LinearUpsamplerTests
{
    [Fact]
    public void Constructor_rejects_non_integer_ratios()
    {
        Assert.Throws<ArgumentException>(() => new LinearUpsampler(44_100, 48_000));
    }

    [Fact]
    public void Constructor_rejects_zero_downward_and_identity_ratios()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LinearUpsampler(0, 48_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LinearUpsampler(16_000, 0));
        Assert.Throws<ArgumentException>(() => new LinearUpsampler(48_000, 48_000));   // identity — never an upsample
        Assert.Throws<ArgumentException>(() => new LinearUpsampler(48_000, 16_000));   // downward — not this class
    }

    [Fact]
    public void Step_is_the_exact_ratio()
    {
        Assert.Equal(3, new LinearUpsampler(16_000, 48_000).Step);
        Assert.Equal(6, new LinearUpsampler(8_000, 48_000).Step);
    }

    [Fact]
    public void First_input_sample_primes_and_every_later_sample_emits_step_outputs()
    {
        var up = new LinearUpsampler(16_000, 48_000);
        var output = new short[up.MaxOutputFrames(4)];

        int written = up.Transform(new short[] { 100, 200, 200, 400 }, 4, output);

        Assert.Equal(1 + 3 * 3, written);   // priming sample + Step per later input
        // sample 100 primes; 100→200 ramps 133/166/200; 200→200 holds; 200→400 ramps 266/333/400
        // (integer division truncates the scaled delta BEFORE it is added to the anchor)
        Assert.Equal(new short[] { 100, 133, 166, 200, 200, 200, 200, 266, 333, 400 }, output[..written]);
    }

    [Fact]
    public void Constant_signal_stays_constant()
    {
        var up = new LinearUpsampler(8_000, 48_000);
        short[] input = new short[800];
        Array.Fill(input, (short)-1234);
        var output = new short[up.MaxOutputFrames(input.Length)];

        int written = up.Transform(input, input.Length, output);

        Assert.Equal(1 + 6 * 799, written);
        foreach (short frame in output[..written])
            Assert.Equal(-1234, frame);
    }

    [Fact]
    public void Chunked_feed_matches_whole_signal_feed()
    {
        // A full-scale swing exercises every interpolation phase; the chunk
        // boundaries (160 frames = 10 ms at 16 kHz) land mid-ramp.
        var whole = new LinearUpsampler(16_000, 48_000);
        short[] input = new short[1_600];
        for (int i = 0; i < input.Length; i++)
            input[i] = (short)(Math.Sin(i * 0.037) * 32_000);

        short[] wholeOutput = new short[whole.MaxOutputFrames(input.Length)];
        int wholeWritten = whole.Transform(input, input.Length, wholeOutput);

        var chunked = new LinearUpsampler(16_000, 48_000);
        var collected = new List<short>();
        for (int offset = 0; offset < input.Length; offset += 160)
        {
            int count = Math.Min(160, input.Length - offset);
            var chunkIn = new short[count];
            Array.Copy(input, offset, chunkIn, 0, count);
            var chunkOut = new short[chunked.MaxOutputFrames(count)];
            int written = chunked.Transform(chunkIn, count, chunkOut);
            for (int i = 0; i < written; i++) collected.Add(chunkOut[i]);
        }

        Assert.Equal(wholeWritten, collected.Count);
        Assert.Equal(wholeOutput[..wholeWritten], collected);
    }

    [Fact]
    public void One_second_at_16k_yields_one_second_at_48k_minus_the_priming_offset()
    {
        var up = new LinearUpsampler(16_000, 48_000);
        short[] input = new short[16_000];   // 1 s of capture-domain audio
        var output = new short[up.MaxOutputFrames(input.Length)];

        int written = up.Transform(input, input.Length, output);

        Assert.Equal(48_000 - 2, written);   // 1 + 3·(16000−1): the Step−1 priming offset, ~40 µs
    }

    [Fact]
    public void Reset_restarts_priming()
    {
        var up = new LinearUpsampler(16_000, 48_000);
        var output = new short[up.MaxOutputFrames(2)];

        up.Transform(new short[] { 100, 300 }, 2, output);
        up.Reset();
        int written = up.Transform(new short[] { -500, 0 }, 2, output);

        Assert.Equal(1 + 3, written);
        Assert.Equal(-500, output[0]);   // the fresh stream's first sample, not a continuation
        Assert.Equal(0, output[written - 1]);   // -500 → 0 ramp completes at 0
    }

    [Fact]
    public void Transform_rejects_undersized_output()
    {
        var up = new LinearUpsampler(16_000, 48_000);
        Assert.Throws<ArgumentException>(() =>
            up.Transform(new short[] { 1, 2 }, 2, new short[5]));   // 5 < 2·3
    }
}
