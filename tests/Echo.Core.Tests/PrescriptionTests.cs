// tests/Echo.Core.Tests/PrescriptionTests.cs
using System;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Audio.Dsp;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// Phase 4.2 prescription math. The worked example pins the exact half-gain
/// and Party numbers for a moderate sloping loss; the extremes pin the clamp
/// behaviour so a prescription can always be fed to Equalizer.SetBandGain
/// verbatim.
/// </summary>
public sealed class PrescriptionTests
{
    // Moderate sloping loss, left ear worse at 250 Hz, right ear worse elsewhere.
    private static readonly int[] PatientLeftDb = { 20, 35, 30, 40, 50, 55, 60, 65, 70 };
    private static readonly int[] PatientRightDb = { 25, 25, 35, 45, 55, 60, 65, 70, 75 };
    private static readonly int[] NormalDb = { 15, 10, 10, 15, 10, 15, 15, 20, 25 };

    // Everyday L: 0.5 × loss, rounded away from zero at .5:
    // 125: 2.5→3, 250: 12.5→13, 500: 10, 1k: 12.5→13, 2k: 20, 3k: 20,
    // 4k: 22.5→23, 6k: 22.5→23, 8k: 22.5→23.
    private static readonly float[] ExpectedEverydayLeft = { 3, 13, 10, 13, 20, 20, 23, 23, 23 };

    // Everyday R: 125: 5, 250: 7.5→8, 500: 12.5→13, 1k: 15, 2k: 22.5→23,
    // 3k: 22.5→23, 4k: 25, 6k: 25, 8k: 25.
    private static readonly float[] ExpectedEverydayRight = { 5, 8, 13, 15, 23, 23, 25, 25, 25 };

    // Party L: Everyday×0.6 − 4 at ≤500 Hz: −2.5→−3, 3.5→4, 2, 7.5→8, 12, 12,
    // 13.5→14, 13.5→14, 13.5→14.
    private static readonly float[] ExpectedPartyLeft = { -3, 4, 2, 8, 12, 12, 14, 14, 14 };

    // Party R: −1, 0.5→1, 3.5→4, 9, 13.5→14, 13.5→14, 15, 15, 15.
    private static readonly float[] ExpectedPartyRight = { -1, 1, 4, 9, 14, 14, 15, 15, 15 };

    // The 60 dB-flat-loss case: party stays inside the band limits.
    private static readonly float[] ExpectedPartyFlat60 = { 32f, 32f, 32f, 36f, 36f, 36f, 36f, 36f, 36f };

    private static Audiogram Make(AudiogramKind kind, int[] leftDb, int[] rightDb) => new(
        kind, DateTimeOffset.UtcNow,
        Audiogram.Frequencies
            .Select((hz, i) => new FrequencyThresholds(hz, leftDb[i], rightDb[i]))
            .ToList());

    private static readonly Audiogram Patient =
        Make(AudiogramKind.Patient, PatientLeftDb, PatientRightDb);
    private static readonly Audiogram Normal =
        Make(AudiogramKind.Normal, NormalDb, NormalDb);

    [Fact]
    public void Everyday_left_matches_the_worked_example()
    {
        float[] gains = Prescription.Everyday(Patient, Normal, PrescriptionEar.Left);

        Assert.Equal(ExpectedEverydayLeft, gains);
    }

    [Fact]
    public void Everyday_right_matches_the_worked_example()
    {
        float[] gains = Prescription.Everyday(Patient, Normal, PrescriptionEar.Right);

        Assert.Equal(ExpectedEverydayRight, gains);
    }

    [Fact]
    public void Worst_takes_the_more_affected_ear_per_band()
    {
        float[] worst = Prescription.Everyday(Patient, Normal, PrescriptionEar.Worst);

        float[] left = Prescription.Everyday(Patient, Normal, PrescriptionEar.Left);
        float[] right = Prescription.Everyday(Patient, Normal, PrescriptionEar.Right);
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
        Assert.Equal(ExpectedPartyLeft, Prescription.Party(Patient, Normal, PrescriptionEar.Left));
        Assert.Equal(ExpectedPartyRight, Prescription.Party(Patient, Normal, PrescriptionEar.Right));
    }

    [Fact]
    public void Identical_audiograms_prescribe_an_everyday_flat_line()
    {
        Audiogram seed = Audiogram.Seed(AudiogramKind.Patient);

        float[] everyday = Prescription.Everyday(seed, seed);
        float[] party = Prescription.Party(seed, seed, PrescriptionEar.Left);

        Assert.All(everyday, g => Assert.Equal(0f, g));
        // With no loss the Party recipe is still a mild low trim: the dip is
        // the point of the curve (less bass, less masking in loud scenes).
        Assert.Equal(new[] { -4f, -4f, -4f, 0f, 0f, 0f, 0f, 0f, 0f }, party);
    }

