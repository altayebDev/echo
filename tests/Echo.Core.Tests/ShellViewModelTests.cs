using Echo.Core.Audio.Pipeline;
using Echo.Core.Navigation;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// The bottom navigation bar is a root-page privilege: visible on Home and
/// EQ, hidden on every deeper page. The drawer leads with "Home", which
/// is the way back once the bar is hidden.
/// </summary>
public sealed class ShellViewModelTests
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

    private sealed class FakeAudiogramStore : Echo.Core.Audiometry.IAudiogramStore
    {
        public Echo.Core.Audiometry.Audiogram Load()
            => Echo.Core.Audiometry.Audiogram.Seed();
#pragma warning disable CS0067 // required by IAudiogramStore; the fake never raises it
        public event EventHandler? Changed;
#pragma warning restore CS0067
        public void Save(Echo.Core.Audiometry.Audiogram audiogram) { }
    }

    private sealed class FakeEqProfileStore : Echo.Core.Audiometry.IEqProfileStore
    {
#pragma warning disable CS0067 // required by IEqProfileStore; the fake never raises it
        public event EventHandler? Changed;
#pragma warning restore CS0067
        public IReadOnlyList<Echo.Core.Audiometry.EqProfile> LoadAll() => [];
        public void Save(Echo.Core.Audiometry.EqProfile profile) { }
        public void Delete(Guid id) { }
    }

    private sealed class FakeViewOptions : Echo.Core.Settings.IAppSettings
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }   // interface member; tests default to false
        public Guid? EverydaySceneProfileId { get; set; }   // interface member; tests default to null
        public Guid? PartySceneProfileId { get; set; }

        // Phase 5.4 members — plain settable properties; defaults match the store.
        public float AmbientSensitivityOffsetDb { get; set; }
        public int LastVolumePercent { get; set; } = 100;
        public int MaxVolumePercent { get; set; } = 1500;
        public float MaxEqBoostDb { get; set; } = 40f;
        public bool CompressionEnabled { get; set; } = true;
        public bool HowlGuardEnabled { get; set; } = true;
        public bool HowlAutoDuckEnabled { get; set; } = true;
        public bool LimiterEnabled { get; set; } = true;
        public AudioInputMode LastInputMode { get; set; }
        public bool AllowPhoneMic { get; set; }   // interface member; tests default to off
    }

    private static (ShellViewModel Shell, NavigationService Nav, HomeViewModel Home) Build()
    {
        var nav = new NavigationService();
        var home = new HomeViewModel(new FakeEngine());

        // Real EQ page VM over fakes — the graph stays honest (no navigation
        // items may take IEnumerable<NavigationItem>, the StackOverflow guard).
        var audiograms = new FakeAudiogramStore();
        var profiles = new FakeEqProfileStore();
        var service = new Echo.Core.Audiometry.EqProfileService(audiograms, profiles);
        var settings = new SettingsViewModel(new FakeViewOptions());
        var editor = new EqEditorViewModel(profiles, nav, service, settings);
        var eq = new EqProfilesViewModel(profiles, editor, nav);
        var about = new AboutViewModel();            // any deeper (drawer-only) page works

        NavigationItem[] items =
        {
            new(NavigationRegion.BottomBar, "Home", "M0 0", home),
            new(NavigationRegion.BottomBar, "EQ", "M0 0", eq),
            new(NavigationRegion.Drawer, "Home", "M0 0", home),
            new(NavigationRegion.Drawer, "About", "M0 0", about),
        };

        var shell = new ShellViewModel(nav, items);
        return (shell, nav, home);
    }

    [Fact]
    public void Drawer_leads_with_Home()
    {
        var (shell, _, _) = Build();

        Assert.Equal("Home", shell.DrawerItems[0].Label);
        Assert.Equal(1, shell.DrawerItems.Count(i => i.Label == "Home"));   // exactly one drawer entry
        Assert.Contains(shell.BottomItems, i => i.Label == "Home");         // still in the bottom bar too
    }

    [Fact]
    public void Bottom_bar_is_visible_on_the_root_pages()
    {
        var (shell, _, _) = Build();

        Assert.IsType<HomeViewModel>(shell.CurrentPage);    // ctor navigates to first bottom item
        Assert.True(shell.ShowBottomBar);

        shell.NavigateToCommand.Execute(shell.BottomItems[1]);   // EQ
        Assert.True(shell.ShowBottomBar);
    }

    [Fact]
    public void Bottom_bar_hides_on_deeper_pages_and_Home_brings_it_back()
    {
        var (shell, _, _) = Build();

        shell.NavigateToCommand.Execute(shell.DrawerItems[1]);   // About
        Assert.IsType<AboutViewModel>(shell.CurrentPage);
        Assert.False(shell.ShowBottomBar);                       // space reclaimed

        shell.NavigateToCommand.Execute(shell.DrawerItems[0]);   // drawer "Home"
        Assert.IsType<HomeViewModel>(shell.CurrentPage);
        Assert.True(shell.ShowBottomBar);                        // bar (and EQ) reachable again
    }

    [Fact]
    public void Both_Home_entries_point_at_the_same_page_instance()
    {
        var (shell, _, home) = Build();

        Assert.True(ReferenceEquals(shell.BottomItems[0].ViewModel, home));
        Assert.True(ReferenceEquals(shell.DrawerItems[0].ViewModel, home));
    }
}
