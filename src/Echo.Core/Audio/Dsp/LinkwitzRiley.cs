// src/Echo.Core/Audio/Dsp/LinkwitzRiley.cs
namespace Echo.Core.Audio.Dsp;

/// <summary>
/// Phase 5.2: a 3-way Linkwitz-Riley crossover bank — the frequency splitter
/// under per-band compression. Two 4th-order splits (LR4 = two cascaded
/// 2nd-order Butterworth sections per leg) divide the spectrum into
///   low  = LP4 @ LowSplitHz                       (≈ 125–750 Hz)
///   mid  = HP4 @ LowSplitHz → LP4 @ HighSplitHz   (≈ 750 Hz–3 kHz)
///   high = HP4 @ HighSplitHz                      (≥ 3 kHz)
///
/// LR4 is the crossover hearing aids and PA systems standardise on because the
/// two legs at a split are *in phase* (360° relative phase) and power-
/// complementary, so summing the three bands back reconstructs the input with
/// a mathematically flat magnitude response — unlike summing nine peaking
/// filters, which combs and phase-shifts. A test pins the recombination to
/// ±0.5 dB across the spectrum.
///
/// 3 channels is where budget hearing aids live (2–4 channels); more channels
/// later means more crossovers, not a redesign.
///
/// Implementation is the same transposed direct-form-II biquad cascade the
/// Equalizer runs: coefficients built in double once (48 kHz mono pipeline,
/// splits never move), pre-cast to float so the per-sample path touches no
/// doubles, states in float, zero allocation in the steady state.
/// </summary>
public sealed class LinkwitzRiley3Way
{
    /// <summary>Low/mid split. Plan 5.2: low band ≈ 125–750 Hz.</summary>
    public const float LowSplitHz = 750f;

    /// <summary>Mid/high split. Plan 5.2: mid band ≈ 750 Hz–3 kHz.</summary>
    public const float HighSplitHz = 3000f;

    /// <summary>One biquad section with coefficients pre-cast to the float
    /// audio path — built once, read per sample.</summary>
    private readonly struct Section
    {
        public readonly float B0, B1, B2, A1, A2;

        public Section(in BiquadCoefficients c)
        {
            B0 = (float)c.B0; B1 = (float)c.B1; B2 = (float)c.B2;
            A1 = (float)c.A1; A2 = (float)c.A2;
        }
    }

    private readonly Section _lpLow, _hpLow, _lpHigh, _hpHigh;   // 4 distinct; each LR4 leg uses its section twice

    // TDF2 state for the six cascaded sections, audio thread only.
    private float _lpLowZ1, _lpLowZ2, _lpLow2Z1, _lpLow2Z2;
    private float _hpLowZ1, _hpLowZ2, _hpLow2Z1, _hpLow2Z2;
    private float _lpHighZ1, _lpHighZ2, _lpHigh2Z1, _lpHigh2Z2;
    private float _hpHighZ1, _hpHighZ2, _hpHigh2Z1, _hpHigh2Z2;

    public LinkwitzRiley3Way(int sampleRate)
    {
        _lpLow = new Section(BiquadCoefficients.ButterworthLowPass(sampleRate, LowSplitHz));
        _hpLow = new Section(BiquadCoefficients.ButterworthHighPass(sampleRate, LowSplitHz));
        _lpHigh = new Section(BiquadCoefficients.ButterworthLowPass(sampleRate, HighSplitHz));
        _hpHigh = new Section(BiquadCoefficients.ButterworthHighPass(sampleRate, HighSplitHz));
    }

    /// <summary>Splits one sample into the three bands.</summary>
    public void Process(float x, out float low, out float mid, out float high)
    {
        // Low leg: LP4 @ LowSplitHz.
        low = Biquad(x, _lpLow, ref _lpLowZ1, ref _lpLowZ2);
        low = Biquad(low, _lpLow, ref _lpLow2Z1, ref _lpLow2Z2);

        // Mid leg: HP4 @ LowSplitHz → LP4 @ HighSplitHz.
        mid = Biquad(x, _hpLow, ref _hpLowZ1, ref _hpLowZ2);
        mid = Biquad(mid, _hpLow, ref _hpLow2Z1, ref _hpLow2Z2);
        mid = Biquad(mid, _lpHigh, ref _lpHighZ1, ref _lpHighZ2);
        mid = Biquad(mid, _lpHigh, ref _lpHigh2Z1, ref _lpHigh2Z2);

        // High leg: HP4 @ HighSplitHz.
        high = Biquad(x, _hpHigh, ref _hpHighZ1, ref _hpHighZ2);
        high = Biquad(high, _hpHigh, ref _hpHigh2Z1, ref _hpHigh2Z2);
    }

    /// <summary>Clears the filter states so a restart cannot leak a stale transient.</summary>
    public void Reset()
    {
        _lpLowZ1 = _lpLowZ2 = _lpLow2Z1 = _lpLow2Z2 = 0f;
        _hpLowZ1 = _hpLowZ2 = _hpLow2Z1 = _hpLow2Z2 = 0f;
        _lpHighZ1 = _lpHighZ2 = _lpHigh2Z1 = _lpHigh2Z2 = 0f;
        _hpHighZ1 = _hpHighZ2 = _hpHigh2Z1 = _hpHigh2Z2 = 0f;
    }

    /// <summary>One transposed direct-form-II biquad section (same form as Equalizer).</summary>
    private static float Biquad(float x, in Section s, ref float z1, ref float z2)
    {
        float y = s.B0 * x + z1;
        z1 = s.B1 * x - s.A1 * y + z2;
        z2 = s.B2 * x - s.A2 * y;
        return y;
    }
}
