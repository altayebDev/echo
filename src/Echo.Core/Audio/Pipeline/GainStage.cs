namespace Echo.Core.Audio.Pipeline;

/// <summary>
/// Master volume stage: scales samples in place, frame count unchanged.
/// Gain may be written from the UI thread while the echo-process thread is
/// inside Process — a volatile float read/write is atomic in C#, and a
/// one-burst (~10 ms) stale gain is inaudible.
/// Phase 4 ordering note: keep this stage LAST in the chain (after EQ bands),
/// so boost is applied after filtering and band math never clips the short domain.
/// Phase 5.4 safety ceiling: the instance <see cref="Ceiling"/> narrows the
/// hard-coded 30.0× bound for a session (Settings' master-volume ceiling
/// writes it at runtime; it defaults to the full range and can never exceed
/// it). The ceiling uses the same volatile-float contract as the gain: a
/// one-burst stale value is inaudible, and the clamp can only ever be
/// conservative while the write lands.
/// Patch 32 (5.5 howl auto-duck): the instance <see cref="Duck"/> is a second
/// multiplier (0–1, default 1) the HowlAutoDuck controller ramps down when
/// the notch bank crowds and the limiter rides its ceiling. It multiplies
/// INTO the same saturating scale — the user's volume (Gain) stays the
/// source of truth the sliders wrote, so raising the volume afterwards
/// can restore the duck to unity without desyncing the UI.
/// </summary>
public sealed class GainStage : IAudioStage
{
    /// <summary>Linear gain multiplier bounds. 1.0 = unity, 30.0 = +29.5 dB ceiling, 0 = mute.
    /// 30.0 matches the three-stage volume slider (3 × 1000 %, Patch 40's
    /// doubling of the old 3 × 500 %). The soft limiter delivered in Phase 4.4
    /// makes this ceiling safe to ride — it sits AFTER this stage and sees the
    /// boosted signal, so riding 30× still lands on its −0.9 dBFS ceiling,
    /// never on a wrap.</summary>
    public const float MinGain = 0f;
    public const float MaxGain = 30f;

    private volatile float _gain = 1f;
    private volatile float _ceiling = MaxGain;
    private volatile float _duck = 1f;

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

    /// <summary>Howl auto-duck multiplier (Patch 32), 0–1, default 1 = no
    /// duck. Written only by the <see cref="HowlAutoDuck"/> controller (its
    /// ramp) and reset to 1 when the user touches the volume or the engine
    /// stops. Same volatile contract as Gain: one burst (~10 ms) of stale
    /// duck is inaudible.</summary>
    public float Duck
    {
        get => _duck;
        set => _duck = Math.Clamp(value, 0f, 1f);
    }

    public int Process(short[] buffer, int frames)
    {
        float gain = _gain * _duck;
        if (gain == 1f) return frames;   // fast path: unity (no boost, no duck) costs nothing

        for (int i = 0; i < frames; i++)
        {
            int scaled = (int)MathF.Round(buffer[i] * gain);
            // saturate, don't wrap — a wrapped short is a full-scale polarity flip
            buffer[i] = (short)Math.Clamp(scaled, -32768, 32767);
        }
        return frames;
    }
}
