// src/Echo.Core/Audiometry/IEqProfileStore.cs
namespace Echo.Core.Audiometry;

/// <summary>Persistence for the EQ profiles (the Phase 4.3 store, same JSON
/// directory convention as the audiogram stores). Single-active invariant:
/// saving a profile with <see cref="EqProfile.IsActive"/> = true deactivates
/// every other profile, so exactly one profile is active at any time.</summary>
public interface IEqProfileStore
{
    /// <summary>All profiles, autos first, then users by most recently edited.
    /// Missing or corrupt file → empty list (a fresh install seeds itself
    /// through <see cref="EqProfileService"/>).</summary>
    IReadOnlyList<EqProfile> LoadAll();

    /// <summary>Inserts or updates by Id, enforces the single-active invariant
    /// and persists immediately. Raises <see cref="Changed"/> on success.</summary>
    void Save(EqProfile profile);

    void Delete(Guid id);

    /// <summary>Raised after every successful Save/Delete. ViewModels refresh
    /// from it; the pipeline re-applies the active profile on it.</summary>
    event EventHandler? Changed;
}
