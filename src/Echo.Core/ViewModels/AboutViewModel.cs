namespace Echo.Core.ViewModels;

public sealed class AboutViewModel : ViewModelBase
{
    public override string Title => "About";

    public string Version => "0.1.0 (Phase 5.1)";

    // Regulatory wording matters: we are a wellness/PSAP app, not a medical device.
    public string Disclaimer => "echo is a personal sound amplification product (PSAP) for practice " +
                                "purposes. It is not a medical device and does not replace a hearing aid " +
                                "or professional audiological care.";
}
