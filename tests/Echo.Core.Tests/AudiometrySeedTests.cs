// tests/Echo.Core.Tests/AudiometrySeedTests.cs
using System.Linq;
using Echo.Core.Audiometry;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// The seeds the rest of the app silently relies on. The normal-hearing
/// reference is audiometric zero — 0 dB HL at every band, because dB HL is
/// already referenced to average normal hearing (the −10…+15 dB HL band is
/// the tolerance around that zero line, not the reference itself). The
/// patient seed starts on the same zero line so a fresh install prescribes
/// 0 dB per band until the user measures.
/// </summary>
public sealed class AudiometrySeedTests
{
    [Fact]
    public void Normal_seed_is_audiometric_zero_on_every_band()
    {
        Audiogram normal = Audiogram.Seed(AudiogramKind.Normal);

        Assert.All(normal.Rows, r =>
        {
            Assert.Equal(0, r.LeftDb);
            Assert.Equal(0, r.RightDb);
        });
    }

    [Fact]
    public void Normal_seed_covers_all_nine_frequencies_in_order()
    {
        Audiogram normal = Audiogram.Seed(AudiogramKind.Normal);

        Assert.Equal(Audiogram.Frequencies, normal.Rows.Select(r => r.Hz).ToArray());
    }

    [Fact]
    public void Patient_seed_matches_the_normal_seed_so_a_fresh_install_prescribes_zero()
    {
        Assert.Equal(Audiogram.Seed(AudiogramKind.Normal).Rows, Audiogram.Seed(AudiogramKind.Patient).Rows);
    }

    [Fact]
    public void Fresh_install_prescribes_an_everyday_flat_line()
    {
        Audiogram patient = Audiogram.Seed(AudiogramKind.Patient);
        Audiogram normal = Audiogram.Seed(AudiogramKind.Normal);

        float[] everyday = Prescription.Everyday(patient, normal);
        float[] party = Prescription.Party(patient, normal);

        Assert.All(everyday, g => Assert.Equal(0f, g));
        // The Party curve keeps its intentional low dip even with no loss.
        Assert.Equal(new[] { -4f, -4f, -4f, 0f, 0f, 0f, 0f, 0f, 0f }, party);
    }
}
