using Echo.Core.Audiometry;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Navigation;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// Replicates the App.axaml.cs composition root — same registrations, same order,
/// same NavigationItem factories — and then resolves ShellViewModel, which is the
/// exact call both heads make at startup. This is the guard against circular
/// dependencies: every page view model is resolved BY a NavigationItem factory,
/// so none of them may ever take IEnumerable&lt;NavigationItem&gt; (or any service
/// that resolves it) into its constructor — that re-enters the item still being
/// built and recurses until StackOverflow, which aborts the process with no
/// managed error (reads as "stuck on the splash screen"). Keep in sync with
/// App.axaml.cs when the graph changes.
/// </summary>
public sealed class CompositionRootTests
{
    private sealed class FakeEngine : IAudioEngine
    {
        public EngineState State => EngineState.Stopped;
        public PipelineMetrics Metrics => new(0, 0, 0);
        public Exception? LastError => null;
#pragma warning disable CS0067 // required by IAudioEngine; the fake never raises it
        public event EventHandler? StateChanged;
#pragma warning restore CS0067
        public void Start() { }
        public void Stop() { }
    }

    private sealed class FakeStore : IAudiogramStore
    {
        public Audiogram Patient { get; set; } = Audiogram.Seed(AudiogramKind.Patient);
        public Audiogram Normal { get; set; } = Audiogram.Seed(AudiogramKind.Normal);
        public Audiogram Load(AudiogramKind kind) => kind == AudiogramKind.Patient ? Patient : Normal;
#pragma warning disable CS0067 // required by IAudiogramStore; the fake never raises it
        public event EventHandler? Changed;
#pragma warning restore CS0067
        public void Save(Audiogram audiogram) { }
    }

    private sealed class FakeEqProfileStore : IEqProfileStore
    {
        public List<EqProfile> Profiles { get; } = [];
#pragma warning disable CS0067 // required by IEqProfileStore; the fake never raises it
        public event EventHandler? Changed;
#pragma warning restore CS0067
        public IReadOnlyList<EqProfile> LoadAll() => Profiles.ToList();
        public void Save(EqProfile profile)
        {
            Profiles.RemoveAll(p => p.Id == profile.Id);
            if (profile.IsActive)
            {
                foreach (EqProfile other in Profiles.Where(p => p.IsActive))
                {
                    other.IsActive = false;
                }
            }

            Profiles.Add(profile);
        }

        public void Delete(Guid id) => Profiles.RemoveAll(p => p.Id == id);
    }

    private sealed class FakeWindow : IEditingWindow
    {
        public bool CanEditNormal => false;
        public DateTimeOffset? UntilUtc => null;
        public void EnableFor(TimeSpan duration) { }
        public void Disable() { }
    }

    private sealed class FakeViewOptions : IViewOptions
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }   // interface member; tests default to false
    }

    private static ServiceProvider BuildContainer()
    {
        IServiceCollection services = new ServiceCollection();

        services.AddSingleton<INavigationService, NavigationService>();

        // Page ViewModels as singletons — order as in App.axaml.cs.
        services.AddSingleton<ShellViewModel>();
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton<AudiogramViewModel>();
        services.AddSingleton<EqProfilesViewModel>();
        services.AddSingleton<EqEditorViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<AboutViewModel>();

        // Phase 4.3: the auto-profile lifecycle + profile→engine bridge.
        services.AddSingleton<EqProfileService>();

        // Navigation items resolve their page from the container at first use —
        // the exact factory shape from App.axaml.cs.
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.BottomBar, "Home", "M0 0", sp.GetRequiredService<HomeViewModel>()));
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.BottomBar, "EQ", "M0 0", sp.GetRequiredService<EqProfilesViewModel>()));
        // Drawer "Home" first — same comment as App.axaml.cs: the bottom bar is
        // hidden on deeper pages, so the drawer is the way back to Home.
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.Drawer, "Home", "M0 0", sp.GetRequiredService<HomeViewModel>()));
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.Drawer, "Audiogram", "M0 0", sp.GetRequiredService<AudiogramViewModel>()));
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.Drawer, "Settings", "M0 0", sp.GetRequiredService<SettingsViewModel>()));
        services.AddSingleton(sp => new NavigationItem(NavigationRegion.Drawer, "About", "M0 0", sp.GetRequiredService<AboutViewModel>()));

        // Where App.axaml.cs calls PlatformConfiguration; the heads contribute
        // these. Fakes stand in for AndroidStorageModule / AndroidAudioModule.
        services.AddSingleton<IAudioEngine>(new FakeEngine());
        services.AddSingleton<IAudiogramStore>(new FakeStore());
        services.AddSingleton<IEditingWindow>(new FakeWindow());
        services.AddSingleton<IViewOptions>(new FakeViewOptions());
        services.AddSingleton<IEqProfileStore>(new FakeEqProfileStore());

        return services.BuildServiceProvider();
    }

    [Fact]
    public void ShellViewModel_resolves_through_the_full_graph()
    {
        using var provider = BuildContainer();

        var shell = provider.GetRequiredService<ShellViewModel>();

        // ShellViewModel's constructor navigates to the first bottom-bar item.
        Assert.IsType<HomeViewModel>(shell.CurrentPage);
        Assert.True(shell.ShowBottomBar);           // Home is a root page
        Assert.Equal("Home", shell.DrawerItems[0].Label);   // drawer leads with Home
    }

    [Fact]
    public void Every_page_view_model_resolves_from_the_container()
    {
        using var provider = BuildContainer();

        Assert.IsType<AudiogramViewModel>(provider.GetRequiredService<AudiogramViewModel>());
        Assert.IsType<SettingsViewModel>(provider.GetRequiredService<SettingsViewModel>());
        Assert.IsType<EqProfilesViewModel>(provider.GetRequiredService<EqProfilesViewModel>());
        Assert.IsType<EqEditorViewModel>(provider.GetRequiredService<EqEditorViewModel>());
        Assert.IsType<EqProfileService>(provider.GetRequiredService<EqProfileService>());
        Assert.IsType<AboutViewModel>(provider.GetRequiredService<AboutViewModel>());
        Assert.IsType<HomeViewModel>(provider.GetRequiredService<HomeViewModel>());
    }

    [Fact]
    public void Drawer_navigation_reaches_the_audiogram_page_and_back()
    {
        using var provider = BuildContainer();
        var shell = provider.GetRequiredService<ShellViewModel>();

        NavigationItem audiogram = shell.DrawerItems.Single(i => i.Label == "Audiogram");
        shell.NavigateToCommand.Execute(audiogram);
        Assert.IsType<AudiogramViewModel>(shell.CurrentPage);

        NavigationItem settings = shell.DrawerItems.Single(i => i.Label == "Settings");
        shell.NavigateToCommand.Execute(settings);
        Assert.IsType<SettingsViewModel>(shell.CurrentPage);

        // Shell has no GoBack command wired yet; the service itself still journals.
        var nav = provider.GetRequiredService<INavigationService>();
        Assert.True(nav.GoBack());
        Assert.IsType<AudiogramViewModel>(nav.Current);
    }
}
