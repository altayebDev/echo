// tests/Echo.Core.Tests/Audio/GainStageTests.cs
using Echo.Core.Audio.Pipeline;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests.Audio;

/// <summary>Phase 5.4 safety ceiling on the master gain: the instance
/// Ceiling narrows the hard 30.0× bound (Patch 40 doubled the old 15.0×
/// along with the volume slider), Gain clamps to it, lowering the
/// ceiling clamps the CURRENT gain down in the same setter (a lowered limit
/// must reach the live audio immediately), and nothing can ever exceed the
/// hard bound — not the ceiling, not the gain.</summary>
public sealed class GainStageTests
{
    [Fact]
    public void Ceiling_defaults_to_the_full_range()
    {
        var stage = new GainStage();

        Assert.Equal(GainStage.MaxGain, stage.Ceiling);
    }

    [Fact]
    public void Gain_clamps_to_the_narrowed_ceiling()
    {
        var stage = new GainStage { Ceiling = 3f };

        stage.Gain = 10f;

        Assert.Equal(3f, stage.Gain);
    }

    [Fact]
    public void Ceiling_cannot_exceed_the_hard_bound()
    {
        var stage = new GainStage { Ceiling = 45f };

        Assert.Equal(GainStage.MaxGain, stage.Ceiling);

        stage.Gain = 45f;
        Assert.Equal(GainStage.MaxGain, stage.Gain);   // the hard bound still rules
    }

    [Fact]
    public void The_hard_bound_matches_the_three_stage_slider()
    {
        // Patch 40's contract: the engine's hard ceiling and the UI's
        // three-stage slider say the same thing — 3000 % is 30.0×, end to end.
        Assert.Equal(3000, HomeViewModel.MaxVolumePercent);
        Assert.Equal(3 * HomeViewModel.StageSpanPercent, HomeViewModel.MaxVolumePercent);
        Assert.Equal(HomeViewModel.MaxVolumePercent / 100f, GainStage.MaxGain);
    }

    [Fact]
    public void Lowering_the_ceiling_clamps_the_current_gain_down_immediately()
    {
        var stage = new GainStage();
        stage.Gain = 10f;

        stage.Ceiling = 2f;

        Assert.Equal(2f, stage.Gain);   // not on the next slider move — now
    }

    [Fact]
    public void A_ceiling_above_the_default_gain_leaves_the_default_untouched()
    {
        // Ceiling only ever clamps DOWNWARD; the 1.0 unity default below the
        // ceiling is exactly the restore-then-raise flow's starting point.
        var stage = new GainStage { Ceiling = 2f };

        Assert.Equal(1f, stage.Gain);
    }

    [Fact]
    public void Process_scales_with_the_ceiling_obeying_gain()
    {
        var stage = new GainStage { Ceiling = 2f };
        stage.Gain = 4f;                            // clamped to 2.0 by the ceiling

        short[] buffer = [1000, -1000, 16000, -16000];
        int frames = stage.Process(buffer, buffer.Length);

        Assert.Equal(buffer.Length, frames);
        Assert.Equal(2000, buffer[0]);
        Assert.Equal(-2000, buffer[1]);
        Assert.Equal(32000, buffer[2]);
        Assert.Equal(-32000, buffer[3]);
    }

    [Fact]
    public void Process_saturates_instead_of_wrapping()
    {
        var stage = new GainStage();
        stage.Gain = 30f;                           // the hard ceiling

        short[] buffer = [-16000, 4000];
        stage.Process(buffer, buffer.Length);

        Assert.Equal(short.MinValue, buffer[0]);    // -240000 clamps, never wraps positive
        Assert.Equal(32767, buffer[1]);
    }

    // ---- Patch 32: the howl auto-duck multiplier ----------------------------

    [Fact]
    public void Duck_defaults_to_unity_and_leaves_the_samples_bit_exact()
    {
        var stage = new GainStage();
        stage.Gain = 3f;

        Assert.Equal(1f, stage.Duck);

        short[] buffer = [123, -456, 7890];
        stage.Process(buffer, buffer.Length);

        Assert.Equal([369, -1368, 23670], buffer);  // 3.0 × 1.0 — exactly the slider's own sound, duck adds nothing
    }

    [Fact]
    public void Duck_clamps_into_the_unit_range()
    {
        var stage = new GainStage();

        stage.Duck = 1.5f;
        Assert.Equal(1f, stage.Duck);               // a duck cannot boost

        stage.Duck = -0.2f;
        Assert.Equal(0f, stage.Duck);
    }

    [Fact]
    public void Duck_scales_the_output_on_top_of_the_gain()
    {
        var stage = new GainStage { Duck = 0.5f };  // −6 dB of duck, unity gain

        short[] buffer = [1000, -1000, 8000, -8000];
        stage.Process(buffer, buffer.Length);

        Assert.Equal(500, buffer[0]);
        Assert.Equal(-500, buffer[1]);
        Assert.Equal(4000, buffer[2]);
        Assert.Equal(-4000, buffer[3]);
    }

    [Fact]
    public void Duck_zero_mutes_even_at_full_gain()
    {
        var stage = new GainStage();
        stage.Gain = 30f;                           // the hard ceiling

        stage.Duck = 0f;

        short[] buffer = [1000, -1000, 30000];
        stage.Process(buffer, buffer.Length);

        Assert.Equal([0, 0, 0], buffer);            // the −∞ dB end of the ramp
    }

    [Fact]
    public void Gain_and_duck_multiply_into_one_saturating_scale()
    {
        var stage = new GainStage();
        stage.Gain = 2f;
        stage.Duck = 0.5f;                          // net unity → the fast path's product

        short[] buffer = [1000, -1000];
        stage.Process(buffer, buffer.Length);

        Assert.Equal([1000, -1000], buffer);        // 2.0 × 0.5 = exactly the original
    }
}
