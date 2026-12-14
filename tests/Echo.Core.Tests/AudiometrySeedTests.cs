// tests/Echo.Core.Tests/AudiometrySeedTests.cs
using System.Linq;
using Echo.Core.Audiometry;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// The seed the rest of the app silently relies on. The seed curve is
/// audiometric zero — 0 dB HL at every band — and plays two roles: dB HL is
/// referenced to average normal hearing, so zero IS the normal-hearing line,
/// and a fresh install has measured nothing yet. The prescription reads a 0
/// row as "never measured" (Patch 14), so the seed curve prescribes exactly
/// 0 dB on every band until the user measures.
/// </summary>
public sealed class AudiometrySeedTests
{
    [Fact]
    public void Seed_is_audiometric_zero_on_every_band()
    {
        Audiogram seed = Audiogram.Seed();

        Assert.All(seed.Rows, r =>
        {
            Assert.Equal(0, r.LeftDb);
            Assert.Equal(0, r.RightDb);
        });
    }

    [Fact]
    public void Seed_covers_all_nine_frequencies_in_order()
    {
        Audiogram seed = Audiogram.Seed();

        Assert.Equal(Audiogram.Frequencies, seed.Rows.Select(r => r.Hz).ToArray());
    }

    [Fact]
    public void Fresh_install_prescribes_an_everyday_flat_line()
    {
        Audiogram patient = Audiogram.Seed();

        float[] everyday = Prescription.Everyday(patient);
        float[] party = Prescription.Party(patient);

        Assert.All(everyday, g => Assert.Equal(0f, g));
        // The Party curve keeps its intentional low dip even with no loss.
        Assert.Equal(new[] { -4f, -4f, -4f, 0f, 0f, 0f, 0f, 0f, 0f }, party);
    }
}
