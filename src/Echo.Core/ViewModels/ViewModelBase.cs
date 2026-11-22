using CommunityToolkit.Mvvm.ComponentModel;

namespace Echo.Core.ViewModels;

public abstract class ViewModelBase : ObservableObject
{
    /// <summary>Human-readable page title, shown in the top app bar.</summary>
    public abstract string Title { get; }
}
