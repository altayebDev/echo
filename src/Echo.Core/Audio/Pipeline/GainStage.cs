namespace Echo.Core.Audio.Pipeline;

/// <summary>
/// Master volume stage: scales samples in place, frame count unchanged.
/// Gain may be written from the UI thread while the echo-process thread is
/// inside Process — a volatile float read/write is atomic in C#, and a
/// one-burst (~10 ms) stale gain is inaudible.
/// Phase 4 ordering note: keep this stage LAST in the chain (after EQ bands),
/// so boost is applied after filtering and band math never clips the short domain.
/// Phase 5.4 safety ceiling: the instance <see cref="Ceiling"/> narrows the
/// hard-coded 15.0× bound for a session (Settings' master-volume ceiling
/// writes it at runtime; it defaults to the full range and can never exceed
/// it). The ceiling uses the same volatile-float contract as the gain: a
/// one-burst stale value is inaudible, and the clamp can only ever be
/// conservative while the write lands.
/// </summary>
public sealed class GainStage : IAudioStage
{
    /// <summary>Linear gain multiplier bounds. 1.0 = unity, 15.0 = +23.5 dB ceiling, 0 = mute.
    /// 15.0 matches the three-stage volume slider (3 × 500 %). The soft limiter
    /// delivered in Phase 4.4 makes this ceiling safe to ride.</summary>
    public const float MinGain = 0f;
    public const float MaxGain = 15f;

    private volatile float _gain = 1f;
    private volatile float _ceiling = MaxGain;

    /// <summary>This instance's loudest allowed gain. Defaults to (and can
    /// never exceed) <see cref="MaxGain"/>; Settings' volume ceiling lowers
    /// it. Writes clamp into [MinGain, MaxGain]; reads are atomic. Lowering
    /// the ceiling also clamps the CURRENT gain down immediately — a lowered
    /// limit must reach the live audio in the same setter, not wait for the
    /// next slider move (Phase 5.4: "lowering it clamps the current volume
    /// too").</summary>
    public float Ceiling
    {
        get => _ceiling;
        set
        {
            _ceiling = Math.Clamp(value, MinGain, MaxGain);
            if (_gain > _ceiling) _gain = _ceiling;
        }
    }

    public float Gain
    {
        get => _gain;
        set => _gain = Math.Clamp(value, MinGain, _ceiling);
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
