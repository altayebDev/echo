using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Echo.Core.Audiometry;
using Echo.Core.Composition;
using Echo.Core.ViewModels;
using Echo.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Echo;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // The shared composition root (Echo.Core) - both heads contribute their
        // platform adapters through EchoComposition.PlatformConfiguration.
        IServiceProvider services = EchoComposition.BuildServiceProvider();

        // Phase 4.3: seed the auto EQ profiles on first run and put the active
        // profile's gains on the pipeline EQ before the first page appears.
        services.GetRequiredService<EqProfileService>().Initialize();

        // Phase 5.1: ambient auto-switching - after the autos exist, so the
        // service can always find its Everyday/Party targets.
        services.GetRequiredService<AmbientAutoSwitchService>().Initialize();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow
            {
                DataContext = services.GetRequiredService<ShellViewModel>(),
            };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime single)
        {
            single.MainView = new ShellView
            {
                DataContext = services.GetRequiredService<ShellViewModel>(),
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
