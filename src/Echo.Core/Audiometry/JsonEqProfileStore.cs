// src/Echo.Core/Audiometry/JsonEqProfileStore.cs
using System.IO;
using System.Text.Json;

namespace Echo.Core.Audiometry;

/// <summary>JSON-file backed IEqProfileStore: one file next to the audiogram
/// stores (same directory convention). A corrupt or missing file means "no
/// profiles yet" — the app then seeds its auto profiles on start instead of
/// crashing; a save always rewrites the whole file atomically enough for the
/// app's write volume (small document, UI-thread-only writers).</summary>
public sealed class JsonEqProfileStore : IEqProfileStore
{
    private sealed record ProfileDto(
        Guid Id, string Name, bool IsActive, double Q,
        int[] Left, int[] Right, string Source,
        DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
    private sealed record FileDto(List<ProfileDto> Profiles);

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _path;

    public JsonEqProfileStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "eq-profiles.json");
    }

    /// <summary>Raised after every successful Save/Delete (on the caller's
    /// thread — the UI thread for every writer in the app).</summary>
    public event EventHandler? Changed;

    public IReadOnlyList<EqProfile> LoadAll()
    {
        try
        {
            var dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(_path));
            if (dto?.Profiles is null) return [];

            return dto.Profiles.Select(FromDto)
                .OrderByDescending(p => p.IsAuto)          // autos first
                // Autos keep creation order (Everyday, then Party) regardless of
                // when they were last regenerated; users sort most-recent-edit
                // first so the profile they just tuned is on top.
                .ThenBy(p => p.IsAuto ? p.CreatedAtUtc : DateTimeOffset.MaxValue)
                .ThenByDescending(p => p.UpdatedAtUtc)
                .ToList();
        }
        catch { return []; }   // a corrupt file must never block the app
    }

    public void Save(EqProfile profile)
    {
        List<EqProfile> profiles = LoadAll().Where(p => p.Id != profile.Id).ToList();

        if (profile.IsActive)
        {
            foreach (EqProfile other in profiles.Where(p => p.IsActive))
            {
                other.IsActive = false;   // single-active invariant
            }
        }

        profiles.Add(profile);
        Write(profiles);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Delete(Guid id)
    {
        IReadOnlyList<EqProfile> all = LoadAll();
        List<EqProfile> remaining = all.Where(p => p.Id != id).ToList();
        if (remaining.Count == all.Count) return;   // nothing to delete

        // If the deleted profile was active, activate nothing — silence is the
        // honest state; EqProfileService flattens the engine until the user picks.
        Write(remaining);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Write(List<EqProfile> profiles)
    {
        var dto = new FileDto(profiles.Select(ToDto).ToList());
        File.WriteAllText(_path, JsonSerializer.Serialize(dto, Options));
    }

    private static ProfileDto ToDto(EqProfile p) => new(
        p.Id, p.Name, p.IsActive, p.Q,
        p.LeftBandGainDb, p.RightBandGainDb,
        p.Source.ToString(), p.CreatedAtUtc, p.UpdatedAtUtc);

    private static EqProfile FromDto(ProfileDto dto)
    {
        int[] left = dto.Left is { Length: EqProfile.BandCount } ? dto.Left : EqProfile.ZeroGains();
        int[] right = dto.Right is { Length: EqProfile.BandCount } ? dto.Right : EqProfile.ZeroGains();

        return new EqProfile
        {
            Id = dto.Id,
            Name = dto.Name,
            IsActive = dto.IsActive,
            Q = dto.Q,
            LeftBandGainDb = left,
            RightBandGainDb = right,
            Source = Enum.TryParse<EqProfileSource>(dto.Source, out var source) ? source : EqProfileSource.User,
            CreatedAtUtc = dto.CreatedAt,
            UpdatedAtUtc = dto.UpdatedAt,
        };
    }
}
