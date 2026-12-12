using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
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
        services.AddSingleton<ProfileViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<AboutViewModel>();
        
        // Navigation items resolve their page from the container at first use,
        // so the page instance IS the singleton registered above.
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.BottomBar, "Home", Icons.Home, sp.GetRequiredService<HomeViewModel>()));
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.BottomBar, "Profile", Icons.Profile, sp.GetRequiredService<ProfileViewModel>()));
        // Drawer "Home" comes first: the bottom bar is hidden on deeper pages,
        // so the drawer is the way back to Home (and from there to Profile).
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.Drawer, "Home", Icons.Home, sp.GetRequiredService<HomeViewModel>()));
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.Drawer, "Audiogram", Icons.Audiogram, sp.GetRequiredService<AudiogramViewModel>()));
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.Drawer, "Settings", Icons.Settings, sp.GetRequiredService<SettingsViewModel>()));
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.Drawer, "About", Icons.About, sp.GetRequiredService<AboutViewModel>()));

        PlatformConfiguration?.Invoke(services);

        return services.BuildServiceProvider();
    }
}
