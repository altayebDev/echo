// src/Echo.Core/Settings/JsonViewOptionsStore.cs
using System.IO;
using System.Text.Json;

namespace Echo.Core.Settings;

/// <summary>JSON-file backed IViewOptions: one small file next to the
/// audiogram stores (same directory convention as JsonAudiogramStore).
/// Read failures fall back to the defaults (extended frequencies hidden,
/// ambient auto-switch off, no scene assignments) — a corrupt preferences
/// file must never block the app. The DTO carries only the keys it knows;
/// each missing key falls back to its default independently, so older files
/// keep loading (the scene-assignment keys were added after the first two).</summary>
public sealed class JsonViewOptionsStore : IViewOptions
{
    private sealed record FileDto(
        bool? ShowExtendedFrequencies,
        bool? AmbientAutoSwitchEnabled,
        Guid? EverydaySceneProfileId,
        Guid? PartySceneProfileId);

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _path;

    public JsonViewOptionsStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "viewoptions.json");
    }

    private FileDto Read()
    {
        try
        {
            return JsonSerializer.Deserialize<FileDto>(File.ReadAllText(_path)) ?? new FileDto(null, null, null, null);
        }
        catch
        {
            return new FileDto(null, null, null, null);
        }
    }

    public bool ShowExtendedFrequencies
    {
        get => Read().ShowExtendedFrequencies ?? false;
        set => Write(dto => dto with { ShowExtendedFrequencies = value });
    }

    public bool AmbientAutoSwitchEnabled
    {
        get => Read().AmbientAutoSwitchEnabled ?? false;
        set => Write(dto => dto with { AmbientAutoSwitchEnabled = value });
    }

    public Guid? EverydaySceneProfileId
    {
        get => Read().EverydaySceneProfileId;
        set => Write(dto => dto with { EverydaySceneProfileId = value });
    }

    public Guid? PartySceneProfileId
    {
        get => Read().PartySceneProfileId;
        set => Write(dto => dto with { PartySceneProfileId = value });
    }

    private void Write(Func<FileDto, FileDto> update)
    {
        File.WriteAllText(_path, JsonSerializer.Serialize(update(Read()), Options));
    }
}
