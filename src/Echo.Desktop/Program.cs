using Avalonia;
using System;
using Echo.Core.Composition;
using Echo.Desktop.Audio;
using Echo.Desktop.Storage;

namespace Echo.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp()
        .StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp()
    {
        // Composition-root hook: the desktop head contributes its audio adapters
        // before the UI composes. Method-group form works whether Register
        // returns void or IServiceCollection (fluent).
        EchoComposition.PlatformConfiguration = services =>
        {
            PortAudioModule.Register(services);
            DesktopStorageModule.Register(services);
        };

        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
    }
}
