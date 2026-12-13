using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Echo.Core.Composition;
using Echo.Android.Audio;

namespace Echo.Android;

/// <summary>
/// Avalonia 12 host: the AppBuilder is composed in the android Application subclass,
/// which Android instantiates at process start — BEFORE any activity runs.
/// </summary>
[Application]
public class Application : AvaloniaAndroidApplication<App>
{
    // Android creates this object through this JNI constructor — do not remove.
    protected Application(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        // Composition-root hook: the android host contributes its audio adapters.
        // Runs before App.OnFrameworkInitializationCompleted → EchoComposition.BuildServiceProvider reads it.
        EchoComposition.PlatformConfiguration = services =>
        {
            Audio.AndroidAudioModule.Register(services);       // audio adapters
            Storage.AndroidStorageModule.Register(services);   // audiogram JSON stores
        };
        
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }
}
