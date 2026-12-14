// src/Echo.Core/Audiometry/AmbientAutoSwitchService.cs
using System.ComponentModel;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;
using Echo.Core.ViewModels;

namespace Echo.Core.Audiometry;

/// <summary>
/// Phase 5.1 ambient auto-switching, decision half: watches the
/// <see cref="AmbientClassifierStage"/>'s scene and activates the scene's
/// EQ profile — Loud → the loud-scene target, Quiet → the quiet-scene
/// target. The targets are the user's choice (Patch 16): any two profiles
/// can be assigned as the everyday/party pair from Settings
/// (<see cref="QuietProfileId"/> / <see cref="LoudProfileId"/>, persisted);
/// with no assignment the generated "Everyday -auto" / "Party -auto" pair
/// is used, exactly as 5.1 shipped.
///
/// Switching goes through the normal <see cref="IEqProfileStore.Save"/> path,
/// so the single-active invariant, <see cref="EqProfileService.ApplyActiveToEngine"/>,
/// the EQ page and the editor all see exactly what a manual activation would
/// have done. Three rules keep it polite:
///
/// 1. Manual override wins — activating a profile that is NOT one of the two
///    scene targets turns auto-switching off, and the preference persists.
///    The app never overrides a sound the user chose on purpose. Activating
///    one of the assigned targets (or an unassigned "-auto") is always fine
///    and keeps auto-switching on — it is the same sound the switch itself
///    would pick.
/// 2. The editor's live preview is never stomped — while it holds the engine
///    the pending scene is parked and applied the moment the preview ends.
/// 3. Off by default; the flag lives on <see cref="IViewOptions"/> so it
///    survives a restart. At startup the service never switches — it only
///    follows scene changes once enabled.
///
/// If the resolved target is missing (Settings "Delete auto profiles", or an
/// assigned profile was deleted), it is regenerated/falls back — derived data
/// can always come back. <see cref="StateChanged"/> lets the Home chip and the
/// Settings card reflect scene/active/enabled changes without polling.
///
/// The editor's preview state reaches this service through the dependency-free
/// <see cref="EqPreviewGate"/> — never through the editor ViewModel, which
/// transitively needs <see cref="SettingsViewModel"/>, which needs this
/// service: resolving both at startup used to close a DI cycle and crash the
/// app on the splash screen (Patch 9).
/// </summary>
public sealed class AmbientAutoSwitchService : IDisposable
{
    private readonly IEqProfileStore _store;
    private readonly IViewOptions _viewOptions;
    private readonly EqProfileService _eqService;
    private readonly AmbientClassifierStage? _classifier;
    private readonly EqPreviewGate? _previewGate;
    private readonly SynchronizationContext? _uiContext;

    private AmbientScene _scene = AmbientScene.Quiet;
    private AmbientScene? _pendingScene;   // deferred while the editor's preview holds the engine
    private bool _initialized;
    private bool _switching;   // suppresses the manual-override rule while we move the active spot

    public AmbientAutoSwitchService(
        IEqProfileStore store,
        IViewOptions viewOptions,
        EqProfileService eqService,
        AmbientClassifierStage? classifier = null,
        EqPreviewGate? previewGate = null,
        SynchronizationContext? uiContext = null)
    {
        _store = store;
        _viewOptions = viewOptions;
        _eqService = eqService;
        _classifier = classifier;
        _previewGate = previewGate;
        // The heads build this service from the composition root on the UI
        // thread, where the current context IS the UI context — capture it so
        // classifier events (raised on the AUDIO thread) marshal their store
        // writes and UI-facing notifications onto the UI thread. Tests run
        // without a context and call everything directly, which is fine.
        _uiContext = uiContext ?? SynchronizationContext.Current;
    }

    public void Dispose()
    {
        if (_classifier is not null) _classifier.SceneChanged -= OnSceneChanged;
        if (_previewGate is not null) _previewGate.Changed -= OnPreviewChanged;
        _store.Changed -= OnStoreChanged;
    }

