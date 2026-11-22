using Echo.Core.Navigation;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

public sealed class NavigationServiceTests
{
    private sealed class FakeViewModel : ViewModelBase
    {
        public override string Title => "Fake";
    }

    [Fact]
    public void NavigateTo_sets_current_and_raises_event()
    {
        var service = new NavigationService();
        var page = new FakeViewModel();
        ViewModelBase? received = null;
        service.CurrentViewModelChanged += (_, vm) => received = vm;

        service.NavigateTo(page);

        Assert.Same(page, service.Current);
        Assert.Same(page, received);
    }

    [Fact]
    public void GoBack_restores_previous_page()
    {
        var service = new NavigationService();
        var first = new FakeViewModel();
        var second = new FakeViewModel();
        service.NavigateTo(first);
        service.NavigateTo(second);

        var wentBack = service.GoBack();

        Assert.True(wentBack);
        Assert.Same(first, service.Current);
    }
}
