using Echo.Core.Audiometry;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Composition;
using Echo.Core.Navigation;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// Builds THE production composition root (<see cref="EchoComposition"/>) with
/// fakes contributed through the very hook the heads use
/// (<c>EchoComposition.PlatformConfiguration</c>), then resolves the exact
/// startup path both heads run — AmbientAutoSwitchService first (App does, to
/// call Initialize), then ShellViewModel, then every page view model.
///
/// This is the guard against dependency-injection cycles: Patch 9's splash
/// crash shipped because this file used to be a hand-copied replica of
/// App.axaml.cs and silently drifted (it never registered the ambient
/// service, so the AmbientAutoSwitchService → EqEditorViewModel →
/// SettingsViewModel → AmbientAutoSwitchService cycle was invisible and the
/// app died at "a circular dependency was detected" before the first frame).
/// The root now lives in one place and these tests build it for real — a
/// registration that closes a cycle or misses a port fails here, not on the
/// device.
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

    private sealed class FakeHeadset : IHeadsetMonitor
    {
        public bool IsHeadsetConnected => true;
    }

    /// <summary>Stands in for the heads' platform modules (AndroidAudioModule
    /// / DesktopPortAudioModule + the storage modules): same ports, fake
    /// hardware, plus the real classifier the Android head registers.</summary>
    private static ServiceProvider BuildContainer()
    {
        EchoComposition.PlatformConfiguration = services =>
        {
            services.AddSingleton<IAudioEngine>(new FakeEngine());
            services.AddSingleton<IAudiogramStore>(new FakeStore());
            services.AddSingleton<IEditingWindow>(new FakeWindow());
            services.AddSingleton<IViewOptions>(new FakeViewOptions());
            services.AddSingleton<IEqProfileStore>(new FakeEqProfileStore());
            services.AddSingleton<IHeadsetMonitor>(new FakeHeadset());
            services.AddSingleton(new AmbientClassifierStage(48_000));   // as AndroidAudioModule does
        };

        try
        {
            return EchoComposition.BuildServiceProvider();
        }
        finally
        {
            EchoComposition.PlatformConfiguration = null;   // don't leak into other tests
        }
    }

    /// <summary>The exact sequence App.OnFrameworkInitializationCompleted runs
    /// before the first frame appears. Any throw here was a splash-screen
    /// crash on device.</summary>
    private static void RunStartupPath(IServiceProvider provider)
    {
        provider.GetRequiredService<AmbientAutoSwitchService>().Initialize();
        provider.GetRequiredService<ShellViewModel>();
    }

    [Fact]
    public void The_startup_path_resolves_through_the_full_graph()
    {
        using var provider = BuildContainer();

        RunStartupPath(provider);   // pre-Patch-9 this threw: circular dependency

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
        Assert.IsType<AmbientAutoSwitchService>(provider.GetRequiredService<AmbientAutoSwitchService>());
        Assert.IsType<EqPreviewGate>(provider.GetRequiredService<EqPreviewGate>());
        Assert.IsType<AboutViewModel>(provider.GetRequiredService<AboutViewModel>());
        Assert.IsType<HomeViewModel>(provider.GetRequiredService<HomeViewModel>());
    }

    [Fact]
    public void The_settings_card_and_the_chip_share_one_auto_switch_service()
    {
        using var provider = BuildContainer();

        // Singletons all the way down: resolving SettingsViewModel (which takes
        // the ambient service for its toggle card) and HomeViewModel (the chip)
        // must yield the same instance the startup path initialized.
        var service = provider.GetRequiredService<AmbientAutoSwitchService>();
        RunStartupPath(provider);

        Assert.Same(service, provider.GetRequiredService<AmbientAutoSwitchService>());
        Assert.IsType<SettingsViewModel>(provider.GetRequiredService<SettingsViewModel>());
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