    /// <summary>Raised (marshalled to the UI thread) whenever anything visible
    /// changed: scene, enabled flag or the active profile.</summary>
    public event EventHandler? StateChanged;

    /// <summary>Whether ambient switching is on. The setter persists the
    /// preference; turning it off also drops any pending scene switch.</summary>
    public bool IsEnabled
    {
        get => _viewOptions.AmbientAutoSwitchEnabled;
        set
        {
            if (value == _viewOptions.AmbientAutoSwitchEnabled) return;
            _viewOptions.AmbientAutoSwitchEnabled = value;
            if (!value) _pendingScene = null;
            RaiseStateChanged();
        }
    }

    /// <summary>The profile auto-switch activates in quiet scenes. Null (the
    /// default) = the generated "Everyday -auto". Writes through to
    /// <see cref="IViewOptions.EverydaySceneProfileId"/> so it survives a
    /// restart.</summary>
    public Guid? QuietProfileId
    {
        get => _viewOptions.EverydaySceneProfileId;
        set
        {
            if (value == _viewOptions.EverydaySceneProfileId) return;
            _viewOptions.EverydaySceneProfileId = value;
            RaiseStateChanged();
        }
    }

    /// <summary>The profile auto-switch activates in loud scenes. Null (the
    /// default) = the generated "Party -auto". Writes through to
    /// <see cref="IViewOptions.PartySceneProfileId"/> so it survives a
    /// restart.</summary>
    public Guid? LoudProfileId
    {
        get => _viewOptions.PartySceneProfileId;
        set
        {
            if (value == _viewOptions.PartySceneProfileId) return;
            _viewOptions.PartySceneProfileId = value;
            RaiseStateChanged();
        }
    }

    /// <summary>The last scene the classifier reported (Quiet until proven loud).</summary>
    public AmbientScene Scene => _scene;

    /// <summary>"quiet" / "loud" — the chip's scene word.</summary>
    public string SceneLabel => _scene == AmbientScene.Loud ? "loud" : "quiet";

    /// <summary>Name of the currently active profile (null when none is).</summary>
    public string? ActiveProfileName => _store.LoadAll().FirstOrDefault(p => p.IsActive)?.Name;

    /// <summary>Subscribes the classifier, the EQ editor's preview gate and
    /// the profile store. Runs once from the composition root, AFTER
    /// <see cref="EqProfileService.Initialize"/> so the autos already exist.</summary>
    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        if (_classifier is not null) _classifier.SceneChanged += OnSceneChanged;
        if (_previewGate is not null) _previewGate.Changed += OnPreviewChanged;
        _store.Changed += OnStoreChanged;

