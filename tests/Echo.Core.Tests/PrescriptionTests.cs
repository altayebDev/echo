// tests/Echo.Core.Tests/PrescriptionTests.cs
using System;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Audio.Dsp;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// Phase 4.2 prescription math (Patch 14: the patient audiogram alone). The
/// worked example pins the exact half-gain and Party numbers for a moderate
/// sloping loss; the extremes pin the clamp behaviour so a prescription can
/// always be fed to Equalizer.SetBandGain verbatim. The interpolation cases
/// pin the "0 = never measured" rule that fills the hidden 125 Hz / 3 kHz rows.
/// </summary>
public sealed class PrescriptionTests
{
    // Moderate sloping loss, left ear worse at 250 Hz, right ear worse elsewhere.
    private static readonly int[] PatientLeftDb = { 20, 35, 30, 40, 50, 55, 60, 65, 70 };
    private static readonly int[] PatientRightDb = { 25, 25, 35, 45, 55, 60, 65, 70, 75 };

    // Everyday L: 0.5 × threshold, rounded away from zero at .5:
    // 125: 10, 250: 17.5→18, 500: 15, 1k: 20, 2k: 25, 3k: 27.5→28,
    // 4k: 30, 6k: 32.5→33, 8k: 35.
    private static readonly float[] ExpectedEverydayLeft = { 10, 18, 15, 20, 25, 28, 30, 33, 35 };

    // Everyday R: 12.5→13, 12.5→13, 17.5→18, 22.5→23, 27.5→28, 30, 32.5→33, 35, 37.5→38.
    private static readonly float[] ExpectedEverydayRight = { 13, 13, 18, 23, 28, 30, 33, 35, 38 };

    // Party L: ×0.3 with the −4 dB dip at ≤500 Hz:
    // 125: 6−4=2, 250: 10.5−4=6.5→7, 500: 9−4=5, 1k: 12, 2k: 15, 3k: 16.5→17,
    // 4k: 18, 6k: 19.5→20, 8k: 21.
    private static readonly float[] ExpectedPartyLeft = { 2, 7, 5, 12, 15, 17, 18, 20, 21 };

    // Party R: 7.5−4=3.5→4, 3.5→4, 10.5−4=6.5→7, 13.5→14, 16.5→17, 18, 19.5→20, 21, 22.5→23.
    private static readonly float[] ExpectedPartyRight = { 4, 4, 7, 14, 17, 18, 20, 21, 23 };

    // The 60 dB-flat-loss case: party stays inside the band limits.
    private static readonly float[] ExpectedPartyFlat60 = { 32f, 32f, 32f, 36f, 36f, 36f, 36f, 36f, 36f };

    private static Audiogram Make(int[] leftDb, int[] rightDb) => new(
        DateTimeOffset.UtcNow,
        Audiogram.Frequencies
            .Select((hz, i) => new FrequencyThresholds(hz, leftDb[i], rightDb[i]))
            .ToList());

    private static readonly Audiogram Patient =
        Make(PatientLeftDb, PatientRightDb);

    [Fact]
    public void Everyday_left_matches_the_worked_example()
    {
        float[] gains = Prescription.Everyday(Patient, PrescriptionEar.Left);

        Assert.Equal(ExpectedEverydayLeft, gains);
    }

    [Fact]
    public void Everyday_right_matches_the_worked_example()
    {
        float[] gains = Prescription.Everyday(Patient, PrescriptionEar.Right);

        Assert.Equal(ExpectedEverydayRight, gains);
    }

    [Fact]
    public void Worst_takes_the_more_affected_ear_per_band()
    {
        float[] worst = Prescription.Everyday(Patient, PrescriptionEar.Worst);

        float[] left = Prescription.Everyday(Patient, PrescriptionEar.Left);
        float[] right = Prescription.Everyday(Patient, PrescriptionEar.Right);
        for (int i = 0; i < worst.Length; i++)
        {
            Assert.Equal(MathF.Max(left[i], right[i]), worst[i]);
        }

        // The example exercises both directions: 250 Hz is worse on the left,
        // 8 kHz worse on the right.
        Assert.Equal(ExpectedEverydayLeft[1], worst[1]);
        Assert.Equal(ExpectedEverydayRight[8], worst[8]);
    }

