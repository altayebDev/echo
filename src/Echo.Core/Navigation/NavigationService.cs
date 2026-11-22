namespace Echo.Core.Navigation;

public sealed class NavigationService : INavigationService
{
    // The navigation journal = the formal name for the "back stack".
    private readonly Stack<ViewModels.ViewModelBase> _journal = new();

    public ViewModels.ViewModelBase? Current { get; private set; }

    public event EventHandler<ViewModels.ViewModelBase>? CurrentViewModelChanged;

    public void NavigateTo(ViewModels.ViewModelBase viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (ReferenceEquals(Current, viewModel))
        {
            return;
        }

        if (Current is not null)
        {
            _journal.Push(Current);
        }

        Current = viewModel;
        CurrentViewModelChanged?.Invoke(this, viewModel);
    }

    public bool GoBack()
    {
        if (_journal.Count == 0)
        {
            return false;
        }

        Current = _journal.Pop();
        CurrentViewModelChanged?.Invoke(this, Current);
        return true;
    }
}
