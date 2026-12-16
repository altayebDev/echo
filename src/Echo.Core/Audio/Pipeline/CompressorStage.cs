// src/Echo.Core/Audio/Pipeline/CompressorStage.cs
using Echo.Core.Audio.Dsp;

namespace Echo.Core.Audio.Pipeline;

/// <summary>
/// Bridges the float-domain per-band compressor (Phase 5.2) into the PCM16
/// stage chain: short → float → 3-way crossover + WDRC → short.
/// Insert AFTER EqualizerStage and BEFORE GainStage (see GainStage's ordering
/// note and PerBandCompressor's chain-position note): compression must see the
/// EQ-shaped signal but act input-referred, before the master boost. A PCM16
/// round trip costs at most ±1 LSB, the same price EqualizerStage pays.
/// Below the knee bottom the engine's math is an identity (flat-sum crossover,
/// unit gains), so silence stays bit-exact through the rounding.
/// Phase 5.4: <see cref="Enabled"/> (default on) bypasses the stage entirely
/// — a straight passthrough, not the below-knee identity — for users who
/// prefer the pre-5.2 sound. The flag is read once per Process call from the
/// audio thread; Settings flips it at runtime.
/// </summary>
public sealed class CompressorStage : IAudioStage, IResettableStage
{
    public CompressorStage(int sampleRate) => Compressor = new PerBandCompressor(sampleRate);

    /// <summary>The engine behind this stage — diagnostics read MaxGainReductionDb here.</summary>
    public PerBandCompressor Compressor { get; }

    private volatile bool _enabled = true;

    /// <summary>Whether compression is in the chain. False bypasses Process
    /// bit-exactly (the buffer is returned untouched); true runs the WDRC
    /// engine. Default on — compression is part of the sound unless the user
    /// turns it off (Phase 5.4).</summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>Clears crossover and envelope state (input switch). Threshold
    /// and ratio are constants; nothing else to preserve.</summary>
    public void ResetState() => Compressor.Reset();

    public int Process(short[] buffer, int frames)
    {
        if (!_enabled) return frames;   // Phase 5.4 bypass: untouched buffer, bit-exact

        for (int i = 0; i < frames; i++)
        {
            float x = buffer[i] / 32768f;
            float y = Compressor.ProcessSample(x);
            int scaled = (int)MathF.Round(y * 32768f);
            // saturate, don't wrap — a wrapped short is a full-scale polarity flip
            buffer[i] = (short)Math.Clamp(scaled, -32768, 32767);
        }
        return frames;
    }
}