        _scene = _classifier?.CurrentScene ?? AmbientScene.Quiet;
        RaiseStateChanged();
    }

    private void OnSceneChanged(object? sender, AmbientSceneChange e)
    {
        // The classifier raises on the audio thread; all decisions below run
        // on the UI context (store writes and ViewModel state are UI-owned).
        if (SynchronizationContext.Current == _uiContext || _uiContext is null)
        {
            HandleScene(e.NewScene);
        }
        else
        {
            _uiContext.Post(_ => HandleScene(e.NewScene), null);
        }
    }

    private void HandleScene(AmbientScene scene)
    {
        _scene = scene;

        if (!IsEnabled)
        {
            RaiseStateChanged();
            return;
        }

        if (_previewGate is { IsPreviewing: true })
        {
            _pendingScene = scene;   // never stomp a live preview; applied on release
            return;
        }

        ActivateFor(scene);
    }

    /// <summary>The profile this scene should sound like: the user's assigned
    /// profile when the assignment still exists, otherwise the generated
    /// "-auto" for the scene (Everyday for quiet, Party for loud).</summary>
    public EqProfile? ResolveTarget(AmbientScene scene)
    {
        Guid? assigned = scene == AmbientScene.Loud
            ? _viewOptions.PartySceneProfileId
            : _viewOptions.EverydaySceneProfileId;

        IReadOnlyList<EqProfile> profiles = _store.LoadAll();

        if (assigned is Guid id)
        {
            EqProfile? match = profiles.FirstOrDefault(p => p.Id == id);
            if (match is not null) return match;   // the user's pick, by identity
        }

        // No (or dangling) assignment — the generated pair, by name.
        string fallbackName = scene == AmbientScene.Loud
            ? EqProfileService.PartyAutoName
            : EqProfileService.EverydayAutoName;
        return profiles.FirstOrDefault(p => p.IsAuto && p.Name == fallbackName);
    }

    /// <summary>Activates the scene's target profile. When nothing resolves
    /// (both the assignment and the named auto are gone) the autos are
    /// regenerated first — derived data can always come back.</summary>
    private void ActivateFor(AmbientScene scene)
    {
        // Every store event we cause below (regeneration keeps a user profile
        // active for a moment, then we move the active spot) must not trip
        // the manual-override rule — the switch is not the user's doing.
        _switching = true;
        try
        {
            IReadOnlyList<EqProfile> profiles = _store.LoadAll();

            EqProfile? active = profiles.FirstOrDefault(p => p.IsActive);
            EqProfile? target = ResolveTarget(scene);

            if (target is null)
            {
                _eqService.RegenerateAutos();   // recreates the named autos
                target = ResolveTarget(scene);
            }

            if (target is null || (active is not null && active.Id == target.Id))
            {
                return;   // nothing to resolve to, or already the right sound
            }

            target.IsActive = true;    // Save enforces the single-active invariant
            _store.Save(target);       // Changed → ApplyActiveToEngine makes it audible
        }
        finally
        {
            _switching = false;
        }

        RaiseStateChanged();   // the suppressed intermediate events settle here
    }

    private void OnPreviewChanged(object? sender, EventArgs e)
    {
        // Preview released: apply whatever scene change was parked behind it.
        if (_previewGate is { IsPreviewing: false } && _pendingScene is not null)
        {
            AmbientScene pending = _pendingScene.Value;
            _pendingScene = null;
            if (IsEnabled) ActivateFor(pending);
            else RaiseStateChanged();
        }
    }

    private void OnStoreChanged(object? sender, EventArgs e)
    {
        if (SynchronizationContext.Current == _uiContext || _uiContext is null)
        {
            HandleStoreChanged();
        }
        else
        {
            _uiContext.Post(_ => HandleStoreChanged(), null);
        }
    }

    private void HandleStoreChanged()
    {
        // Rule 1: a profile taking (or holding) the active spot that is NOT
        // one of the two scene targets disables auto-switching for good —
        // persisted, so it survives restarts. Our own activations always
        // target a resolved scene profile and never land here; _switching
        // covers the transient moment inside ActivateFor. Activating an
        // assigned target (user profile or "-auto") is the same sound the
        // switch itself would pick, so it keeps the feature on (Patch 16).
        if (_switching) return;

        EqProfile? active = _store.LoadAll().FirstOrDefault(p => p.IsActive);
        if (active is not null && IsEnabled)
        {
            bool isSceneTarget = active.Id == ResolveTarget(AmbientScene.Quiet)?.Id
                              || active.Id == ResolveTarget(AmbientScene.Loud)?.Id;
            if (!isSceneTarget)
            {
                _viewOptions.AmbientAutoSwitchEnabled = false;
                _pendingScene = null;
            }
        }

        RaiseStateChanged();
    }

    private void RaiseStateChanged()
    {
        if (SynchronizationContext.Current == _uiContext || _uiContext is null)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _uiContext.Post(_ => StateChanged?.Invoke(this, EventArgs.Empty), null);
        }
    }
}
