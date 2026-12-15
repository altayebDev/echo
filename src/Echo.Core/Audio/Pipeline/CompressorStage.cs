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
/// </summary>
public sealed class CompressorStage : IAudioStage, IResettableStage
{
    public CompressorStage(int sampleRate) => Compressor = new PerBandCompressor(sampleRate);

    /// <summary>The engine behind this stage — diagnostics read MaxGainReductionDb here.</summary>
    public PerBandCompressor Compressor { get; }

    /// <summary>Clears crossover and envelope state (input switch). Threshold
    /// and ratio are constants; nothing else to preserve.</summary>
    public void ResetState() => Compressor.Reset();

    public int Process(short[] buffer, int frames)
    {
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
