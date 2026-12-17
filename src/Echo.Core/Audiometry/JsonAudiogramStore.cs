// src/Echo.Core/Audiometry/JsonAudiogramStore.cs
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Echo.Core.Audiometry;

/// <summary>
/// The audiogram library, JSON-file backed (Patch 36): audiograms.json holds
/// every profile, exactly one of them marked Main. The pre-36 install (one
/// graph in patient.json) imports on first read — its graph becomes a profile
/// named Main — and the old file is then left untouched on disk: the import
/// never deletes user data, and an app version from before the library would
/// still find its patient.json.
///
/// Robustness contract unchanged since Patch 14: a missing, corrupt or empty
/// file falls back to the seed profile (0 dB HL everywhere — "never
/// measured"), never blocks the app, and row-level corruption loses only the
/// bad rows. A library file whose every profile somehow lost its Main flag
/// gets the most recently edited one promoted, so Load() always has a graph.
/// </summary>
public sealed class JsonAudiogramStore : IAudiogramStore
{
    private sealed record RowDto(int Hz, int Left, int Right);
    private sealed record ProfileDto(Guid Id, string Name, bool IsActive,
        DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, List<RowDto> Rows);
    private sealed record FileDto(List<ProfileDto> Profiles);

    /// <summary>The pre-library file shape (Patch 14 … Patch 35) — read only,
    /// for the one-time import.</summary>
    private sealed record LegacyFileDto(DateTimeOffset SavedAt, List<RowDto> Rows);

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private const string LibraryFile = "audiograms.json";
    private const string LegacyFile = "patient.json";
    private readonly string _dir;

    public JsonAudiogramStore(string directory)
    {
        _dir = directory;
        Directory.CreateDirectory(_dir);
    }

    /// <summary>Raised after every successful mutation (rows, library shape,
    /// Main handover) on the caller's thread — the UI thread in the app.</summary>
    public event EventHandler? Changed;

    public Audiogram Load()
    {
        // LoadAll() guarantees a non-empty library with a Main flag repaired,
        // so this only guards a pathological future — the seed, never a throw.
        AudiogramProfile? main = LoadAll().FirstOrDefault(p => p.IsActive);
        if (main is null) return Audiogram.Seed();

        return new Audiogram(main.UpdatedAtUtc, main.Rows);
    }

    public IReadOnlyList<AudiogramProfile> LoadAll()
    {
        List<AudiogramProfile> profiles = ReadLibrary();
        if (profiles.Count == 0) profiles.Add(SeedProfile());

        return profiles
            .OrderByDescending(p => p.IsActive)          // the Main graph leads the list
            .ThenByDescending(p => p.UpdatedAtUtc)
            .ToList();
    }

