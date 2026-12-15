// src/Echo.Core/Audio/Dsp/BiquadCoefficients.cs
namespace Echo.Core.Audio.Dsp;

/// <summary>
/// Normalised (a0 = 1) transfer-function coefficients of one biquad section:
/// H(z) = (B0 + B1·z⁻¹ + B2·z⁻²) / (1 + A1·z⁻¹ + A2·z⁻²).
/// Double precision on purpose: the RBJ formulas below are computed once per
/// gain change, and the extra digits keep the pole radius accurate for the
/// low bands (250 Hz at a 48 kHz sample rate has w0 ≈ 0.033 rad).
/// </summary>
public readonly record struct BiquadCoefficients(
    double B0, double B1, double B2, double A1, double A2)
{
    /// <summary>
    /// Peaking EQ (bell) coefficients from the RBJ Audio EQ Cookbook
    /// (Robert Bristow-Johnson, section 5), computed in double precision:
    ///   A     = 10^(gainDb / 40)          — /40, not /20, by the cookbook
    ///   w0    = 2π·centerHz / sampleRate
    ///   alpha = sin(w0) / (2·q)
    ///   b0 = 1 + alpha·A     b1 = -2·cos(w0)     b2 = 1 - alpha·A
    ///   a0 = 1 + alpha / A   a1 = -2·cos(w0)     a2 = 1 - alpha / A
    /// All outputs are divided by a0. A unity-gain band (0 dB) collapses to
    /// B0 = 1, B1 = A1, B2 = A2 — an exact identity filter.
    /// </summary>
    public static BiquadCoefficients Peaking(double sampleRate, double centerHz, double gainDb, double q)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Sample rate must be positive.");
        if (centerHz <= 0 || centerHz >= sampleRate / 2)
            throw new ArgumentOutOfRangeException(nameof(centerHz), centerHz,
                "Center frequency must be above 0 Hz and strictly below Nyquist (sampleRate / 2).");
        if (q <= 0)
            throw new ArgumentOutOfRangeException(nameof(q), q, "Q must be positive.");

        double amplitude = Math.Pow(10.0, gainDb / 40.0);
        double w0 = 2.0 * Math.PI * centerHz / sampleRate;
        double alpha = Math.Sin(w0) / (2.0 * q);

        double b0 = 1.0 + alpha * amplitude;
        double b1 = -2.0 * Math.Cos(w0);
        double b2 = 1.0 - alpha * amplitude;
        double a0 = 1.0 + alpha / amplitude;

        return new BiquadCoefficients(b0 / a0, b1 / a0, b2 / a0, b1 / a0, (1.0 - alpha / amplitude) / a0);
    }

    /// <summary>
    /// 2nd-order Butterworth low-pass (RBJ cookbook section 1, Q = 1/√2):
    ///   b0 = (1 − cos w0)/2   b1 = 1 − cos w0   b2 = (1 − cos w0)/2
    ///   a0 = 1 + alpha        a1 = −2·cos w0    a2 = 1 − alpha
    /// Two of these cascaded at the same corner frequency are a 4th-order
    /// Linkwitz-Riley (LR4) crossover leg — see LinkwitzRiley3Way.
    /// </summary>
    public static BiquadCoefficients ButterworthLowPass(double sampleRate, double cutoffHz)
    {
        Validate(sampleRate, cutoffHz);
        double w0 = 2.0 * Math.PI * cutoffHz / sampleRate;
        double cosW0 = Math.Cos(w0);
        double alpha = Math.Sin(w0) / Math.Sqrt(2.0);   // Q = 1/√2

        double b0 = (1.0 - cosW0) / 2.0;
        double b1 = 1.0 - cosW0;
        double b2 = b0;
        double a0 = 1.0 + alpha;

        return new BiquadCoefficients(b0 / a0, b1 / a0, b2 / a0, -2.0 * cosW0 / a0, (1.0 - alpha) / a0);
    }

    /// <summary>
    /// 2nd-order Butterworth high-pass (RBJ cookbook section 2, Q = 1/√2):
    /// the mirror of the low-pass — b-row negated and reversed around the
    /// (1 + cos w0)/2 prototype, a-row identical.
    /// </summary>
    public static BiquadCoefficients ButterworthHighPass(double sampleRate, double cutoffHz)
    {
        Validate(sampleRate, cutoffHz);
        double w0 = 2.0 * Math.PI * cutoffHz / sampleRate;
        double cosW0 = Math.Cos(w0);
        double alpha = Math.Sin(w0) / Math.Sqrt(2.0);   // Q = 1/√2

        double b0 = (1.0 + cosW0) / 2.0;
        double b1 = -(1.0 + cosW0);
        double b2 = b0;
        double a0 = 1.0 + alpha;

        return new BiquadCoefficients(b0 / a0, b1 / a0, b2 / a0, -2.0 * cosW0 / a0, (1.0 - alpha) / a0);
    }

    private static void Validate(double sampleRate, double cutoffHz)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Sample rate must be positive.");
        if (cutoffHz <= 0 || cutoffHz >= sampleRate / 2)
            throw new ArgumentOutOfRangeException(nameof(cutoffHz), cutoffHz,
                "Cutoff frequency must be above 0 Hz and strictly below Nyquist (sampleRate / 2).");
    }
}
