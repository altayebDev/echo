// src/Echo.Core/Audio/Dsp/Equalizer.cs
using Echo.Core.Audiometry;

namespace Echo.Core.Audio.Dsp;

/// <summary>
/// The Phase 4 EQ engine: 9 peaking bands, one per audiogram frequency
/// (125 Hz … 8 kHz — BandFrequencies is cloned from Audiogram.Frequencies so
/// the chart, the table and the EQ stay 1:1; never grow or reorder), running
/// in the float domain as a cascade of transposed direct-form-II biquads.
/// The 125 Hz / 3 kHz bands exist in the model even while hidden in the UI, so
/// the prescription covers the full audiogram either way.
///
/// Threading model mirrors GainStage: gains are written from the UI thread
/// while the echo-process thread is inside Process. A gain change rebuilds an
/// immutable coefficient set and publishes it through one volatile reference
/// write — the audio thread reads the reference once per buffer and therefore
/// never sees a torn half-updated filter, only a one-burst (~10 ms) stale mix,
/// which is inaudible.
/// </summary>
public sealed class Equalizer
{
    /// <summary>Per-band gain bounds in dB. Wide enough for the half-gain
    /// prescription (Phase 4.2) even on severe losses; the Phase 4.4 soft
    /// limiter keeps the amplified output safe.</summary>
    public const float MinBandGainDb = -30f;
    public const float MaxBandGainDb = 40f;

    /// <summary>Default resonance of the peaking bands: bandwidth ≈ f0 / 2,
    /// wide enough to sum smoothly into one correction curve, tight enough to
    /// keep the neighbouring 6 k / 8 k bands distinct.</summary>
    public const double DefaultQ = 2.0;

    /// <summary>Q bounds the engine accepts — wider/narrower than the editor's
    /// 1…4 range is still physically valid, so the engine allows a little more
    /// than the UI exposes.</summary>
    public const double MinQ = 1.0;
    public const double MaxQ = 6.0;

    /// <summary>Frequencies the bands are centred on, copied from
    /// Audiogram.Frequencies at type-initialisation time.</summary>
    public static readonly int[] BandFrequencies = (int[])Audiogram.Frequencies.Clone();

    /// <summary>Number of bands (= Audiogram.Frequencies.Length = 9).</summary>
    public static int BandCount => BandFrequencies.Length;

    /// <summary>Immutable snapshot of the 9 bands' normalised coefficients.
    /// One flat float[] (band × 5: B0, B1, B2, A1, A2) so publishing a change
    /// is a single reference write and processing needs no bounds checks.</summary>
    private sealed class CoeffSet
    {
        public readonly float[] V = new float[BandCount * 5];
    }

    private readonly double _sampleRate;
    private double _q;
    private readonly float[] _bandGainDb;
    private readonly float[] _z1 = new float[BandCount];   // TDF2 state, audio thread only
    private readonly float[] _z2 = new float[BandCount];
    private volatile CoeffSet _coeffSet;

    public Equalizer(int sampleRate, double q = DefaultQ)
    {
        if (sampleRate <= 2 * BandFrequencies[BandCount - 1])
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate,
                $"The top EQ band at {BandFrequencies[BandCount - 1]} Hz needs a sample rate above {2 * BandFrequencies[BandCount - 1]} Hz.");
        _sampleRate = sampleRate;
        _q = q;
        _bandGainDb = new float[BandCount];   // start flat: every band at 0 dB
        _coeffSet = Build(_bandGainDb);
    }

    /// <summary>Currently clamped gain of one band, in dB.</summary>
    public float GetBandGain(int band)
    {
        if ((uint)band >= BandCount)
            throw new ArgumentOutOfRangeException(nameof(band), band, $"Band must be 0…{BandCount - 1}.");
        return _bandGainDb[band];
    }

    /// <summary>The resonance currently applied to every band.</summary>
    public double Q => _q;

    /// <summary>
    /// Sets the peaking-band resonance (clamped to MinQ…MaxQ) and republishes
    /// the coefficient snapshot. Same threading contract as SetBandGain: safe
    /// from the UI thread while the pipeline processes.
    /// </summary>
    public void SetQ(double q)
    {
        _q = Math.Clamp(q, MinQ, MaxQ);
        _coeffSet = Build(_bandGainDb);
    }

    /// <summary>
    /// Sets one band's gain in dB (clamped to MinBandGainDb…MaxBandGainDb) and
    /// republishes the coefficient snapshot. Safe to call from the UI thread
    /// while the pipeline processes.
    /// </summary>
    public void SetBandGain(int band, float gainDb)
    {
        if ((uint)band >= BandCount)
            throw new ArgumentOutOfRangeException(nameof(band), band, $"Band must be 0…{BandCount - 1}.");
        _bandGainDb[band] = Math.Clamp(gainDb, MinBandGainDb, MaxBandGainDb);
        _coeffSet = Build(_bandGainDb);
    }

    /// <summary>Processes one sample through the 9-band cascade.</summary>
    public float ProcessSample(float x)
    {
        CoeffSet c = _coeffSet;
        return ProcessSample(x, c);
    }

    /// <summary>Processes a buffer in place, under one coefficient snapshot.</summary>
    public void Process(float[] samples)
    {
        CoeffSet c = _coeffSet;
        for (int i = 0; i < samples.Length; i++)
            samples[i] = ProcessSample(samples[i], c);
    }

    /// <summary>Clears the filter states (e.g. when the engine restarts) so a
    /// stale transient from the previous run cannot leak into fresh audio.</summary>
    public void Reset()
    {
        Array.Clear(_z1);
        Array.Clear(_z2);
    }

    private float ProcessSample(float x, CoeffSet c)
    {
        float[] v = c.V;
        for (int b = 0; b < BandCount; b++)
        {
            int k = b * 5;
            float y = v[k] * x + _z1[b];
            _z1[b] = v[k + 1] * x - v[k + 3] * y + _z2[b];
            _z2[b] = v[k + 2] * x - v[k + 4] * y;
            x = y;
        }
        return x;
    }

    private CoeffSet Build(float[] gains)
    {
        var set = new CoeffSet();
        float[] v = set.V;
        for (int b = 0; b < BandCount; b++)
        {
            BiquadCoefficients k = BiquadCoefficients.Peaking(_sampleRate, BandFrequencies[b], gains[b], _q);
            int i = b * 5;
            v[i] = (float)k.B0;
            v[i + 1] = (float)k.B1;
            v[i + 2] = (float)k.B2;
            v[i + 3] = (float)k.A1;
            v[i + 4] = (float)k.A2;
        }
        return set;
    }
}
