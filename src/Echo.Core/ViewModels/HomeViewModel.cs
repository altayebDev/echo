namespace Echo.Core.ViewModels;

public sealed class HomeViewModel : ViewModelBase
{
    public override string Title => "Home";

    public string EngineStatus => "Offline — the duplex audio engine arrives in Phase 2.";

    public string Pipeline => "Microphone  →  audiogram EQ  →  headphones";
}
