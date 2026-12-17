// src/Echo.Core/Composition/EchoComposition.cs
using Echo.Core.Audiometry;
using Echo.Core.Navigation;
using Echo.Core.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Echo.Core.Composition;

/// <summary>
/// The shared composition root — the one place the app's object graph is
/// declared. Platform heads (Desktop, Android) inject their audio and storage
/// adapters through <see cref="PlatformConfiguration"/> before the container
/// is built; dependency inversion at the process boundary, since the shared
/// root cannot know its heads.
///
/// Living in Echo.Core (not in the Avalonia App class) lets the tests build
/// THE production graph — the composition-root tests resolve the exact
/// startup path both heads run — so a registration that closes a cycle or
/// misses a port fails in CI instead of on the device's splash screen
/// (Patch 9).
/// </summary>
public static class EchoComposition
{
    /// <summary>Head hook: set before the first
    /// <see cref="BuildServiceProvider"/> call (Program.cs / Application.cs).</summary>
    public static Action<IServiceCollection>? PlatformConfiguration { get; set; }

    /// <summary>Builds the container exactly as the app starts it: shared
    /// registrations first, then the head's platform adapters last-in.</summary>
    public static ServiceProvider BuildServiceProvider()
    {
        IServiceCollection services = new ServiceCollection();
        ConfigureServices(services);
        PlatformConfiguration?.Invoke(services);
        return services.BuildServiceProvider();
    }

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<INavigationService, NavigationService>();

        // Page ViewModels as singletons: navigation state survives page switches.
        services.AddSingleton<ShellViewModel>();
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton<AudiogramViewModel>();
        // Patch 36: the audiogram list page opens this editor the way the EQ
        // list opens the EQ editor — one shared singleton, Load()ed per visit.
        services.AddSingleton<AudiogramEditorViewModel>();
        services.AddSingleton<EqProfilesViewModel>();
        services.AddSingleton<EqEditorViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<AboutViewModel>();

        // Phase 4.3: the auto-profile lifecycle + profile→engine bridge.
        services.AddSingleton<EqProfileService>();

        // Phase 5.1: ambient auto-switching (classifier stage comes from the
        // platform module; the service needs only Core's stores and, via the
        // preview gate below, the editor's preview state — never the editor
        // ViewModel itself, which needs SettingsViewModel back: cycle).
        services.AddSingleton<AmbientAutoSwitchService>();
        services.AddSingleton<EqPreviewGate>();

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
    }
}
