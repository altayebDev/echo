// src/Echo.Core/Audio/Pipeline/SoftLimiterStage.cs
using Echo.Core.Audio.Dsp;

namespace Echo.Core.Audio.Pipeline;

/// <summary>
/// Bridges the float-domain soft limiter (Phase 4.4) into the PCM16 stage chain:
/// short → float → peak-envelope limiting → short. Must sit LAST in the chain
/// (after EqualizerStage and GainStage) so it sees the boosted signal the
/// headset is about to receive. Below the threshold the stage is bit-transparent:
/// the fast path leaves the original short untouched, so quiet passages pass
/// without even a PCM16 rounding step.
/// </summary>
public sealed class SoftLimiterStage : IAudioStage, IResettableStage
{
    public SoftLimiterStage(int sampleRate) => Limiter = new SoftLimiter(sampleRate);

    /// <summary>The engine behind this stage — diagnostics read GainReductionDb here.</summary>
    public SoftLimiter Limiter { get; }

    /// <summary>Clears envelope and gain-recovery state (input switch). The
    /// threshold is a constant; nothing else to preserve.</summary>
    public void ResetState() => Limiter.Reset();

    public int Process(short[] buffer, int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            float x = buffer[i] / 32768f;
            float y = Limiter.ProcessSample(x);
            if (y == x) continue;   // fast path: below threshold, original short kept

            int scaled = (int)MathF.Round(y * 32768f);
            // saturate, don't wrap — a wrapped short is a full-scale polarity flip
            buffer[i] = (short)Math.Clamp(scaled, -32768, 32767);
        }
        return frames;
    }
}
