// src/Echo.Core/Audiometry/JsonAudiogramStore.cs
using System.IO;
using System.Text.Json;

namespace Echo.Core.Audiometry;

/// <summary>One audiogram per install, in patient.json (same file name the
/// pre-Patch-14 app used, so existing measurements load unchanged). A leftover
/// normal.json from an older build is simply never read again.</summary>
public sealed class JsonAudiogramStore : IAudiogramStore
{
    private sealed record RowDto(int Hz, int Left, int Right);
    private sealed record FileDto(DateTimeOffset SavedAt, List<RowDto> Rows);

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private const string FileName = "patient.json";
    private readonly string _dir;

    public JsonAudiogramStore(string directory)
    {
        _dir = directory;
        Directory.CreateDirectory(_dir);
    }

    public Audiogram Load()
    {
        try
        {
            var path = Path.Combine(_dir, FileName);
            if (!File.Exists(path)) return Audiogram.Seed();
            var dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(path));
            if (dto?.Rows is null) return Audiogram.Seed();

            return new Audiogram(dto.SavedAt, Normalize(dto.Rows));
        }
        catch { return Audiogram.Seed(); }   // a corrupt file must never block the app
    }

    /// <summary>Raised after every successful Save.</summary>
    public event EventHandler? Changed;

    public void Save(Audiogram audiogram)
    {
        var dto = new FileDto(DateTimeOffset.UtcNow,
            audiogram.Rows.Select(r => new RowDto(r.Hz, r.LeftDb, r.RightDb)).ToList());
        File.WriteAllText(Path.Combine(_dir, FileName),
            JsonSerializer.Serialize(dto, Options));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Merges the stored rows into a full canonical row set, one row per
    /// Audiogram.Frequencies entry. Rows the file carries for a known frequency
    /// (with in-range values) are kept; anything else — pre-extended-frequency
    /// files that only had 7 rows, unknown Hz entries, out-of-range values — is
    /// filled from the seed. Upgrading an old install therefore keeps every
    /// measured threshold (125 Hz / 3 kHz just appear at their seed values), and
    /// a partially corrupt file loses only its bad rows instead of the whole
    /// audiogram.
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
