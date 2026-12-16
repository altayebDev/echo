using Echo.Core.Audio;

namespace Echo.Core.Audio.Pipeline;

/// <summary>Port: microphone capture in linear PCM. Adapters: AudioRecord (Android), PortAudio (desktop), fakes (tests).</summary>
public interface IMicrophoneSource
{
    AudioFormat Format { get; }

    /// <summary>Opens the device. Throws on failure — AudioPipeline turns that into EngineState.Failed.</summary>
    void Start();

    void Stop();

    /// <summary>Blocks up to timeoutMs; copies at most frames into buffer. Returns frames copied (0 = nothing yet).</summary>
    int Read(short[] buffer, int frames, int timeoutMs);
}

/// <summary>
/// Optional port extension: capture delivery telemetry for the pace log.
/// Implemented by adapters that know the rate their device actually opened at
/// and can report the fraction of real time it delivers (Patch 28, device
/// report round: the Android SCO route — the eleventh report's Bluetooth
/// session starved the pipeline because the SCO link delivered ~73 % of real
/// time, and the pace line could only show the deficit, never its cause).
/// AudioPipeline appends a `mic` part to every pace line when the source
/// implements it; the desktop PortAudio source does not, keeping its logs
/// byte-identical.
/// </summary>
public interface IMicDeliveryTelemetry
{
    /// <summary>The capture-domain sample rate the device actually opened at (Hz).</summary>
    int CaptureRate { get; }

    /// <summary>Frames delivered over the window since the last query, as a
    /// fraction of real time (1.0 = exactly real time). Query-and-reset: the
    /// pipeline polls once per pace tick, so consecutive queries tile the
    /// session into consecutive windows. Zero frames in the window → 0.</summary>
    double DeliveryFactor();
}

/// <summary>
/// Port: headphone playback in linear PCM. Blocking Write provides back-pressure —
/// when the device buffer is full the caller is slowed, which is how the pipeline
/// absorbs clock drift between the mic's ADC and the headphone DAC.
/// </summary>
public interface IHeadsetSink
{
    AudioFormat Format { get; }

    void Start();

    void Stop();

    /// <summary>Submits frames; blocks while the device buffer is full.</summary>
    void Write(short[] buffer, int frames);
}

/// <summary>
/// Optional sink capability: playback-buffer telemetry for the pipeline's
/// headroom controller. The on-device logcat (patch 11 era) showed the sink
/// living in a just-in-time lockstep with zero sustained margin — any capture
/// cadence jitter burned the priming and the track then starved at every mix
/// cycle forever. With telemetry the process loop keeps a maintained level of
/// pre-rolled audio in the device buffer instead of feeding it sample-starved.
/// Sinks that cannot estimate their level simply do not implement this; the
/// pipeline then falls back to pure blocking-Write pacing.
/// </summary>
public interface ISinkTelemetry
{
    /// <summary>Playback buffer capacity in frames.</summary>
    int BufferFrames { get; }

    /// <summary>Underrun events reported by the device since Start.</summary>
    int UnderrunCount { get; }

    /// <summary>Best-effort estimate of frames currently buffered for playback.</summary>
    int EstimatedBufferedFrames { get; }
}

/// <summary>One in-place DSP link. Phase 2: passthrough only. Phase 4: biquad EQ chain + safety limiter.</summary>
public interface IAudioStage
{
    /// <summary>Processes frames in place, returns the resulting frame count.</summary>
    int Process(short[] buffer, int frames);
}

/// <summary>Identity stage — proves the chain plumbing without touching samples.</summary>
public sealed class PassthroughStage : IAudioStage
{
    public int Process(short[] buffer, int frames) => frames;
}
