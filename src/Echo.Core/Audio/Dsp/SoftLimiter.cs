// src/Echo.Core/Audio/Dsp/SoftLimiter.cs
namespace Echo.Core.Audio.Dsp;

/// <summary>
/// Phase 4.4 safety limiter (float domain, −1…+1). The loud-end partner of the
/// half-gain prescription: sensorineural recruitment compresses loud tolerance,
/// so a boost that is comfortable for whispers must never slam at full scale.
/// Below the knee the limiter is bit-transparent (fast path returns the
/// input untouched); above the knee top the output is held at exactly the
/// threshold, so a full-scale input lands ≈ 0.86 and anything louder is held
/// at ≈ 0.9 full scale.
///
/// Design: peak-envelope detection with instant attack and a 150 ms exponential
/// release, plus a 50 ms one-pole release on the gain itself so recovering
/// passages swell instead of zipper. The static curve is a Zölzer soft knee
/// (6 dB wide, centered on the threshold) with a brickwall above it: anything
/// at or above the knee top comes out at exactly Threshold (≈ 0.9 full scale),
/// full-scale material lands ≈ 0.86, and quieter passages pass untouched.
/// Chain position is LAST (after GainStage — see GainStage's ordering note): it
/// sees the boosted signal, ducks sustained peaks, and thereby protects against
/// both loud passages and feedback howl. A single-sample overshoot that
/// GainStage already clamped cannot be undone here; the limiter's job is to
/// stop the clipping from continuing.
/// </summary>
public sealed class SoftLimiter
{
    /// <summary>Working ceiling as a fraction of full scale (0.9 ≈ −0.9 dBFS).
    /// Anything above the knee top comes out at exactly this level.</summary>
    public const float Threshold = 0.9f;

    /// <summary>Soft-knee width: reduction ramps in over this many dB around the
    /// threshold (± half width), so material hovering around the ceiling
    /// distorts less. Above the knee top the curve is a brickwall.</summary>
    public const float KneeWidthDb = 6f;

    /// <summary>Envelope release time constant. Slow enough to hold through
    /// 50 Hz ripple, fast enough to stop pumping between words.</summary>
    public const float EnvReleaseTauSec = 0.15f;

    /// <summary>Gain release time constant (recovery); ducking is instant.</summary>
    public const float GainReleaseTauSec = 0.05f;

    private const float MinEnv = 1e-6f;

    private readonly float _envRelease;
    private readonly float _gainRelease;
    private readonly float _thresholdDb;
    private readonly float _kneeHalfDb;

    private float _env;
    private float _gain = 1f;

    public SoftLimiter(int sampleRate)
    {
        _envRelease = MathF.Exp(-1f / (EnvReleaseTauSec * sampleRate));
        _gainRelease = MathF.Exp(-1f / (GainReleaseTauSec * sampleRate));
        _thresholdDb = 20f * MathF.Log10(Threshold);
        _kneeHalfDb = KneeWidthDb / 2f;
    }

    /// <summary>Current gain reduction in dB (0 = untouched). Diagnostics only.</summary>
    public float GainReductionDb => 20f * MathF.Log10(MathF.Max(_gain, MinEnv));

    /// <summary>Clears envelope and gain state (Phase 5.3 input switch, engine
    /// restart): the next sample is treated as a fresh attack, not a recovery
    /// from a duck the new input never produced.</summary>
    public void Reset()
    {
        _env = 0f;
        _gain = 1f;
    }

    public float ProcessSample(float x)
    {
        float a = MathF.Abs(x);

        // Envelope: instant attack, exponential release.
        _env = a > _env ? a : a + _envRelease * (_env - a);

        float target = TargetGain(_env);

        // Gain: duck instantly, recover smoothly.
        _gain = target < _gain ? target : target + _gainRelease * (_gain - target);

        if (_gain >= 0.9995f) return x;   // transparency fast path — sample untouched
        return x * _gain;
    }

    private float TargetGain(float env)
    {
        if (env < MinEnv) return 1f;

        float xDb = 20f * MathF.Log10(env);

        // Zölzer soft knee centered on the threshold; brickwall above the knee
        // top (y = threshold exactly), identity below the knee bottom.
        float d = xDb - _thresholdDb + _kneeHalfDb;
        if (d <= 0f) return 1f;                     // below the knee: untouched

        float yDb = d >= KneeWidthDb
            ? _thresholdDb                          // brickwall above the knee
            : xDb - d * d / (2f * KneeWidthDb);     // quadratic ramp through the knee

        return MathF.Pow(10f, (yDb - xDb) / 20f);
    }
}
