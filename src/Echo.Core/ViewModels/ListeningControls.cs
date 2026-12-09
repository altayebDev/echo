namespace Echo.Core.ViewModels;

/// <summary>
/// Control-plane hooks that platform hosts (Bluetooth media buttons, etc.) can
/// invoke from non-UI threads. Assigned by the live HomeViewModel; hosts are
/// responsible for marshalling to the UI thread before invoking.
/// </summary>
public static class ListeningControls
{
    /// <summary>Toggles amplification start/stop. Set by HomeViewModel on construction.</summary>
    public static Action? ToggleListening { get; set; }
}
