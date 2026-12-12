using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Navigation;

namespace Echo.Core.ViewModels;

public sealed partial class ShellViewModel : ViewModelBase
{
    private readonly INavigationService _navigationService;

    public ShellViewModel(INavigationService navigationService, IEnumerable<NavigationItem> navigationItems)
    {
        _navigationService = navigationService;

        BottomItems = navigationItems.Where(i => i.Region == NavigationRegion.BottomBar).ToArray();
        DrawerItems = navigationItems.Where(i => i.Region == NavigationRegion.Drawer).ToArray();

        _navigationService.CurrentViewModelChanged += (_, viewModel) =>
        {
            CurrentPage = viewModel;
            IsDrawerOpen = false; // modal drawer closes after picking a destination
            foreach (var item in BottomItems.Concat(DrawerItems))
            {
                item.IsSelected = ReferenceEquals(item.ViewModel, viewModel);
            }
        };

        if (BottomItems.Count > 0)
        {
            _navigationService.NavigateTo(BottomItems[0].ViewModel);
        }
    }

    public override string Title => "echo";

    public IReadOnlyList<NavigationItem> BottomItems { get; }
    public IReadOnlyList<NavigationItem> DrawerItems { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentPageTitle))]
    [NotifyPropertyChangedFor(nameof(ShowBottomBar))]
    public partial ViewModelBase? CurrentPage { get; set; }

    /// <summary>
    /// The bottom navigation bar belongs only to the two root pages (Home,
    /// Profile). Deeper pages hide it to reclaim the space; the drawer's Home
    /// entry is the way back.
    /// </summary>
    public bool ShowBottomBar => CurrentPage is HomeViewModel or ProfileViewModel;

    [ObservableProperty]
    public partial bool IsDrawerOpen { get; set; }

    public string CurrentPageTitle => CurrentPage?.Title ?? Title;

    [RelayCommand]
    private void ToggleDrawer() => IsDrawerOpen = !IsDrawerOpen;

    [RelayCommand]
    private void NavigateTo(NavigationItem item) => _navigationService.NavigateTo(item.ViewModel);
}
