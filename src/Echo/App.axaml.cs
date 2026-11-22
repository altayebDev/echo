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
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton<ProfileViewModel>();
        services.AddSingleton<AudiogramViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<AboutViewModel>();

        services.AddSingleton(_ => new NavigationItem(NavigationRegion.BottomBar, "Home", Icons.Home, new HomeViewModel()));
        services.AddSingleton(_ => new NavigationItem(NavigationRegion.BottomBar, "Profile", Icons.Profile, new ProfileViewModel()));
        services.AddSingleton(_ => new NavigationItem(NavigationRegion.Drawer, "Audiogram", Icons.Audiogram, new AudiogramViewModel()));
        services.AddSingleton(_ => new NavigationItem(NavigationRegion.Drawer, "Settings", Icons.Settings, new SettingsViewModel()));
        services.AddSingleton(_ => new NavigationItem(NavigationRegion.Drawer, "About", Icons.About, new AboutViewModel()));

        services.AddSingleton<ShellViewModel>();

        return services.BuildServiceProvider();
    }
}
