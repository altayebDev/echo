// tests/Echo.Core.Tests/Audio/AmbientClassifierStageTests.cs
using System;
using System.Collections.Generic;
using Echo.Core.Audio.Pipeline;
using Xunit;

namespace Echo.Core.Tests.Audio;

/// <summary>
/// Phase 5.1 sensing half: bit-exact passthrough, the dBFS level math, the
/// hysteresis gap (a level hovering around the threshold can never flap the
/// scene) and the dwell (passing noise never switches — sustained scenes do).
/// Tests use compressed-time constants (100 ms chunks, 300 ms dwell — the
/// real logic at 1/10th the dwell) so the 1 s warm-up window dominates the
/// timing; every rule under test is identical.
/// </summary>
public sealed class AmbientClassifierStageTests
{
    private const int SampleRate = 48_000;
    private const int BurstFrames = 480;   // 10 ms — the pipeline's burst size

    /// <summary>Stage with 100 ms chunks and a 300 ms dwell (3 chunks):
    /// decisions start once the 1 s warm-up window fills.</summary>
    private static AmbientClassifierStage NewStage() =>
        new(SampleRate, chunkMs: AmbientClassifierStage.ChunkMs,
            dwellMs: 300, enterLoudDb: AmbientClassifierStage.EnterLoudDb,
            exitLoudDb: AmbientClassifierStage.ExitLoudDb);

    /// <summary>Feeds <paramref name="seconds"/> of a sine whose RMS sits at
    /// the given dBFS level, in pipeline-sized bursts. Phase is continuous
    /// across the whole call; quantization noise is negligible above −40 dB.</summary>
    private static void Feed(AmbientClassifierStage stage, double levelDb, double seconds)
    {
        int totalFrames = (int)(SampleRate * seconds);
        var buffer = new short[BurstFrames];

        double rmsTarget = Math.Pow(10, levelDb / 20.0);
        double amplitude = rmsTarget * Math.Sqrt(2);   // sine with this peak has the target RMS

        for (int offset = 0; offset + BurstFrames <= totalFrames; offset += BurstFrames)
        {
            for (int i = 0; i < BurstFrames; i++)
            {
                double t = (offset + i) / (double)SampleRate;
                buffer[i] = (short)Math.Round(amplitude * 32768 * Math.Sin(2 * Math.PI * 440 * t));
            }

            stage.Process(buffer, BurstFrames);
        }
    }

