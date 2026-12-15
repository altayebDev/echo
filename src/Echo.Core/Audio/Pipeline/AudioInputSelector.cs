// src/Echo.Core/Audio/Pipeline/AudioInputSelector.cs
namespace Echo.Core.Audio.Pipeline;

/// <summary>What the pipeline captures. Phase 5.3 adds SystemAudio — the
/// desktop's WASAPI loopback — as the second input next to the microphone.</summary>
public enum AudioInputMode { Microphone, SystemAudio }

/// <summary>
/// Optional stage capability: clear filter and envelope state without touching
/// parameters (band gains, thresholds, time constants). The input selector
/// calls it when the active pipeline changes, so the shared stage singletons
/// never carry a microphone-shaped filter memory into a loopback burst or the
/// other way round. A stage without ResetState (the master GainStage is
/// parameter-only) simply does not implement this.
/// </summary>
public interface IResettableStage
{
    void ResetState();
}

/// <summary>
/// Phase 5.3: the desktop input selector — the one IAudioEngine the UI talks
/// to. Two AudioPipeline instances (microphone capture, WASAPI system-audio
/// loopback) share the stage singletons and the sink; the selector makes them
/// mutually exclusive and presents the active one as the engine:
/// switching stops the running pipeline first (same guard pattern the latency
/// probe uses), resets the shared stages' filter state — EQ gains, thresholds
/// and time constants survive, biquad memory and envelopes do not — and starts
/// the other one. When the engine is stopped the switch only steers which
/// pipeline the next Start() picks.
///
/// On heads without a loopback source (Android) the selector is built with a
/// null system-audio pipeline: HasSystemAudio is false, the Home input card
/// hides itself, and SwitchTo(SystemAudio) is a safe no-op.
/// Start()/Stop()/State/Metrics/LastError forward to the active pipeline;
/// StateChanged re-fires only for the active one, so the UI never sees a
/// stopped pipeline's stale transition.
/// </summary>
public sealed class AudioInputSelector : IAudioEngine
{
    private readonly AudioPipeline _microphone;
    private readonly AudioPipeline? _systemAudio;
    private readonly IAudioStage[] _stages;
    private readonly object _gate = new();

    private AudioInputMode _mode = AudioInputMode.Microphone;

    public AudioInputSelector(AudioPipeline microphone, AudioPipeline? systemAudio, IAudioStage[] stages)
    {
        _microphone = microphone;
        _systemAudio = systemAudio;
        _stages = stages;

        _microphone.StateChanged += (_, _) => ForwardState(_microphone);
        if (_systemAudio is not null) _systemAudio.StateChanged += (_, _) => ForwardState(_systemAudio);
    }

    /// <summary>The input the next Start() will capture. Always Microphone on
    /// heads without loopback.</summary>
    public AudioInputMode Mode { get { lock (_gate) return _mode; } }

    /// <summary>False on heads that never registered a system-audio pipeline —
    /// the Home input card keys its visibility on this.</summary>
    public bool HasSystemAudio => _systemAudio is not null;

    /// <summary>Raised after the mode actually changed (switch applied or
    /// rejected no-op finished). The ViewModel re-reads Mode here.</summary>
    public event EventHandler<AudioInputMode>? ModeChanged;

    private AudioPipeline Active { get { lock (_gate) return _mode == AudioInputMode.SystemAudio ? _systemAudio! : _microphone; } }

    /// <summary>Switches the input. While the engine runs the active pipeline
    /// is stopped first — mutual exclusion is the selector's job, the pipelines
    /// themselves never contend for the shared sink — the shared stages get
    /// their filter state cleared, and the target pipeline starts immediately,
    /// so the amplified audio follows the selector without a manual
    /// stop/start. While stopped, the switch only steers the next Start().
    /// Switching to the same mode is a no-op; switching to SystemAudio on a
    /// head without loopback keeps Microphone (the UI hides the option, this
    /// is the defensive backstop). Returns the mode actually applied.</summary>
    public AudioInputMode SwitchTo(AudioInputMode mode)
    {
        AudioPipeline? target = mode == AudioInputMode.SystemAudio ? _systemAudio : _microphone;
        if (target is null) return Mode;

        lock (_gate)
        {
            if (mode == _mode) return _mode;

            // Read the active pipeline BEFORE flipping the mode.
            AudioPipeline current = _mode == AudioInputMode.SystemAudio ? _systemAudio! : _microphone;
            bool wasRunning = current.State
                is EngineState.Starting or EngineState.Running or EngineState.Stopping;
            if (wasRunning) current.Stop();

            ResetStageFilterState();

            _mode = mode;
            if (wasRunning) target.Start();
        }

        ModeChanged?.Invoke(this, Mode);
        return Mode;
    }

    /// <summary>Clears every shared stage's filter and envelope memory.
    /// Parameters — band gains, compression threshold, limiter ceiling — are
    /// deliberate state and survive; biquad memory, envelopes, the classifier's
    /// scene window and the guard's notches belong to a sound that is no
    /// longer playing.</summary>
    private void ResetStageFilterState()
    {
        foreach (IAudioStage stage in _stages)
            (stage as IResettableStage)?.ResetState();
    }

    // ---- IAudioEngine: the active pipeline, verbatim ------------------------

    public EngineState State => Active.State;

    public PipelineMetrics Metrics => Active.Metrics;

    public Exception? LastError => Active.LastError;

    public event EventHandler? StateChanged;

    public void Start() => Active.Start();

    public void Stop() => Active.Stop();

    /// <summary>Re-fires StateChanged only for the pipeline that is active
    /// right now. Transitions from the pipeline that just lost the switch
    /// (its final Stopped lands before the mode flips) still forward — that is
    /// the one honest Stopped the UI should see between Running and the new
    /// pipeline's Starting.</summary>
    private void ForwardState(AudioPipeline source)
    {
        if (ReferenceEquals(source, Active)) StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
