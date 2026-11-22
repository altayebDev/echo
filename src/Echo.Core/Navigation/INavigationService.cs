namespace Echo.Core.Navigation;

/// <summary>ViewModel-first navigation: ViewModels ask to move; a View decides how to show them.</summary>
public interface INavigationService
{
    /// <summary>Raised on the UI thread whenever the current page changes.</summary>
    event EventHandler<ViewModels.ViewModelBase>? CurrentViewModelChanged;

    ViewModels.ViewModelBase? Current { get; }

    void NavigateTo(ViewModels.ViewModelBase viewModel);

    /// <summary>Returns to the previous entry in the navigation journal (Android "back" stack analogue).</summary>
    bool GoBack();
}
