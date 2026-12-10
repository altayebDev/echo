namespace Echo.Core.Audio.Pipeline;

/// <summary>
/// Master volume stage: scales samples in place, frame count unchanged.
/// Gain may be written from the UI thread while the echo-process thread is
/// inside Process — a volatile float read/write is atomic in C#, and a
/// one-burst (~10 ms) stale gain is inaudible.
/// Phase 4 ordering note: keep this stage LAST in the chain (after EQ bands),
/// so boost is applied after filtering and band math never clips the short domain.
/// </summary>
public sealed class GainStage : IAudioStage
{
    /// <summary>Linear gain multiplier bounds. 1.0 = unity, 4.0 = +12 dB, 0 = mute.</summary>
    public const float MinGain = 0f;
    public const float MaxGain = 10f;

    private volatile float _gain = 1f;

    public float Gain
    {
        get => _gain;
        set => _gain = Math.Clamp(value, MinGain, MaxGain);
    }

    public int Process(short[] buffer, int frames)
    {
        float gain = _gain;
        if (gain == 1f) return frames;   // fast path: unity costs nothing

        for (int i = 0; i < frames; i++)
        {
            int scaled = (int)MathF.Round(buffer[i] * gain);
            // saturate, don't wrap — a wrapped short is a full-scale polarity flip
            buffer[i] = (short)Math.Clamp(scaled, -32768, 32767);
        }
        return frames;
    }
}