    [Fact]
    public void Party_scales_everyday_and_dips_the_lows()
    {
        Assert.Equal(ExpectedPartyLeft, Prescription.Party(Patient, PrescriptionEar.Left));
        Assert.Equal(ExpectedPartyRight, Prescription.Party(Patient, PrescriptionEar.Right));
    }

    [Fact]
    public void An_all_zero_audiogram_prescribes_an_everyday_flat_line()
    {
        Audiogram seed = Audiogram.Seed();

        float[] everyday = Prescription.Everyday(seed);
        float[] party = Prescription.Party(seed, PrescriptionEar.Left);

        Assert.All(everyday, g => Assert.Equal(0f, g));
        // With no loss the Party recipe is still a mild low trim: the dip is
        // the point of the curve (less bass, less masking in loud scenes).
        Assert.Equal(new[] { -4f, -4f, -4f, 0f, 0f, 0f, 0f, 0f, 0f }, party);
    }

    [Fact]
    public void Unmeasured_rows_are_interpolated_between_their_measured_neighbours()
    {
        // 3 kHz left at 0 between 35 dB (2k) and 50 dB (4k) on the left,
        // 30 dB and 45 dB on the right — the hidden extended-frequency case.
        int[] left = { 20, 25, 30, 35, 35, 0, 50, 55, 60 };
        int[] right = { 20, 25, 30, 35, 30, 0, 45, 55, 60 };
        var patient = Make(left, right);

        // Left 3 kHz fills to 42.5 → 43 dB → +21.5 → +22; right fills to 37.5 → 38 dB → +19.
        float[] everyday = Prescription.Everyday(patient, PrescriptionEar.Worst);

        Assert.Equal(22f, everyday[5]);   // 3 kHz
        Assert.Equal(18f, everyday[4]);   // 2 kHz unchanged
        Assert.Equal(25f, everyday[6]);   // 4 kHz unchanged
    }

    [Fact]
    public void Edge_bands_hold_their_nearest_measured_threshold()
    {
        // 125 Hz never measured: it holds the 250 Hz value instead of dropping
        // to zero gain next to an amplified 250 Hz band.
        int[] left = { 0, 65, 55, 45, 35, 0, 50, 75, 85 };
        int[] right = { 0, 55, 40, 35, 30, 0, 45, 70, 80 };
        var patient = Make(left, right);

        float[] leftGains = Prescription.Everyday(patient, PrescriptionEar.Left);

        Assert.Equal(33f, leftGains[0]);   // 125 Hz = half of 65, same as 250 Hz
        Assert.Equal(33f, leftGains[1]);
    }

    [Fact]
    public void The_patient_audiogram_prescribes_the_expected_curve()
    {
        // A real audiogram entered with the unmeasured 125 Hz / 3 kHz rows left
        // at 0 (moderately-severe sloping loss, worst at 6–8 kHz). The worst
        // ear drives every band: 125 holds 65 dB, 3 kHz interpolates to 43 dB,
        // 8 kHz clamps at the +40 dB band ceiling.
        int[] left = { 0, 65, 55, 45, 35, 0, 50, 75, 85 };
        int[] right = { 0, 55, 40, 35, 30, 0, 45, 70, 80 };
        var patient = Make(left, right);

        float[] worst = Prescription.Everyday(patient);

        Assert.Equal(new[] { 33f, 33f, 28f, 23f, 18f, 22f, 25f, 38f, 40f }, worst);
    }

    [Fact]
    public void Sparse_measured_rows_interpolate_across_the_whole_gap()
    {
        // Only 125 Hz and 8 kHz measured: the seven zeros between them spread
        // linearly from 50 to 90 dB across the band grid. The three loudest
        // interpolated bands (43/45 dB raw) clamp at the +40 dB band ceiling.
        int[] left = { 50, 0, 0, 0, 0, 0, 0, 0, 90 };
        int[] right = { 50, 0, 0, 0, 0, 0, 0, 0, 90 };
        var patient = Make(left, right);

        float[] everyday = Prescription.Everyday(patient, PrescriptionEar.Left);

        Assert.Equal(new[] { 25f, 28f, 30f, 33f, 35f, 38f, 40f, 40f, 40f }, everyday);
    }

