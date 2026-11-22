namespace Echo.Core.ViewModels;

public sealed class AudiogramViewModel : ViewModelBase
{
    public override string Title => "Audiogram";
    public string Hint => "Enter your hearing thresholds (dB HL) per ear at 125–8000 Hz — Phase 3.";
}
