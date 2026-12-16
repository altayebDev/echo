// tests/Echo.Core.Tests/Audio/GainStageTests.cs
using Echo.Core.Audio.Pipeline;
using Xunit;

namespace Echo.Core.Tests.Audio;

/// <summary>Phase 5.4 safety ceiling on the master gain: the instance
/// Ceiling narrows the hard 15.0× bound, Gain clamps to it, lowering the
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
        var stage = new GainStage { Ceiling = 25f };

        Assert.Equal(GainStage.MaxGain, stage.Ceiling);

        stage.Gain = 25f;
        Assert.Equal(GainStage.MaxGain, stage.Gain);   // the hard bound still rules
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
        stage.Gain = 15f;                           // the hard ceiling

        short[] buffer = [-16000, 4000];
        stage.Process(buffer, buffer.Length);

        Assert.Equal(short.MinValue, buffer[0]);    // -240000 clamps, never wraps positive
        Assert.Equal(32767, buffer[1]);
    }
}
