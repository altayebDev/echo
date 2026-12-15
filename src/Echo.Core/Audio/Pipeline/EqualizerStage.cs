// src/Echo.Core/Audio/Pipeline/EqualizerStage.cs
using Echo.Core.Audio.Dsp;

namespace Echo.Core.Audio.Pipeline;

/// <summary>
/// Bridges the float-domain 9-band Equalizer (Phase 4.1) into the PCM16 stage
/// chain: short → float → 9 peaking bands → saturate back to short.
/// Insert BEFORE GainStage (see GainStage's Phase 4 ordering note): band
/// shaping runs at unity-ish levels, the master boost comes last.
/// Band gains are driven by the audiogram prescription (Phase 4.2) through
/// Equalizer.SetBandGain; a PCM16 round-trip costs at most ±1 LSB.
/// </summary>
public sealed class EqualizerStage : IAudioStage, IResettableStage
{
    public EqualizerStage(int sampleRate) => Equalizer = new Equalizer(sampleRate);

    /// <summary>The engine behind this stage — prescription updates call SetBandGain here.</summary>
    public Equalizer Equalizer { get; }

    /// <summary>Clears biquad filter memory (input switch). Band gains are
    /// parameters and survive — the prescription is not the filter's memory.</summary>
    public void ResetState() => Equalizer.Reset();

    public int Process(short[] buffer, int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            float x = buffer[i] / 32768f;
            float y = Equalizer.ProcessSample(x);
            int scaled = (int)MathF.Round(y * 32768f);
            // saturate, don't wrap — a wrapped short is a full-scale polarity flip
            buffer[i] = (short)Math.Clamp(scaled, -32768, 32767);
        }
        return frames;
    }
}
