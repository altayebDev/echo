// src/Echo.Core/Settings/IViewOptions.cs
namespace Echo.Core.Settings;

/// <summary>User display preferences that must survive an app restart.
/// Phase 5 will grow this into the full settings surface; for now it carries
/// the audiogram's extended-frequency visibility (125 Hz / 3 kHz).</summary>
public interface IViewOptions
{
    bool ShowExtendedFrequencies { get; set; }
}
