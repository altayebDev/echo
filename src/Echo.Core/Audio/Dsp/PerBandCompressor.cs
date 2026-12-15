// src/Echo.Core/Audio/Dsp/PerBandCompressor.cs
namespace Echo.Core.Audio.Dsp;

/// <summary>
/// Phase 5.2: the WDRC (wide-dynamic-range compression) engine every hearing
/// aid runs. The half-gain prescription is a static compromise, and the reason
/// it is *half* is recruitment (documented in Prescription.cs): a damaged ear
/// compresses loudness on its own, so full gain would hurt on loud passages.
/// The 4.4 limiter only reacts at full scale, far above the comfortable range.
/// This engine closes the gap per frequency region: quiet sounds keep their
/// boost, loud sounds in a band get less of it.
///
/// Per channel (low / mid / high from LinkwitzRiley3Way):
///   1. A peak envelope follower — attack ≈ 5 ms, release ≈ 100 ms (taus).
///   2. A Zölzer soft-knee compressor, the same curve construction the
///      SoftLimiter uses, generalised from the limiter's brickwall (ratio ∞)
///      to a 2:1 slope: below the knee bottom the channel is untouched,
///      inside the 6 dB knee the reduction ramps quadratically, above it the
///      over-threshold amount is halved (2:1).
///   3. The compressed bands are summed back — flat by crossover design.
///
/// Downward compression only, no makeup gain: the prescription and the master
/// slider own loudness; this engine only takes away where a band is loud.
/// There is deliberately no user-facing knob in 5.2 (same call as the 4.4
/// limiter) — constants are public so on-device trials can retune, and a
/// "compression strength" preference is a 5.4 candidate.
///
/// Chain position: EQ → Compressor → Gain → Guard/Limiter. It must see the
/// EQ-shaped signal (the frequency balance the ear needs) but act
/// input-referred, before the master boost; the limiter stays last as the
/// never-exceed safety net. The steady state allocates nothing.
/// </summary>
public sealed class PerBandCompressor
{
    private const float MinEnv = 1e-6f;
    private const float Ln10Over20 = 0.11512925464970229f;   // ln(10)/20 — dB ⇄ linear without MathF.Pow

    /// <summary>Frequency regions, in Hz — mirrored from LinkwitzRiley3Way.</summary>
    public const float LowSplitHz = LinkwitzRiley3Way.LowSplitHz;
    public const float HighSplitHz = LinkwitzRiley3Way.HighSplitHz;

    /// <summary>Compression threshold per channel, in dBFS. The plan's value:
    /// a band louder than ≈ −30 dBFS starts giving back some of its gain.</summary>
    public const float ThresholdDb = -30f;

    /// <summary>Above the knee, over-threshold dB are divided by this.</summary>
    public const float Ratio = 2f;

    /// <summary>Soft-knee width in dB, centred on the threshold — same
    /// construction (and same number) as the SoftLimiter's knee.</summary>
    public const float KneeWidthDb = 6f;

    /// <summary>Envelope time constants. Fast enough to duck a syllable,
    /// slow enough not to pump between words.</summary>
    public const float AttackTauSec = 0.005f;
    public const float ReleaseTauSec = 0.1f;

    private readonly LinkwitzRiley3Way _crossover;
    private readonly float _attack, _release;
    private readonly float _kneeHalfDb;

    // Per-channel envelope and last static reduction, audio thread only.
    private readonly float[] _env = new float[3];
    private readonly float[] _reductionDb = new float[3];

    public PerBandCompressor(int sampleRate)
    {
        _crossover = new LinkwitzRiley3Way(sampleRate);
        _attack = MathF.Exp(-1f / (AttackTauSec * sampleRate));
        _release = MathF.Exp(-1f / (ReleaseTauSec * sampleRate));
        _kneeHalfDb = KneeWidthDb / 2f;
    }

    /// <summary>The largest current gain reduction across the three channels,
    /// in dB (0 = untouched). Diagnostics only — the compressor's analogue of
    /// SoftLimiter.GainReductionDb.</summary>
    public float MaxGainReductionDb =>
        MathF.Max(_reductionDb[0], MathF.Max(_reductionDb[1], _reductionDb[2]));

    /// <summary>Current gain reduction of one channel (0 = low, 1 = mid, 2 = high).</summary>
    public float GetChannelReductionDb(int channel) => _reductionDb[channel];

    /// <summary>Processes one sample: split → compress per band → sum back.</summary>
    public float ProcessSample(float x)
    {
        _crossover.Process(x, out float low, out float mid, out float high);
        low = CompressChannel(0, low);
        mid = CompressChannel(1, mid);
        high = CompressChannel(2, high);
        return low + mid + high;
    }

    /// <summary>Clears envelope and filter state (e.g. on engine restart).</summary>
    public void Reset()
    {
        _crossover.Reset();
        Array.Clear(_env);
        Array.Clear(_reductionDb);
    }

    private float CompressChannel(int channel, float x)
    {
        float a = MathF.Abs(x);

        // Peak envelope: exponential attack/release, one coefficient branch.
        float env = _env[channel];
        float coef = a > env ? _attack : _release;
        env = a + coef * (env - a);
        _env[channel] = env;

        float target = TargetGain(channel, env);
        return x * target;
    }

    /// <summary>Static gain for one channel at an envelope level. Below the
    /// knee bottom the fast path answers 1 without touching a transcendental.</summary>
    private float TargetGain(int channel, float env)
    {
        if (env < MinEnv)
        {
            _reductionDb[channel] = 0f;
            return 1f;
        }

        float envDb = 20f * MathF.Log10(env);
        float d = envDb - ThresholdDb + _kneeHalfDb;   // distance into the knee, dB
        if (d <= 0f)
        {
            _reductionDb[channel] = 0f;
            return 1f;                                 // below the knee: untouched
        }

        float slope = 1f - 1f / Ratio;                 // 0.5 at 2:1; the limiter is the slope-1 (ratio ∞) case
        float reductionDb = d >= KneeWidthDb
            ? slope * d                                // above the knee top: ratio law
            : slope * d * d / (2f * KneeWidthDb);      // quadratic ramp through the knee (Zölzer)

        _reductionDb[channel] = reductionDb;
        return MathF.Exp(-reductionDb * Ln10Over20);   // 10^(−reduction/20)
    }
}
