// src/Echo.Core/Settings/JsonViewOptionsStore.cs
using System.IO;
using System.Text.Json;

namespace Echo.Core.Settings;

/// <summary>JSON-file backed IViewOptions: one small file next to the
/// audiogram stores (same directory convention as JsonAudiogramStore).
/// Read failures fall back to the default (extended frequencies hidden) —
/// a corrupt preferences file must never block the app.</summary>
public sealed class JsonViewOptionsStore : IViewOptions
{
    private sealed record FileDto(bool? ShowExtendedFrequencies);

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _path;

    public JsonViewOptionsStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "viewoptions.json");
    }

    public bool ShowExtendedFrequencies
    {
        get
        {
            try
            {
                return JsonSerializer.Deserialize<FileDto>(File.ReadAllText(_path))
                       ?.ShowExtendedFrequencies ?? false;
            }
            catch { return false; }
        }
        set
        {
            File.WriteAllText(_path,
                JsonSerializer.Serialize(new FileDto(value), Options));
        }
    }
}
