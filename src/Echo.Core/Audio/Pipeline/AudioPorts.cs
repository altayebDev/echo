using Echo.Core.Audio;

namespace Echo.Core.Audio.Pipeline;

/// <summary>Port: microphone capture in linear PCM. Adapters: AudioRecord (Android), PortAudio (desktop), fakes (tests).</summary>
public interface IMicrophoneSource
{
    AudioFormat Format { get; }

    /// <summary>Opens the device. Throws on failure — AudioPipeline turns that into EngineState.Failed.</summary>
    void Start();

    void Stop();

    /// <summary>Blocks up to timeoutMs; copies at most frames frames into buffer. Returns frames copied (0 = nothing yet).</summary>
    int Read(short[] buffer, int frames, int timeoutMs);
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
