namespace Echo.Core.Audio.Pipeline;

/// <summary>Lifecycle of the duplex engine. HomeViewModel surfaces this as EngineStatus in Milestone 2.4.</summary>
public enum EngineState { Stopped, Starting, Running, Stopping, Failed }

/// <summary>Immutable snapshot of counters (read via Interlocked so cross-thread reads are atomic).</summary>
public sealed record PipelineMetrics(long FramesProcessed, long RingOverruns, long RingUnderruns);

/// <summary>Port: the duplex engine the UI talks to. AudioPipeline is the implementation.</summary>
public interface IAudioEngine
{
    EngineState State { get; }
    PipelineMetrics Metrics { get; }

    /// <summary>The failure of the most recent attempt, if any. Cleared at the
    /// start of every fresh Start() — including a restart straight from Failed —
    /// so the UI banner never shows a stale failure from an earlier attempt.</summary>
    Exception? LastError { get; }

    event EventHandler? StateChanged;
    void Start();
    void Stop();
}
