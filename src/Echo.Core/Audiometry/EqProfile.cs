// src/Echo.Core/Audiometry/EqProfile.cs
using Echo.Core.Audio.Dsp;

namespace Echo.Core.Audiometry;

/// <summary>Where a profile came from. Auto profiles are generated from the
/// audiograms by <see cref="Prescription"/> and regenerate on their own; user
/// profiles are created and edited by hand.</summary>
public enum EqProfileSource { Auto, User }

/// <summary>
/// One EQ profile: a name, the peaking-band resonance (Q) shared by every
/// band, and the two 9-band gain curves in dB — one per ear, indexed in
/// <see cref="Audiogram.Frequencies"/> order (125 … 8k).
///
/// The live pipeline is mono, so what actually reaches the headphones is
/// <see cref="WorstBandGainDb"/>: per band, the louder of the two ears — the
/// same never-under-amplify rule the prescription uses. Both curves are still
/// stored and edited separately, because they are what the user sees and
/// tunes on the Left / Right editor sub-pages (and a future stereo pipeline
/// consumes them as-is).
///
/// Only one profile app-wide has <see cref="IsActive"/>; the store enforces
/// that invariant on every save.
/// </summary>
public sealed class EqProfile
{
    public const int BandCount = 9;   // = Audiogram.Frequencies.Length

    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "";

    public bool IsActive { get; set; }

    /// <summary>Peaking-band resonance shared by all bands (1 = widest,
    /// 4 = narrowest; the editor exposes it as a wide↔narrow bandwidth).</summary>
    public double Q { get; set; } = Equalizer.DefaultQ;

    /// <summary>Left-ear band gains in dB, one entry per audiogram frequency.</summary>
    public int[] LeftBandGainDb { get; set; } = ZeroGains();

    /// <summary>Right-ear band gains in dB, one entry per audiogram frequency.</summary>
    public int[] RightBandGainDb { get; set; } = ZeroGains();

    public EqProfileSource Source { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public bool IsAuto => Source == EqProfileSource.Auto;

    /// <summary>The mono pipeline curve: per band the louder ear, clamped to
    /// the engine limits — safe to feed Equalizer.SetBandGain verbatim.</summary>
    public float[] WorstBandGainDb()
    {
        var worst = new float[BandCount];
        for (int i = 0; i < BandCount; i++)
        {
            int loudest = Math.Max(LeftBandGainDb[i], RightBandGainDb[i]);
            worst[i] = Math.Clamp(loudest, Equalizer.MinBandGainDb, Equalizer.MaxBandGainDb);
        }

        return worst;
    }

    /// <summary>A full deep copy with a fresh identity: same numbers, different
    /// profile (the basis of Duplicate and save-as-new-copy).</summary>
    public EqProfile DeepCopy(string? newName = null) => new()
    {
        Name = newName ?? $"{Name} copy",
        IsActive = false,                       // a copy never steals the active spot
        Q = Q,
        LeftBandGainDb = (int[])LeftBandGainDb.Clone(),
        RightBandGainDb = (int[])RightBandGainDb.Clone(),
        Source = EqProfileSource.User,          // copies of autos are user profiles
        CreatedAtUtc = DateTimeOffset.UtcNow,
        UpdatedAtUtc = DateTimeOffset.UtcNow,
    };

    /// <summary>Copies the audible content (gains, Q) from another profile —
    /// used when regenerating an auto in place so its identity and active
    /// state survive.</summary>
    public void OverwriteContentFrom(EqProfile other)
    {
        Q = other.Q;
        LeftBandGainDb = other.LeftBandGainDb;
        RightBandGainDb = other.RightBandGainDb;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public static int[] ZeroGains() => new int[BandCount];
}
