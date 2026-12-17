// src/Echo.Core/Audiometry/AudiogramProfile.cs
using System.Linq;

namespace Echo.Core.Audiometry;

/// <summary>
/// One stored audiogram (Patch 36): the graph-level identity the EQ profiles
/// always had — a name, its threshold rows, and the Main marker. Exactly one
/// profile app-wide carries <see cref="IsActive"/> (the store enforces that
/// invariant on every save); that Main graph is what <c>IAudiogramStore.Load()</c>
/// returns, what "Recalibrate from audiogram" reads, and what the prescription
/// therefore consumes. A finished hearing test saves as a NEW profile and takes
/// the Main spot, so the previous graph survives untouched for comparison.
///
/// Rows follow the same convention as every audiogram since Patch 14: a band
/// left at 0 counts as "never measured" (the prescription fills it from its
/// measured neighbours), and the seed graph — 0 dB HL everywhere — is simply
/// the honest "nothing measured yet" profile.
/// </summary>
public sealed class AudiogramProfile
{
    /// <summary>The name the fresh-install seed profile and the legacy
    /// patient.json import both carry — the graph everything followed before
    /// the library existed.</summary>
    public const string MainName = "Main";

    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = MainName;

    /// <summary>The Main flag: exactly one profile in the library has it true;
    /// saving another one with it true demotes every other.</summary>
    public bool IsActive { get; set; }

    /// <summary>The thresholds, one row per <see cref="Audiogram.Frequencies"/>
    /// entry, in that fixed order.</summary>
    public IReadOnlyList<FrequencyThresholds> Rows { get; set; } = Audiogram.Seed().Rows;

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>How many bands carry a measured (non-zero) threshold — the
    /// list's subtitle counts them, so a fresh profile honestly reads "0 of 9".</summary>
    public int MeasuredBandCount => Rows.Count(r => r.LeftDb != 0 || r.RightDb != 0);

    /// <summary>Whether any band carries a measured threshold at all.</summary>
    public bool HasMeasurements => MeasuredBandCount > 0;

    /// <summary>A full deep copy with a fresh identity: same rows, different
    /// profile (the basis of Duplicate). A copy never steals the Main spot.</summary>
    public AudiogramProfile DeepCopy(string? newName = null) => new()
    {
        Name = newName ?? $"{Name} copy",
        IsActive = false,
        Rows = Rows.ToList(),
        CreatedAtUtc = DateTimeOffset.UtcNow,
        UpdatedAtUtc = DateTimeOffset.UtcNow,
    };
}
