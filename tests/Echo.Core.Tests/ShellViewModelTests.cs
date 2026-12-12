using Echo.Core.Audio.Pipeline;
using Echo.Core.Navigation;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// The bottom navigation bar is a root-page privilege: visible on Home and
/// Profile, hidden on every deeper page. The drawer leads with "Home", which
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

    private static (ShellViewModel Shell, NavigationService Nav, HomeViewModel Home) Build()
    {
        var nav = new NavigationService();
        var home = new HomeViewModel(new FakeEngine());
        var profile = new ProfileViewModel();
        var about = new AboutViewModel();            // any deeper (drawer-only) page works

        NavigationItem[] items =
        {
            new(NavigationRegion.BottomBar, "Home", "M0 0", home),
            new(NavigationRegion.BottomBar, "Profile", "M0 0", profile),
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

        shell.NavigateToCommand.Execute(shell.BottomItems[1]);   // Profile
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
        Assert.True(shell.ShowBottomBar);                        // bar (and Profile) reachable again
    }

    [Fact]
    public void Both_Home_entries_point_at_the_same_page_instance()
    {
        var (shell, _, home) = Build();

        Assert.True(ReferenceEquals(shell.BottomItems[0].ViewModel, home));
        Assert.True(ReferenceEquals(shell.DrawerItems[0].ViewModel, home));
    }
}
