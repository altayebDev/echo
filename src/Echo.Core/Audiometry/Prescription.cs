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
/// Phase 4.2: turns two audiograms (the patient's and the normal-hearing
/// reference) into the per-band gains the 9-band Equalizer applies, in
/// Audiogram.Frequencies order.
///
/// The core rule is the half-gain prescription (Byrne): at each frequency the
/// loss is Patient − Normal, and roughly half of it is given back as
/// amplification. Half, not all, because of recruitment — the damaged ear
/// compresses loudness, so loud sounds are already perceived nearly as loudly
/// as a normal ear hears them; full gain would hurt. Using the difference
/// between two curves measured the same way on the same device also cancels
/// the phone's unknown absolute calibration.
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
/// </summary>
public static class Prescription
{
    /// <summary>Fraction of the measured loss given back as Everyday gain.</summary>
    public const double EverydayScale = 0.5;

    /// <summary>Party gain = Everyday gain × this factor (before the low dip).</summary>
    public const double PartyScaleOfEveryday = 0.6;

    /// <summary>Extra low-frequency cut applied to the Party curve.</summary>
    public const double PartyLowDipDb = 4;

    /// <summary>Highest frequency the Party low dip applies to.</summary>
    public const int PartyLowDipMaxHz = 500;

    /// <summary>Everyday (half-gain) band gains in dB, one per audiogram frequency.</summary>
    public static float[] Everyday(Audiogram patient, Audiogram normal, PrescriptionEar ear = PrescriptionEar.Worst) =>
        Curve(patient, normal, ear, party: false);

    /// <summary>Party band gains in dB (scaled Everyday + low dip), one per audiogram frequency.</summary>
    public static float[] Party(Audiogram patient, Audiogram normal, PrescriptionEar ear = PrescriptionEar.Worst) =>
        Curve(patient, normal, ear, party: true);

    private static float[] Curve(Audiogram patient, Audiogram normal, PrescriptionEar ear, bool party)
    {
        float[] left = BandGains(patient, normal, r => r.LeftDb, party);
        float[] right = BandGains(patient, normal, r => r.RightDb, party);

        return ear switch
        {
            PrescriptionEar.Left => left,
            PrescriptionEar.Right => right,
            _ => ElementwiseMax(left, right),   // Worst: never under-amplify a band
        };
    }

    private static float[] BandGains(Audiogram patient, Audiogram normal, Func<FrequencyThresholds, int> earDb, bool party)
    {
        Dictionary<int, FrequencyThresholds> patientByHz = ByHz(patient);
        Dictionary<int, FrequencyThresholds> normalByHz = ByHz(normal);

        var gains = new float[Audiogram.Frequencies.Length];
        for (int i = 0; i < Audiogram.Frequencies.Length; i++)
        {
            int hz = Audiogram.Frequencies[i];
            double loss = earDb(patientByHz[hz]) - earDb(normalByHz[hz]);

            double gain = EverydayScale * loss;
            if (party)
            {
                gain = gain * PartyScaleOfEveryday
                     - (hz <= PartyLowDipMaxHz ? PartyLowDipDb : 0);
            }

            gains[i] = Math.Clamp((float)Math.Round(gain, MidpointRounding.AwayFromZero),
                Equalizer.MinBandGainDb, Equalizer.MaxBandGainDb);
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