    [Fact]
    public void Passthrough_is_bit_exact()
    {
        var stage = NewStage();
        var expected = new short[4 * BurstFrames];
        var rng = new Random(1234);
        for (int i = 0; i < expected.Length; i++)
        {
            expected[i] = (short)(rng.Next(-32768, 32767));
        }

        expected[10] = short.MinValue;
        expected[20] = short.MaxValue;
        var actual = (short[])expected.Clone();

        var burst = new short[BurstFrames];
        for (int offset = 0; offset < actual.Length; offset += BurstFrames)
        {
            Array.Copy(actual, offset, burst, 0, BurstFrames);
            int frames = stage.Process(burst, BurstFrames);
            Assert.Equal(BurstFrames, frames);
            Array.Copy(burst, 0, actual, offset, BurstFrames);
        }

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Digital_silence_stays_quiet_on_the_floor_level()
    {
        var stage = NewStage();
        var buffer = new short[BurstFrames];   // zeros

        for (int i = 0; i < 150; i++)          // 1.5 s of silence
        {
            stage.Process(buffer, BurstFrames);
        }

        Assert.True(stage.IsWarmedUp);
        Assert.Equal(AmbientScene.Quiet, stage.CurrentScene);
        Assert.Equal(AmbientClassifierStage.SilenceDb, stage.LevelDb);
    }

    [Fact]
    public void The_level_matches_the_expected_dbfs()
    {
        var stage = NewStage();
        Feed(stage, -20, 1.5);                 // RMS −20 dBFS sine

        Assert.True(stage.IsWarmedUp);
        Assert.InRange(stage.LevelDb, -20.9, -19.1);
    }

    [Fact]
    public void A_loud_scene_registers_after_the_dwell()
    {
        var stage = NewStage();
        var scenes = new List<AmbientScene>();
        stage.SceneChanged += (_, e) => scenes.Add(e.NewScene);

        Feed(stage, -10, 1.6);                 // well above the −24 dBFS entry

        Assert.Equal(AmbientScene.Loud, stage.CurrentScene);
        Assert.Equal([AmbientScene.Loud], scenes);
    }

    [Fact]
    public void A_level_wandering_in_the_hysteresis_gap_never_flaps()
    {
        var stage = NewStage();
        var scenes = new List<AmbientScene>();
        stage.SceneChanged += (_, e) => scenes.Add(e.NewScene);

        Feed(stage, -10, 1.6);                 // → Loud
        Assert.Equal(AmbientScene.Loud, stage.CurrentScene);

        // Alternating −28 / −22 dB chunks: the window mean sits at ≈ −25 dBFS,
        // inside the exit…enter gap — both streaks reset, the scene holds.
        int totalFrames = (int)(SampleRate * 2.0);
        var buffer = new short[BurstFrames];
        double loud = Math.Pow(10, -22 / 20.0) * Math.Sqrt(2);
        double soft = Math.Pow(10, -28 / 20.0) * Math.Sqrt(2);
        int phase = 0;
        for (int offset = 0; offset + BurstFrames <= totalFrames; offset += BurstFrames)
        {
            double amplitude = (offset / BurstFrames) % 2 == 0 ? loud : soft;
            for (int i = 0; i < BurstFrames; i++, phase++)
            {
                buffer[i] = (short)Math.Round(amplitude * 32768 * Math.Sin(2 * Math.PI * 440 * phase / SampleRate));
            }

            stage.Process(buffer, BurstFrames);
        }

        Assert.Equal(AmbientScene.Loud, stage.CurrentScene);
        Assert.Equal([AmbientScene.Loud], scenes);   // no new events since the first flip
    }

    [Fact]
    public void A_sustained_lull_returns_the_scene_to_quiet()
    {
        var stage = NewStage();
        var scenes = new List<AmbientScene>();
        stage.SceneChanged += (_, e) => scenes.Add(e.NewScene);

        Feed(stage, -10, 1.6);                 // → Loud
        Feed(stage, -50, 1.6);                 // well below the −32 dBFS exit

        Assert.Equal(AmbientScene.Quiet, stage.CurrentScene);
        Assert.Equal([AmbientScene.Loud, AmbientScene.Quiet], scenes);
    }

    [Fact]
    public void An_oscillating_threshold_level_from_quiet_never_switches()
    {
        var stage = NewStage();
        var scenes = new List<AmbientScene>();
        stage.SceneChanged += (_, e) => scenes.Add(e.NewScene);

        // Same alternating signal as the flap test, but from a cold start:
        // the mean stays below the entry threshold, so no dwell ever accrues.
        int totalFrames = (int)(SampleRate * 3.0);
        var buffer = new short[BurstFrames];
        double loud = Math.Pow(10, -22 / 20.0) * Math.Sqrt(2);
        double soft = Math.Pow(10, -28 / 20.0) * Math.Sqrt(2);
        int phase = 0;
        for (int offset = 0; offset + BurstFrames <= totalFrames; offset += BurstFrames)
        {
            double amplitude = (offset / BurstFrames) % 2 == 0 ? loud : soft;
            for (int i = 0; i < BurstFrames; i++, phase++)
            {
                buffer[i] = (short)Math.Round(amplitude * 32768 * Math.Sin(2 * Math.PI * 440 * phase / SampleRate));
            }

            stage.Process(buffer, BurstFrames);
        }

        Assert.Equal(AmbientScene.Quiet, stage.CurrentScene);
        Assert.Empty(scenes);
    }

    [Fact]
    public void Reset_returns_to_a_cold_quiet_state()
    {
        var stage = NewStage();
        Feed(stage, -10, 1.6);
        Assert.Equal(AmbientScene.Loud, stage.CurrentScene);

        stage.Reset();

        Assert.Equal(AmbientScene.Quiet, stage.CurrentScene);
        Assert.False(stage.IsWarmedUp);
        Assert.Equal(AmbientClassifierStage.SilenceDb, stage.LevelDb);
    }

    [Fact]
    public void An_inverted_hysteresis_gap_is_rejected()
    {
        Assert.Throws<ArgumentException>(
            () => new AmbientClassifierStage(SampleRate, enterLoudDb: -30, exitLoudDb: -24));
    }

    // ---- Phase 5.4: the sensitivity offset -------------------------------------

    /// <summary>−28 dBFS sits inside the shipped hysteresis gap (enter −24,
    /// exit −32): with offset 0 the scene can never decide.</summary>
    private const double GapLevelDb = -28;

    [Fact]
    public void Zero_offset_leaves_a_gap_level_undecided()
    {
        var stage = NewStage();

        Feed(stage, GapLevelDb, 2.5);

        Assert.Equal(AmbientScene.Quiet, stage.CurrentScene);   // hysteresis did its job
    }

    [Fact]
    public void Positive_offset_calls_a_quieter_room_loud()
    {
        var stage = NewStage();
        stage.SensitivityOffsetDb = 12f;   // enter becomes −36 dBFS

        Feed(stage, GapLevelDb, 2.5);

        Assert.Equal(AmbientScene.Loud, stage.CurrentScene);
    }

    [Fact]
    public void Negative_offset_makes_the_classifier_more_conservative()
    {
        // −20 dBFS enters loud at the shipped threshold but is still 8 dB
        // below the offset-shifted one (−24 + 12 = −12 dBFS).
        var conservative = NewStage();
        conservative.SensitivityOffsetDb = -12f;
        Feed(conservative, -20, 2.5);
        Assert.Equal(AmbientScene.Quiet, conservative.CurrentScene);

        var eager = NewStage();   // offset 0: the same level is a loud room
        Feed(eager, -20, 2.5);
        Assert.Equal(AmbientScene.Loud, eager.CurrentScene);
    }

    [Fact]
    public void The_offset_clamps_at_the_limit()
    {
        var stage = NewStage();
        stage.SensitivityOffsetDb = 99f;
        Assert.Equal(AmbientClassifierStage.MaxSensitivityOffsetDb, stage.SensitivityOffsetDb);

        stage.SensitivityOffsetDb = -99f;
        Assert.Equal(-AmbientClassifierStage.MaxSensitivityOffsetDb, stage.SensitivityOffsetDb);
    }
}