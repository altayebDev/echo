// src/Echo.Core/Settings/IViewOptions.cs
namespace Echo.Core.Settings;

/// <summary>User preferences that must survive an app restart. Phase 5 grows
/// this into the full settings surface; for now it carries the audiogram's
/// extended-frequency visibility (125 Hz / 3 kHz), the Phase 5.1 ambient
/// auto-switch flag (off by default — switching EQ profiles on the user's
/// behalf is opt-in), and the two profiles the auto-switch uses per scene
/// (null = the generated "-auto" pair, the default).</summary>
public interface IViewOptions
{
    bool ShowExtendedFrequencies { get; set; }

    /// <summary>Phase 5.1: follow the listening scene and switch between the
    /// scene's quiet/loud EQ profiles. Activation of an unassigned user
    /// profile clears this — a sound the user chose by hand is never
    /// overridden; activating one of the two assigned scene profiles is
    /// exactly what the switch itself would do and keeps it running.</summary>
    bool AmbientAutoSwitchEnabled { get; set; }

    /// <summary>The profile auto-switch activates in quiet scenes (the
    /// "everyday" sound). Null = the generated "Everyday -auto". Persisted.</summary>
    Guid? EverydaySceneProfileId { get; set; }

    /// <summary>The profile auto-switch activates in loud scenes (the
    /// "party" sound). Null = the generated "Party -auto". Persisted.</summary>
    Guid? PartySceneProfileId { get; set; }
}
