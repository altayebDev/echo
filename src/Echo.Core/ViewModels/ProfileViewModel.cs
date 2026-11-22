namespace Echo.Core.ViewModels;

public sealed class ProfileViewModel : ViewModelBase
{
    public override string Title => "Profile";
    public string Hint => "No hearing profile yet. The audiogram editor arrives in Phase 3.";
}