    [Fact]
    public void Severe_loss_is_clamped_to_the_equalizer_range()
    {
        int[] max = Enumerable.Repeat(Audiogram.MaxDb, 9).ToArray();
        int[] min = Enumerable.Repeat(0, 9).ToArray();
        var patient = Make(AudiogramKind.Patient, max, max);
        var normal = Make(AudiogramKind.Normal, min, min);

        float[] everyday = Prescription.Everyday(patient, normal);
        float[] party = Prescription.Party(patient, normal);

        // Raw 60 dB everywhere → clamped to the +40 dB band ceiling.
        Assert.All(everyday, g => Assert.Equal(Equalizer.MaxBandGainDb, g));
        // Party raw: 32 dB at ≤500 Hz, 36 dB above — inside the limits.
        Assert.Equal(ExpectedPartyFlat60, party);
    }

    [Fact]
    public void Better_than_normal_loss_is_clamped_to_the_floor()
    {
        int[] max = Enumerable.Repeat(Audiogram.MaxDb, 9).ToArray();
        int[] min = Enumerable.Repeat(0, 9).ToArray();
        var patient = Make(AudiogramKind.Patient, min, min);
        var normal = Make(AudiogramKind.Normal, max, max);

        float[] everyday = Prescription.Everyday(patient, normal);
        float[] party = Prescription.Party(patient, normal);

        // Raw −60 dB (and −40 dB after the Party recipe) → floored at −30 dB.
        Assert.All(everyday, g => Assert.Equal(Equalizer.MinBandGainDb, g));
        Assert.All(party, g => Assert.Equal(Equalizer.MinBandGainDb, g));
    }

    [Fact]
    public void Every_prescribed_gain_is_valid_for_SetBandGain()
    {
        // Sweep a spread of losses across all bands and ears: nothing may fall
        // outside the engine's documented clamps.
        foreach (int loss in new[] { 0, 5, 45, 90, 130, -20 })
        {
            var patient = Make(AudiogramKind.Patient,
                Audiogram.Frequencies.Select(hz => Math.Clamp(NormalDb[Array.IndexOf(Audiogram.Frequencies, hz)] + loss, Audiogram.MinDb, Audiogram.MaxDb)).ToArray(),
                Audiogram.Frequencies.Select(hz => Math.Clamp(NormalDb[Array.IndexOf(Audiogram.Frequencies, hz)] + loss + 5, Audiogram.MinDb, Audiogram.MaxDb)).ToArray());

            foreach (PrescriptionEar ear in Enum.GetValues<PrescriptionEar>())
            {
                foreach (float g in Prescription.Everyday(patient, Normal, ear)
                             .Concat(Prescription.Party(patient, Normal, ear)))
                {
                    Assert.InRange(g, Equalizer.MinBandGainDb, Equalizer.MaxBandGainDb);
                }
            }
        }
    }

    [Fact]
    public void A_missing_frequency_row_is_rejected_with_a_clear_error()
    {
        var broken = new Audiogram(AudiogramKind.Patient, DateTimeOffset.UtcNow,
            Audiogram.Frequencies.Where(hz => hz != 3000)
                .Select((hz, i) => new FrequencyThresholds(hz, 20, 20)).ToList());

        var ex = Assert.Throws<ArgumentException>(() => Prescription.Everyday(broken, Normal));
        Assert.Contains("3000", ex.Message);
    }

    [Fact]
    public void Gains_come_back_in_audiogram_frequency_order()
    {
        Assert.Equal(9, Prescription.Everyday(Patient, Normal).Length);

        // A flat +20 dB loss on every band must give the same gain on every
        // band — the array really is aligned with Audiogram.Frequencies.
        int[] left = Audiogram.Frequencies.Select(hz => NormalDb[Array.IndexOf(Audiogram.Frequencies, hz)] + 20).ToArray();
        int[] right = Audiogram.Frequencies.Select(hz => NormalDb[Array.IndexOf(Audiogram.Frequencies, hz)] + 20).ToArray();
        var even = Make(AudiogramKind.Patient, left, right);

        float[] gains = Prescription.Everyday(even, Normal, PrescriptionEar.Worst);
        Assert.All(gains, g => Assert.Equal(10f, g));
    }
}