    public void Save(Audiogram audiogram)
    {
        List<AudiogramProfile> profiles = ReadLibrary();
        AudiogramProfile? main = profiles.FirstOrDefault(p => p.IsActive);
        if (main is null)
        {
            main = SeedProfile();   // an empty library got its graph deleted — recreate it
            profiles.Add(main);
        }

        main.Rows = audiogram.Rows;
        main.UpdatedAtUtc = DateTimeOffset.UtcNow;   // the file stamps "now", as it always has
        WriteLibrary(profiles);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SaveProfile(AudiogramProfile profile)
    {
        List<AudiogramProfile> profiles = ReadLibrary().Where(p => p.Id != profile.Id).ToList();

        if (profile.IsActive)
        {
            foreach (AudiogramProfile other in profiles.Where(p => p.IsActive))
            {
                other.IsActive = false;   // single-Main invariant
            }
        }

        profiles.Add(profile);
        WriteLibrary(profiles);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Activate(Guid id)
    {
        List<AudiogramProfile> profiles = ReadLibrary();
        AudiogramProfile? target = profiles.FirstOrDefault(p => p.Id == id);
        if (target is null || target.IsActive) return;

        foreach (AudiogramProfile profile in profiles)
        {
            profile.IsActive = profile.Id == id;
        }

        WriteLibrary(profiles);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Delete(Guid id)
    {
        List<AudiogramProfile> profiles = ReadLibrary();
        AudiogramProfile? removed = profiles.FirstOrDefault(p => p.Id == id);
        if (removed is null) return;

        profiles.Remove(removed);

        // The prescription always needs a graph: deleting the Main one hands
        // the spot to the most recently edited remaining profile.
        if (removed.IsActive && profiles.Count > 0)
        {
            profiles.OrderByDescending(p => p.UpdatedAtUtc).First().IsActive = true;
        }

        WriteLibrary(profiles);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ---- file plumbing ------------------------------------------------------

    private static AudiogramProfile SeedProfile() => new()
    {
        Name = AudiogramProfile.MainName,
        IsActive = true,
        Rows = Audiogram.Seed().Rows,
    };

    /// <summary>Reads audiograms.json; a missing library falls back to the
    /// legacy patient.json import, a corrupt one to the seed. Never throws.</summary>
    private List<AudiogramProfile> ReadLibrary()
    {
        try
        {
            var path = Path.Combine(_dir, LibraryFile);
            if (!File.Exists(path)) return ImportLegacy();

            var dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(path));
            if (dto?.Profiles is null || dto.Profiles.Count == 0) return ImportLegacy();

            List<AudiogramProfile> profiles = dto.Profiles.Select(FromDto).ToList();
            if (profiles.All(p => !p.IsActive))
            {
                // A hand-edited or truncated file must not orphan the Main spot.
                profiles.OrderByDescending(p => p.UpdatedAtUtc).First().IsActive = true;
            }

            return profiles;
        }
        catch
        {
            return [SeedProfile()];   // a corrupt file must never block the app
        }
    }

    /// <summary>First read of a pre-library install: the patient.json graph
    /// (already row-normalized) becomes the Main profile. The old file stays
    /// on disk untouched.</summary>
    private List<AudiogramProfile> ImportLegacy()
    {
        try
        {
            var path = Path.Combine(_dir, LegacyFile);
            if (!File.Exists(path)) return [SeedProfile()];

            var dto = JsonSerializer.Deserialize<LegacyFileDto>(File.ReadAllText(path));
            if (dto?.Rows is null) return [SeedProfile()];

            return [new AudiogramProfile
            {
                Name = AudiogramProfile.MainName,
                IsActive = true,
                Rows = Normalize(dto.Rows),
                CreatedAtUtc = dto.SavedAt,
                UpdatedAtUtc = dto.SavedAt,
            }];
        }
        catch
        {
            return [SeedProfile()];
        }
    }

    private void WriteLibrary(List<AudiogramProfile> profiles)
    {
        var dto = new FileDto(profiles.Select(ToDto).ToList());
        File.WriteAllText(Path.Combine(_dir, LibraryFile),
            JsonSerializer.Serialize(dto, Options));
    }

    private static ProfileDto ToDto(AudiogramProfile p) => new(
        p.Id, p.Name, p.IsActive, p.CreatedAtUtc, p.UpdatedAtUtc,
        p.Rows.Select(r => new RowDto(r.Hz, r.LeftDb, r.RightDb)).ToList());

    private static AudiogramProfile FromDto(ProfileDto dto) => new()
    {
        Id = dto.Id,
        Name = string.IsNullOrWhiteSpace(dto.Name) ? AudiogramProfile.MainName : dto.Name,
        IsActive = dto.IsActive,
        Rows = Normalize(dto.Rows),
        CreatedAtUtc = dto.CreatedAt,
        UpdatedAtUtc = dto.UpdatedAt,
    };

    /// <summary>
    /// Merges the stored rows into a full canonical row set, one row per
    /// Audiogram.Frequencies entry. Rows the file carries for a known frequency
    /// (with in-range values) are kept; anything else — pre-extended-frequency
    /// files that only had 7 rows, unknown Hz entries, out-of-range values — is
    /// filled from the seed. Upgrading an old install therefore keeps every
    /// measured threshold (125 Hz / 3 kHz just appear at their seed values), and
    /// a partially corrupt file loses only its bad rows instead of the whole
    /// audiogram. (The Patch 14 rule, now applied per profile.)
    /// </summary>
    private static List<FrequencyThresholds> Normalize(List<RowDto> rows)
    {
        Dictionary<int, FrequencyThresholds> seed =
            Audiogram.Seed().Rows.ToDictionary(r => r.Hz);
        Dictionary<int, FrequencyThresholds> stored = rows
            .Where(r => seed.ContainsKey(r.Hz))
            .Where(r => r.Left >= Audiogram.MinDb && r.Left <= Audiogram.MaxDb
                     && r.Right >= Audiogram.MinDb && r.Right <= Audiogram.MaxDb)
            .ToDictionary(r => r.Hz, r => new FrequencyThresholds(r.Hz, r.Left, r.Right));

        var merged = new List<FrequencyThresholds>(Audiogram.Frequencies.Length);
        foreach (int hz in Audiogram.Frequencies)
        {
            // stored only ever carries known Hz with in-range values; everything
            // else (pre-extended files, corrupt rows, missing bands) falls back
            // to the seed value.
            if (!stored.TryGetValue(hz, out FrequencyThresholds? row)) row = seed[hz];
            merged.Add(row);
        }
        return merged;
    }
}
