// src/Echo.Core/Audiometry/JsonEditingWindowStore.cs
using System.IO;
using System.Text.Json;

namespace Echo.Core.Audiometry;

public sealed class JsonEditingWindowStore : IEditingWindow
{
    private sealed record FileDto(DateTimeOffset? NormalEditingUntilUtc);

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _path;

    public JsonEditingWindowStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "editwindow.json");
    }

    public DateTimeOffset? UntilUtc
    {
        get
        {
            try
            {
                return JsonSerializer.Deserialize<FileDto>(File.ReadAllText(_path))?.NormalEditingUntilUtc;
            }
            catch { return null; }
        }
    }

    public bool CanEditNormal => UntilUtc is { } u && u > DateTimeOffset.UtcNow;

    public void EnableFor(TimeSpan duration)
    {
        File.WriteAllText(_path,
            JsonSerializer.Serialize(new FileDto(DateTimeOffset.UtcNow + duration), Options));
    }

    public void Disable()
    {
        // Persist the closed state too: a restart must not resurrect the window.
        File.WriteAllText(_path, JsonSerializer.Serialize(new FileDto(null), Options));
    }
}