    [Fact]
    public void Severe_loss_is_clamped_to_the_equalizer_range()
    {
        int[] max = Enumerable.Repeat(Audiogram.MaxDb, 9).ToArray();
        var patient = Make(max, max);

        float[] everyday = Prescription.Everyday(patient);
        float[] party = Prescription.Party(patient);

        // Raw 60 dB everywhere → clamped to the +40 dB band ceiling.
        Assert.All(everyday, g => Assert.Equal(Equalizer.MaxBandGainDb, g));
        // Party raw: 32 dB at ≤500 Hz, 36 dB above — inside the limits.
        Assert.Equal(ExpectedPartyFlat60, party);
    }

    [Fact]
    public void The_boost_ceiling_caps_boosts_but_never_the_dips()
    {
        // Patch 30: the generated profiles must stay under the measured
        // whistle line. The worked-example worst curve reaches +38 dB; under
        // a 14 dB ceiling every boost lands there, while gains below it —
        // and every negative gain, the corrective dips — pass through.
        float[] gains = Prescription.Everyday(Patient, boostCeilingDb: 14f);

        Assert.Equal(new[] { 13f, 14f, 14f, 14f, 14f, 14f, 14f, 14f, 14f }, gains);

        // Party Left: the −4 dB low-dip bands (2/7/5) and the 12 dB band ride
        // through; only the five boosts above 14 dB land on the ceiling.
        float[] party = Prescription.Party(Patient, PrescriptionEar.Left, 14f);

        Assert.Equal(new[] { 2f, 7f, 5f, 12f, 14f, 14f, 14f, 14f, 14f }, party);
    }

    [Fact]
    public void Better_than_average_thresholds_attenuate_instead_of_amplifying()
    {
        // −10 dB HL (the stepper's floor, better than audiometric zero)
        // prescribes −5 dB: no amplification, a mild attenuation.
        int[] min = Enumerable.Repeat(Audiogram.MinDb, 9).ToArray();
        var patient = Make(min, min);

        float[] everyday = Prescription.Everyday(patient);
        float[] party = Prescription.Party(patient);

        Assert.All(everyday, g => Assert.Equal(-5f, g));
        // Party: −5 × 0.6 − 4 at ≤500 Hz = −7 dB; −3 dB above.
        Assert.Equal(new[] { -7f, -7f, -7f, -3f, -3f, -3f, -3f, -3f, -3f }, party);
    }

    [Fact]
    public void Every_prescribed_gain_is_valid_for_SetBandGain()
    {
        // Sweep a spread of thresholds across all bands and ears: nothing may
        // fall outside the engine's documented clamps.
        foreach (int threshold in new[] { -10, 0, 45, 90, 120 })
        {
            var patient = Make(
                Audiogram.Frequencies.Select(_ => threshold).ToArray(),
                Audiogram.Frequencies.Select(_ => Math.Clamp(threshold + 5, Audiogram.MinDb, Audiogram.MaxDb)).ToArray());

            foreach (PrescriptionEar ear in Enum.GetValues<PrescriptionEar>())
            {
                foreach (float g in Prescription.Everyday(patient, ear)
                             .Concat(Prescription.Party(patient, ear)))
                {
                    Assert.InRange(g, Equalizer.MinBandGainDb, Equalizer.MaxBandGainDb);
                }
            }
        }
    }

    [Fact]
    public void A_missing_frequency_row_is_rejected_with_a_clear_error()
    {
        var broken = new Audiogram(DateTimeOffset.UtcNow,
            Audiogram.Frequencies.Where(hz => hz != 3000)
                .Select(hz => new FrequencyThresholds(hz, 20, 20)).ToList());

        var ex = Assert.Throws<ArgumentException>(() => Prescription.Everyday(broken));
        Assert.Contains("3000", ex.Message);
    }

    [Fact]
    public void Gains_come_back_in_audiogram_frequency_order()
    {
        Assert.Equal(9, Prescription.Everyday(Patient).Length);

        // A flat 20 dB threshold on every band must give the same gain on every
        // band — the array really is aligned with Audiogram.Frequencies.
        int[] left = Audiogram.Frequencies.Select(_ => 20).ToArray();
        int[] right = Audiogram.Frequencies.Select(_ => 20).ToArray();
        var even = Make(left, right);

        float[] gains = Prescription.Everyday(even, PrescriptionEar.Worst);
        Assert.All(gains, g => Assert.Equal(10f, g));
    }
}
