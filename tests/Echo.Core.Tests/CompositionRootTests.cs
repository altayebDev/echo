using Echo.Core.Audiometry;
using Echo.Core.Audiometry.HearingTest;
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
        public Audiogram Patient { get; set; } = Audiogram.Seed();
        public Audiogram Load() => Patient;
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

    private sealed class FakeViewOptions : IAppSettings
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }   // interface member; tests default to false
        public Guid? EverydaySceneProfileId { get; set; }   // interface member; tests default to null
        public Guid? PartySceneProfileId { get; set; }

        // Phase 5.4 members — plain settable properties; defaults match the store.
        public float AmbientSensitivityOffsetDb { get; set; }
        public int LastVolumePercent { get; set; } = 100;
        public int MaxVolumePercent { get; set; } = 3000;
        public float MaxEqBoostDb { get; set; } = 40f;
        public bool CompressionEnabled { get; set; } = true;
        public bool HowlGuardEnabled { get; set; } = true;
        public bool HowlAutoDuckEnabled { get; set; } = true;
        public bool LimiterEnabled { get; set; } = true;
        public AudioInputMode LastInputMode { get; set; }
        public bool AllowPhoneMic { get; set; }   // interface member; tests default to off
    }

    private sealed class FakeHeadset : IHeadsetMonitor
    {
        public bool IsHeadsetConnected => true;
    }

    private sealed class FakeSource : IMicrophoneSource
    {
        public AudioFormat Format => AudioFormat.Mono16Bit48k;
        public void Start() { }
        public void Stop() { }
        public int Read(short[] buffer, int frames, int timeoutMs)
        {
            Array.Clear(buffer, 0, frames);
            return frames;
        }
    }

    private sealed class FakeSink : IHeadsetSink
    {
        public AudioFormat Format => AudioFormat.Mono16Bit48k;
        public void Start() { }
        public void Stop() { }
        public void Write(short[] buffer, int frames) { }
    }

    private sealed class FakeTonePlayer : ITonePlayer
    {
        public bool IsPlaying { get; private set; }
#pragma warning disable CS0067 // required by ITonePlayer; the fake never raises it
        public event EventHandler? Ended;
#pragma warning restore CS0067
        public void Play(TestToneRequest request) => IsPlaying = true;
        public void Abort() => IsPlaying = false;
    }

    /// <summary>Stands in for the heads' platform modules (AndroidAudioModule
    /// / DesktopPortAudioModule + the storage modules): same ports, fake
    /// hardware, plus the real classifier the Android head registers. The
    /// hearing-test leg is Android-shaped: the player and the session VM ride
    /// together (withHearingTest: false reproduces the desktop container).</summary>
    private static ServiceProvider BuildContainer(bool withHearingTest = true)
    {
        EchoComposition.PlatformConfiguration = services =>
        {
            services.AddSingleton<IAudioEngine>(new FakeEngine());
            services.AddSingleton<IAudiogramStore>(new FakeStore());
            services.AddSingleton<IAppSettings>(new FakeViewOptions());
            services.AddSingleton<IEqProfileStore>(new FakeEqProfileStore());
            services.AddSingleton<IHeadsetMonitor>(new FakeHeadset());
            if (withHearingTest)
            {
                services.AddSingleton<ITonePlayer>(new FakeTonePlayer());
                services.AddSingleton<HearingTestViewModel>();
            }

            services.AddSingleton(new AmbientClassifierStage(48_000));   // as AndroidAudioModule does
            services.AddSingleton<IMicrophoneSource>(new FakeSource());
            services.AddSingleton<IHeadsetSink>(new FakeSink());
            services.AddSingleton<GainStage>();
            services.AddSingleton<CompressorStage>(new CompressorStage(48_000));
            // The Android shape: a selector over one real pipeline, no loopback
            // (the desktop head adds the second pipeline; the graph below only
            // needs the selector to exist for App's input-mode restore).
            services.AddSingleton<AudioInputSelector>(sp => new AudioInputSelector(
                new AudioPipeline(sp.GetRequiredService<IMicrophoneSource>(),
                    sp.GetRequiredService<IHeadsetSink>(), AudioFormat.Mono16Bit48k, stages: []),
                systemAudio: null, stages: []));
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

        // Phase 5.4 restore block, mirroring App.OnFrameworkInitializationCompleted
        // (compression + sensitivity + last input). A missing registration here
        // is exactly the splash-crash class of bug these tests exist to catch.
        IAppSettings settings = provider.GetRequiredService<IAppSettings>();
        provider.GetRequiredService<CompressorStage>().Enabled = settings.CompressionEnabled;
        provider.GetRequiredService<AmbientClassifierStage>().SensitivityOffsetDb =
            settings.AmbientSensitivityOffsetDb;
        if (settings.LastInputMode == AudioInputMode.SystemAudio)
        {
            IHeadsetMonitor? headset = provider.GetService<IHeadsetMonitor>();
            if (headset?.IsHeadsetConnected ?? true)
                provider.GetRequiredService<AudioInputSelector>().SwitchTo(AudioInputMode.SystemAudio);
        }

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
        Assert.IsType<AudiogramEditorViewModel>(provider.GetRequiredService<AudiogramEditorViewModel>());
        Assert.IsType<SettingsViewModel>(provider.GetRequiredService<SettingsViewModel>());
        Assert.IsType<EqProfilesViewModel>(provider.GetRequiredService<EqProfilesViewModel>());
        Assert.IsType<EqEditorViewModel>(provider.GetRequiredService<EqEditorViewModel>());
        Assert.IsType<EqProfileService>(provider.GetRequiredService<EqProfileService>());
        Assert.IsType<AmbientAutoSwitchService>(provider.GetRequiredService<AmbientAutoSwitchService>());
        Assert.IsType<EqPreviewGate>(provider.GetRequiredService<EqPreviewGate>());
        Assert.IsType<AboutViewModel>(provider.GetRequiredService<AboutViewModel>());
        Assert.IsType<HomeViewModel>(provider.GetRequiredService<HomeViewModel>());

        // Patch 35: the hearing-test leg resolves with its player, and the
        // audiogram page lights the measure card for it.
        Assert.IsType<HearingTestViewModel>(provider.GetRequiredService<HearingTestViewModel>());
        Assert.True(provider.GetRequiredService<AudiogramViewModel>().CanMeasure);
    }

    [Fact]
    public void The_audiogram_page_hides_measuring_without_a_tone_player()
    {
        // The desktop shape: no ITonePlayer and no session VM. AudiogramViewModel
        // still resolves — the container falls back to the optional parameter's
        // default null — and the measure card hides itself.
        using var provider = BuildContainer(withHearingTest: false);

        Assert.False(provider.GetRequiredService<AudiogramViewModel>().CanMeasure);
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<HearingTestViewModel>());
    }

    [Fact]
    public void Measure_opens_the_session_and_the_session_walks_back()
    {
        using var provider = BuildContainer();
        var shell = provider.GetRequiredService<ShellViewModel>();
        var nav = provider.GetRequiredService<INavigationService>();
        var audiogram = provider.GetRequiredService<AudiogramViewModel>();

        NavigationItem item = shell.DrawerItems.Single(i => i.Label == "Audiogram");
        shell.NavigateToCommand.Execute(item);
        Assert.IsType<AudiogramViewModel>(nav.Current);

        audiogram.MeasureCommand.Execute(null);
        Assert.IsType<HearingTestViewModel>(nav.Current);

        provider.GetRequiredService<HearingTestViewModel>().DiscardCommand.Execute(null);

        Assert.Same(audiogram, nav.Current);   // GoBack popped the page that pushed the session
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
