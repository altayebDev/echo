// src/Echo.Core/Settings/IViewOptions.cs
namespace Echo.Core.Settings;

/// <summary>User preferences that must survive an app restart. Phase 5 grows
/// this into the full settings surface; for now it carries the audiogram's
/// extended-frequency visibility (125 Hz / 3 kHz) and the Phase 5.1 ambient
/// auto-switch flag (off by default — switching EQ profiles on the user's
/// behalf is opt-in).</summary>
public interface IViewOptions
{
    bool ShowExtendedFrequencies { get; set; }

    /// <summary>Phase 5.1: follow the listening scene and switch between the
    /// auto EQ profiles (Everyday ↔ Party). Activation of a user profile
    /// clears this — a sound the user chose by hand is never overridden.</summary>
    bool AmbientAutoSwitchEnabled { get; set; }
}
