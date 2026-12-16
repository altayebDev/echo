// src/Echo.Core/Audiometry/Prescription.cs
using System;
using System.Collections.Generic;
using System.Linq;
using Echo.Core.Audio.Dsp;

namespace Echo.Core.Audiometry;

/// <summary>Which ear's thresholds a prescription curve is computed from.
/// <see cref="Worst"/> takes, per band, the more affected ear — the safe
/// default for the mono output pipeline: no band is ever under-amplified.</summary>
public enum PrescriptionEar { Left, Right, Worst }

/// <summary>
/// Phase 4.2, reworked in Patch 14: turns the patient audiogram alone into the
/// per-band gains the 9-band Equalizer applies, in Audiogram.Frequencies order.
///
/// dB HL needs no reference curve of its own: 0 dB HL IS audiometric zero, the
/// average normal-hearing threshold every measurement is already referenced to
/// (the −10…25 dB HL band is the normal-hearing range around that zero line).
/// The loss at a band is therefore simply the measured threshold, and the
/// separate normal-hearing audiogram the earlier phases carried went away with
/// it. The core rule is still the half-gain prescription (Byrne): roughly half
/// of each threshold is given back as amplification. Half, not all, because of
/// recruitment — the damaged ear compresses loudness, so loud sounds are
/// already perceived nearly as loudly as a normal ear hears them; full gain
/// would hurt.
///
/// Rows left at 0 dB HL count as "never measured" — that is the seed value, and
/// the hidden 125 Hz / 3 kHz rows ship as it. A zero row is filled from the
/// nearest measured neighbours (linear across the band grid; an edge band holds
/// its nearest measured threshold), so an audiogram like 35 dB at 2 kHz and
/// 50 dB at 4 kHz prescribes a real curve at 3 kHz instead of a hole. An
/// audiogram with no measured row at all stays all-zero: a fresh install
/// prescribes silence until the user measures.
///
/// Two curves come out, as arrays ready for Equalizer.SetBandGain:
///   Everyday — the half-gain prescription for conversational scenes.
///   Party    — Everyday scaled to 60% (a loud scene needs less boost to
///              reach the same audibility) with an extra −4 dB dip at
///              125–500 Hz, where bass and crowd rumble mask speech.
///
/// Gains are rounded to whole dB (midpoint away from zero, e.g. 22.5 → 23)
/// and clamped to the Equalizer band limits, so any value can be handed to
/// Equalizer.SetBandGain verbatim.
///
/// Patch 30 adds a boost ceiling the caller passes in (the settings'
/// MaxEqBoostDb): the device report round measured where the whistle starts —
/// at 1500 % master volume a boost of about a third of the scale stayed clean
/// while the full scale howled — and the generated profiles must stay under
/// that line. The ceiling caps only boosts; negative gains (the corrective
/// dips) pass through untouched, and the equalizer's own band limits stay the
/// outer bound.
/// </summary>
public static class Prescription
{
    /// <summary>Fraction of the measured threshold given back as Everyday gain.</summary>
    public const double EverydayScale = 0.5;

    /// <summary>Party gain = Everyday gain × this factor (before the low dip).</summary>
    public const double PartyScaleOfEveryday = 0.6;

    /// <summary>Extra low-frequency cut applied to the Party curve.</summary>
    public const int PartyLowDipDb = 4;

    /// <summary>Highest frequency the Party low dip applies to.</summary>
    public const int PartyLowDipMaxHz = 500;

    /// <summary>Everyday (half-gain) band gains in dB, one per audiogram frequency.
    /// <paramref name="boostCeilingDb"/> caps how far any band may be boosted above
    /// flat — the settings' EQ boost ceiling at generation time (Patch 30); dips
    /// pass through, and the equalizer's own band limits stay the outer bound.</summary>
    public static float[] Everyday(Audiogram patient, PrescriptionEar ear = PrescriptionEar.Worst,
        float boostCeilingDb = Equalizer.MaxBandGainDb) =>
        Curve(patient, ear, party: false, boostCeilingDb);

    /// <summary>Party band gains in dB (scaled Everyday + low dip), one per audiogram frequency.
    /// The same <paramref name="boostCeilingDb"/> applies after the scaling and dip.</summary>
    public static float[] Party(Audiogram patient, PrescriptionEar ear = PrescriptionEar.Worst,
        float boostCeilingDb = Equalizer.MaxBandGainDb) =>
        Curve(patient, ear, party: true, boostCeilingDb);

