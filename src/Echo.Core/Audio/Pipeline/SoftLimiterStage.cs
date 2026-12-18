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
/// Patch 38: <see cref="Enabled"/> (default on) bypasses the stage entirely —
/// a straight passthrough, not the below-threshold transparency — for users
/// who want the raw EQ × master-gain loudness and accept the clipping that a
/// 1500 % boost can produce. The flag is read once per Process call from the
/// audio thread; Settings flips it at runtime, and the limiter's envelope
/// state is reset on the audio thread's first disabled burst so a re-enable
/// never resurrects a stale duck.
/// </summary>
public sealed class SoftLimiterStage : IAudioStage, IResettableStage
{
    public SoftLimiterStage(int sampleRate) => Limiter = new SoftLimiter(sampleRate);

    /// <summary>The engine behind this stage — diagnostics read GainReductionDb here.</summary>
    public SoftLimiter Limiter { get; }

    private volatile bool _enabled = true;

    /// <summary>Whether the limiter is in the chain. False bypasses Process
    /// bit-exactly (the buffer is returned untouched — no float round trip, no
    /// envelope); true runs the peak limiter. Default on: it is the last
    /// safety net between a boosted signal and the eardrum (Phase 4.4).</summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>Clears envelope and gain-recovery state (input switch). The
    /// threshold is a constant; nothing else to preserve.</summary>
    public void ResetState() => Limiter.Reset();

    public int Process(short[] buffer, int frames)
    {
        // Patch 38 bypass: untouched buffer, bit-exact. The envelope reset
        // rides the audio thread (same thread as every other limiter state
        // write), so a re-enable starts from a fresh attack instead of the
        // duck the disabled window never produced.
        if (!_enabled)
        {
            Limiter.Reset();
            return frames;
        }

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
