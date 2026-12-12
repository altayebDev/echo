// src/Echo.Core/Audiometry/JsonAudiogramStore.cs
using System.IO;
using System.Text.Json;

namespace Echo.Core.Audiometry;

public sealed class JsonAudiogramStore : IAudiogramStore
{
    private sealed record RowDto(int Hz, int Left, int Right);
    private sealed record FileDto(DateTimeOffset SavedAt, List<RowDto> Rows);

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _dir;

    public JsonAudiogramStore(string directory)
    {
        _dir = directory;
        Directory.CreateDirectory(_dir);
    }

    public Audiogram Load(AudiogramKind kind)
    {
        try
        {
            var path = Path.Combine(_dir, FileName(kind));
            if (!File.Exists(path)) return Audiogram.Seed(kind);
            var dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(path));
            if (dto?.Rows is null) return Audiogram.Seed(kind);

            var rows = dto.Rows
                .OrderBy(r => r.Hz)
                .Select(r => new FrequencyThresholds(r.Hz, r.Left, r.Right))
                .ToList();

            return IsValid(rows)
                ? new Audiogram(kind, dto.SavedAt, rows)
                : Audiogram.Seed(kind);
        }
        catch { return Audiogram.Seed(kind); }   // a corrupt file must never block the app
    }

    public void Save(Audiogram audiogram)
    {
        var dto = new FileDto(DateTimeOffset.UtcNow,
            audiogram.Rows.Select(r => new RowDto(r.Hz, r.LeftDb, r.RightDb)).ToList());
        File.WriteAllText(Path.Combine(_dir, FileName(audiogram.Kind)),
            JsonSerializer.Serialize(dto, Options));
    }

    private static bool IsValid(List<FrequencyThresholds> rows) =>
        rows.Count == Audiogram.Frequencies.Length &&
        rows.Zip(Audiogram.Frequencies).All(p => p.First.Hz == p.Second) &&
        rows.All(r => r.LeftDb >= Audiogram.MinDb && r.LeftDb <= Audiogram.MaxDb
                   && r.RightDb >= Audiogram.MinDb && r.RightDb <= Audiogram.MaxDb);

    private static string FileName(AudiogramKind kind) =>
        kind == AudiogramKind.Patient ? "patient.json" : "normal.json";
}
