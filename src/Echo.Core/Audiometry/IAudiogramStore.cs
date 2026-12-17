// src/Echo.Core/Audiometry/IAudiogramStore.cs
namespace Echo.Core.Audiometry;

/// <summary>
/// Stores the patient audiograms. Patch 36 turns the single graph into a
/// library (one JSON file, many profiles, exactly one Main) — but the
/// single-graph contract of patches 14–35 is unchanged on top: <see cref="Load"/>
/// and <see cref="Save"/> read and write the MAIN profile's rows, so every
/// existing consumer (the prescription, EqProfileService's auto regeneration,
/// the recalibrate button) keeps following "the audiogram" without knowing the
/// library exists.
///
/// The library members are default-implemented as inert (empty list / no-op)
/// so the hand-rolled test fakes that model the single-graph contract only
/// keep compiling untouched; the real store implements them all, and the view
/// models that drive the library are tested against the real store.
///
/// The separate normal-hearing audiogram was removed in Patch 14: dB HL is
/// referenced to audiometric zero, so the patient's thresholds alone carry
/// the full prescription input.
/// </summary>
public interface IAudiogramStore
{
    /// <summary>The MAIN profile's thresholds. Falls back to Seed() when the
    /// library is empty or unreadable — "never measured", 0 dB HL everywhere.</summary>
    Audiogram Load();

    /// <summary>Writes these rows into the MAIN profile (creating it when the
    /// library is empty) and raises <see cref="Changed"/>. The hand-editing
    /// path's write, one accepted stepper tap at a time.</summary>
    void Save(Audiogram audiogram);

    /// <summary>Raised after every successful mutation — rows, library shape,
    /// Main handover — on the caller's thread (the UI thread in the app). The
    /// auto EQ profiles regenerate from it.</summary>
    event EventHandler? Changed;

    // ---- The library (Patch 36) --------------------------------------------

    /// <summary>All profiles, the Main one first, then by most recent edit.
    /// A missing library (or an empty one) yields the seed Main profile, so a
    /// fresh install already has the graph everything else reads.</summary>
    IReadOnlyList<AudiogramProfile> LoadAll() => [];

    /// <summary>Inserts or updates by Id. Saving a profile with IsActive = true
    /// deactivates every other profile (the single-Main invariant) and raises
    /// <see cref="Changed"/> — the hearing test's "save as new" lands here.</summary>
    void SaveProfile(AudiogramProfile profile) { }

    /// <summary>Hands the Main spot to the given profile. A no-op when the id
    /// is unknown or the profile already is Main.</summary>
    void Activate(Guid id) { }

    /// <summary>Removes a profile. Deleting the Main one promotes the most
    /// recently edited remaining profile — the prescription always has a real
    /// graph to read, never a silent fall-back to the seed.</summary>
    void Delete(Guid id) { }
}