    private static float[] Curve(Audiogram patient, PrescriptionEar ear, bool party, float boostCeilingDb)
    {
        int[] left = EffectiveThresholds(patient, r => r.LeftDb);
        int[] right = EffectiveThresholds(patient, r => r.RightDb);

        return ear switch
        {
            PrescriptionEar.Left => BandGains(left, party, boostCeilingDb),
            PrescriptionEar.Right => BandGains(right, party, boostCeilingDb),
            _ => ElementwiseMax(BandGains(left, party, boostCeilingDb), BandGains(right, party, boostCeilingDb)),
            // Worst: never under-amplify a band. Rounding, clamping and capping
            // are all monotonic, so max-after-cap equals cap-after-max.
        };
    }

    /// <summary>Per-ear thresholds with the "never measured" (0) rows filled in.
    /// Interpolation runs per ear — each ear's curve is one physiological curve —
    /// and the Worst-ear maximum happens afterwards.</summary>
    private static int[] EffectiveThresholds(Audiogram patient, Func<FrequencyThresholds, int> earDb)
    {
        Dictionary<int, FrequencyThresholds> byHz = ByHz(patient);
        int[] raw = Audiogram.Frequencies.Select(hz => earDb(byHz[hz])).ToArray();

        if (raw.All(v => v == 0))
        {
            return raw;   // nothing measured anywhere — keep the all-zero curve
        }

        var effective = new int[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] != 0)
            {
                effective[i] = raw[i];
                continue;
            }

            int below = LastMeasuredBefore(raw, i);
            int above = FirstMeasuredAfter(raw, i);
            effective[i] = (below, above) switch
            {
                (-1, -1) => 0,                                          // isolated zero between no anchors
                (-1, _) => raw[above],                                  // leading band: hold the nearest measured
                (_, -1) => raw[below],                                  // trailing band: hold the nearest measured
                _ => (int)Math.Round(raw[below] + (raw[above] - raw[below]) * (i - below) / (double)(above - below),
                                     MidpointRounding.AwayFromZero),    // linear between the anchors
            };
        }

        return effective;
    }

    private static int LastMeasuredBefore(int[] values, int index)
    {
        for (int i = index - 1; i >= 0; i--)
        {
            if (values[i] != 0) return i;
        }

        return -1;
    }

    private static int FirstMeasuredAfter(int[] values, int index)
    {
        for (int i = index + 1; i < values.Length; i++)
        {
            if (values[i] != 0) return i;
        }

        return -1;
    }

    /// <summary>Half-gain from the (already interpolated) thresholds, with the
    /// Party scaling and low dip when asked. Rounded, clamped to the equalizer's
    /// range, then capped at the boost ceiling — positive gains only: a ceiling
    /// limits how loud the curve may ask, never how corrective its dips are.
    /// A ceiling of 0 flattens every boost (0…40 dB is the settings' range).</summary>
    private static float[] BandGains(int[] thresholds, bool party, float boostCeilingDb)
    {
        float boostCap = Math.Min(boostCeilingDb, Equalizer.MaxBandGainDb);
        var gains = new float[Audiogram.Frequencies.Length];
        for (int i = 0; i < thresholds.Length; i++)
        {
            double gain = EverydayScale * thresholds[i];
            if (party)
            {
                int hz = Audiogram.Frequencies[i];
                gain = gain * PartyScaleOfEveryday
                     - (hz <= PartyLowDipMaxHz ? PartyLowDipDb : 0);
            }

            float clamped = Math.Clamp((float)Math.Round(gain, MidpointRounding.AwayFromZero),
                Equalizer.MinBandGainDb, Equalizer.MaxBandGainDb);
            gains[i] = clamped > boostCap ? boostCap : clamped;
        }

        return gains;
    }

    private static Dictionary<int, FrequencyThresholds> ByHz(Audiogram audiogram)
    {
        Dictionary<int, FrequencyThresholds> byHz = audiogram.Rows.ToDictionary(r => r.Hz);
        foreach (int hz in Audiogram.Frequencies)
        {
            if (!byHz.ContainsKey(hz))
            {
                throw new ArgumentException(
                    $"The audiogram is missing a row for {hz} Hz. Load audiograms through IAudiogramStore, which normalises rows.", nameof(audiogram));
            }
        }

        return byHz;
    }

    private static float[] ElementwiseMax(float[] a, float[] b)
    {
        var result = new float[a.Length];
        for (int i = 0; i < a.Length; i++)
        {
            result[i] = MathF.Max(a[i], b[i]);
        }

        return result;
    }
}
