// src/Echo.Core/ViewModels/EqPreviewGate.cs
using System;

namespace Echo.Core.ViewModels;

/// <summary>
/// Whether the EQ editor's live preview currently holds the sound — as a tiny
/// observable state holder with no dependencies of its own. The EQ editor
/// writes it (every <c>IsPreviewing</c> flip is mirrored here); the ambient
/// auto-switch service reads it and listens for releases so a scene switch is
/// parked while the preview runs and applied the moment it ends.
///
/// It exists so the service never has to reference the editor ViewModel
/// itself: the editor transitively needs <see cref="SettingsViewModel"/>,
/// which needs the service back — a dependency-injection cycle that threw
/// "a circular dependency was detected" before the first frame and closed the
/// app on the splash screen (Patch 9). One tiny class keeps the wiring
/// pointed the right way: UI state flows down into the decider, never back up.
/// </summary>
public sealed class EqPreviewGate
{
    private bool _isPreviewing;

    /// <summary>Raised whenever <see cref="IsPreviewing"/> flips. The editor
    /// only writes the gate from the UI thread, so subscribers run there too.</summary>
    public event EventHandler? Changed;

    /// <summary>True while the EQ editor's live preview holds the engine.</summary>
    public bool IsPreviewing
    {
        get => _isPreviewing;
        set
        {
            if (value == _isPreviewing) return;
            _isPreviewing = value;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
