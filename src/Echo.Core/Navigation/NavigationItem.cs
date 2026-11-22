using CommunityToolkit.Mvvm.ComponentModel;

namespace Echo.Core.Navigation;

/// <summary>One entry in the navigation drawer or bottom bar, bound to a pre-built page ViewModel.</summary>
public sealed class NavigationItem : ObservableObject
{
    public NavigationItem(NavigationRegion region, string label, string icon, ViewModels.ViewModelBase viewModel)
    {
        Region = region;
        Label = label;
        Icon = icon;
        ViewModel = viewModel;
    }

    public NavigationRegion Region { get; }
    public string Label { get; }
    public string Icon { get; }              // SVG path data for PathIcon
    public ViewModels.ViewModelBase ViewModel { get; }

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
}
