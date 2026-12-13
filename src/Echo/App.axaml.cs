using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Echo.Core.Audiometry;
using Echo.Core.Navigation;
using Echo.Core.ViewModels;
using Echo.Views;
using Microsoft.Extensions.DependencyInjection;
using Avalonia.Markup.Xaml;
using Echo.Design;

namespace Echo;

public sealed class App : Application
{
    /// <summary>
    /// Platform heads (Desktop, Android) inject their audio adapters through this hook
    /// before the app starts. Dependency inversion at the process boundary: the shared
    /// composition root cannot know its heads, so the heads hand it their pieces.
    /// </summary>
    public static Action<IServiceCollection>? PlatformConfiguration { get; set; }
    
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
    
    public override void OnFrameworkInitializationCompleted()
    {
        IServiceProvider services = ConfigureServices();

        // Phase 4.3: seed the auto EQ profiles on first run and put the active
        // profile's gains on the pipeline EQ before the first page appears.
        services.GetRequiredService<EqProfileService>().Initialize();

        // Phase 5.1: ambient auto-switching — after the autos exist, so the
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

    private static ServiceProvider ConfigureServices()
    {
        IServiceCollection services = new ServiceCollection();

        services.AddSingleton<INavigationService, NavigationService>();

        // Page ViewModels as singletons: navigation state survives page switches.
        services.AddSingleton<ShellViewModel>();
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton<AudiogramViewModel>();
        services.AddSingleton<EqProfilesViewModel>();
        services.AddSingleton<EqEditorViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<AboutViewModel>();

        // Phase 4.3: the auto-profile lifecycle + profile→engine bridge.
        services.AddSingleton<EqProfileService>();

        // Phase 5.1: ambient auto-switching (classifier stage comes from the
        // platform module; the service needs only Core's stores and the editor).
        services.AddSingleton<AmbientAutoSwitchService>();
        
        // Navigation items resolve their page from the container at first use,
        // so the page instance IS the singleton registered above.
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.BottomBar, "Home", Icons.Home, sp.GetRequiredService<HomeViewModel>()));
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.BottomBar, "EQ", Icons.Equalizer, sp.GetRequiredService<EqProfilesViewModel>()));
        // Drawer "Home" comes first: the bottom bar is hidden on deeper pages,
        // so the drawer is the way back to Home (and from there to EQ).
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.Drawer, "Home", Icons.Home, sp.GetRequiredService<HomeViewModel>()));
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.Drawer, "Audiogram", Icons.Audiogram, sp.GetRequiredService<AudiogramViewModel>()));
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.Drawer, "Settings", Icons.Settings, sp.GetRequiredService<SettingsViewModel>()));
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.Drawer, "About", Icons.About, sp.GetRequiredService<AboutViewModel>()));

        PlatformConfiguration?.Invoke(services);

        return services.BuildServiceProvider();
    }
}
