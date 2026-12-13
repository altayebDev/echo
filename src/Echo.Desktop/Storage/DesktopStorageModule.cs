using System;
using System.IO;
using Echo.Core.Audiometry;
using Echo.Core.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace Echo.Desktop.Storage;

/// <summary>The desktop head's storage contribution: JSON files under the user's
/// config directory (Linux: ~/.config/Echo/audiogram).</summary>
public static class DesktopStorageModule
{
    public static void Register(IServiceCollection services)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Echo", "audiogram");
        services.AddSingleton<IAudiogramStore>(new JsonAudiogramStore(dir));
        services.AddSingleton<IEditingWindow>(new JsonEditingWindowStore(dir));
        services.AddSingleton<IViewOptions>(new JsonViewOptionsStore(dir));
        services.AddSingleton<IEqProfileStore>(new JsonEqProfileStore(dir));
    }
}
