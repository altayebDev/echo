using System.IO;
using Android.App;
using Echo.Core.Audiometry;
using Echo.Core.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace Echo.Android.Storage;

/// <summary>The Android head's storage contribution: JSON files in app-private storage.
/// Platform-specific only in WHERE the files live; the JSON logic itself is in Echo.Core.</summary>
public static class AndroidStorageModule
{
    public static void Register(IServiceCollection services)
    {
        var dir = Path.Combine(Application.Context.FilesDir!.AbsolutePath, "audiogram");
        services.AddSingleton<IAudiogramStore>(new JsonAudiogramStore(dir));
        services.AddSingleton<IEditingWindow>(new JsonEditingWindowStore(dir));
        services.AddSingleton<IViewOptions>(new JsonViewOptionsStore(dir));
        services.AddSingleton<IEqProfileStore>(new JsonEqProfileStore(dir));
    }
}
