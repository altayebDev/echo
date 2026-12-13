// src/Echo.Core/Audiometry/AmbientAutoSwitchService.cs
using System.ComponentModel;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;
using Echo.Core.ViewModels;

namespace Echo.Core.Audiometry;

/// <summary>
/// Phase 5.1 ambient auto-switching, decision half: watches the
/// <see cref="AmbientClassifierStage"/>'s scene and activates the matching
/// auto EQ profile — Loud → <see cref="EqProfileService.PartyAutoName"/>,
/// Quiet → <see cref="EqProfileService.EverydayAutoName"/>.
///
/// Switching goes through the normal <see cref="IEqProfileStore.Save"/> path,
/// so the single-active invariant, <see cref="EqProfileService.ApplyActiveToEngine"/>,
/// the EQ page and the editor all see exactly what a manual activation would
/// have done. Three rules keep it polite:
///
/// 1. Manual override wins — activating a *user* profile (EQ page or editor
///    save) turns auto-switching off, and the preference persists. The app
///    never overrides a sound the user chose on purpose. Hand-activating an
///    auto profile is always fine and keeps auto-switching on.
/// 2. The editor's live preview is never stomped — while it holds the engine
///    the pending scene is parked and applied the moment the preview ends.
/// 3. Off by default; the flag lives on <see cref="IViewOptions"/> so it
///    survives a restart. At startup the service never switches — it only
///    follows scene changes once enabled.
///
/// If the target auto profile is missing (Settings "Delete auto profiles"),
/// it is regenerated first, then activated — derived data can always come
/// back. <see cref="StateChanged"/> lets the Home chip and the Settings card
/// reflect scene/active/enabled changes without polling.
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

    /// <summary>Activates the scene's auto profile, regenerating the autos
    /// first when the target one is missing (self-healing after a delete).</summary>
    private void ActivateFor(AmbientScene scene)
    {
        // Every store event we cause below (regeneration keeps a user profile
        // active for a moment, then we move the active spot) must not trip
        // the manual-override rule — the switch is not the user's doing.
        _switching = true;
        try
        {
            string targetName = scene == AmbientScene.Loud
                ? EqProfileService.PartyAutoName
                : EqProfileService.EverydayAutoName;

            IReadOnlyList<EqProfile> profiles = _store.LoadAll();

            EqProfile? active = profiles.FirstOrDefault(p => p.IsActive);
            if (active is not null && active.IsAuto && active.Name == targetName)
            {
                return;   // already the right sound — nothing to move
            }

            if (!profiles.Any(p => p.IsAuto && p.Name == targetName))
            {
                _eqService.RegenerateAutos();   // recreates both autos, preserving the active flag
                profiles = _store.LoadAll();
            }

            EqProfile? target = profiles.FirstOrDefault(p => p.IsAuto && p.Name == targetName);
            if (target is null)
            {
                return;   // no audiograms to regenerate from — stay where we are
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
        // Rule 1: a user profile taking (or holding) the active spot disables
        // auto-switching for good — persisted, so it survives restarts. Our
        // own activations always target auto profiles and never land here;
        // _switching covers the transient moment inside ActivateFor.
        if (_switching) return;

        EqProfile? active = _store.LoadAll().FirstOrDefault(p => p.IsActive);
        if (active is not null && !active.IsAuto && IsEnabled)
        {
            _viewOptions.AmbientAutoSwitchEnabled = false;
            _pendingScene = null;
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
