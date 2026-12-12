using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Xunit;

namespace Echo.Core.Tests.Audio;

public class AudioPipelineTests
{
    [Fact]
    public async Task Pipeline_carries_frames_from_source_to_sink_in_order()
    {
        var data = Enumerable.Range(1, 256).Select(i => (short)i).ToArray();
        var sink = new FakeSink();
        var source = new FakeSource(data, sink);   // source paces itself against the sink
        using var pipeline = new AudioPipeline(source, sink, AudioFormat.Mono16Bit48k,
            burstFrames: 32, ringCapacity: 64);

        pipeline.Start();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.ReceivedCount < data.Length && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        pipeline.Stop();

        Assert.True(sink.ReceivedCount == data.Length,
            $"sink received {sink.ReceivedCount}/{data.Length} frames; " +
            $"source delivered {source.Delivered}; metrics: {pipeline.Metrics}; " +
            $"state: {pipeline.State}; last error: {pipeline.LastError?.Message ?? "none"}");

        Assert.Equal(data, sink.Snapshot());
        Assert.Equal(data.Length, pipeline.Metrics.FramesProcessed);
        Assert.Equal(EngineState.Stopped, pipeline.State);
    }

    [Fact]
    public void Start_failure_transitions_to_Failed()
    {
        using var pipeline = new AudioPipeline(
            new ThrowingSource(), new FakeSink(), AudioFormat.Mono16Bit48k);

        pipeline.Start();

        Assert.Equal(EngineState.Failed, pipeline.State);
        Assert.NotNull(pipeline.LastError);
    }

    [Fact]
    public void Restarting_from_Failed_clears_the_last_error()
    {
        var source = new RecoverableSource();
        using var pipeline = new AudioPipeline(source, new FakeSink(), AudioFormat.Mono16Bit48k);

        pipeline.Start();
        Assert.Equal(EngineState.Failed, pipeline.State);
        Assert.NotNull(pipeline.LastError);

        source.Recover();
        pipeline.Start();   // fresh attempt straight from Failed — no Stop() in between

        Assert.Equal(EngineState.Running, pipeline.State);
        Assert.Null(pipeline.LastError);   // the stale banner must not survive the retry

        pipeline.Stop();
        Assert.Equal(EngineState.Stopped, pipeline.State);
    }
}

/// <summary>
/// Paces itself against actual consumption (backpressure) instead of a wall clock:
/// it never sits more than Headroom frames ahead of what the sink has written.
/// A real driver paces you the same way — its small hardware buffer overruns if the
/// consumer doesn't drain it. Headroom &lt; ring capacity means the ring can never
/// overflow, so the test is deterministic: zero drops by construction.
/// </summary>
internal sealed class FakeSource(short[] data, FakeSink sink) : IMicrophoneSource
{
    private const int Headroom = 48;   // strictly less than ringCapacity (64)
    private int _pos;
    public AudioFormat Format { get; } = AudioFormat.Mono16Bit48k;

    /// <summary>Frames handed to the capture thread so far — diagnostic for test failures.</summary>
    public int Delivered => _pos;

    public void Start() { }
    public void Stop() { }

    public int Read(short[] buffer, int frames, int timeoutMs)
    {
        int remaining = data.Length - _pos;
        if (remaining <= 0) { Thread.Sleep(1); return 0; }       // source exhausted

        int gap = _pos - sink.WrittenFrames;                     // frames in flight
        int budget = Headroom - gap;                             // what we may deliver now
        if (budget <= 0) { Thread.Sleep(1); return 0; }          // consumer fell behind — wait

        int n = Math.Min(Math.Min(frames, remaining), budget);
        Array.Copy(data, _pos, buffer, 0, n);
        _pos += n;
        return n;
    }
}

internal sealed class FakeSink : IHeadsetSink
{
    private readonly List<short> _received = new();
    private int _written;
    public AudioFormat Format { get; } = AudioFormat.Mono16Bit48k;
    public void Start() { }
    public void Stop() { }
    public void Write(short[] buffer, int frames)
    {
        lock (_received)
        {
            for (int i = 0; i < frames; i++) _received.Add(buffer[i]);
            _written += frames;
        }
    }
    public int WrittenFrames { get { lock (_received) return _written; } }
    public int ReceivedCount { get { lock (_received) return _received.Count; } }
    public short[] Snapshot() { lock (_received) return _received.ToArray(); }
}

internal sealed class ThrowingSource : IMicrophoneSource
{
    public AudioFormat Format { get; } = AudioFormat.Mono16Bit48k;
    public void Start() => throw new InvalidOperationException("simulated device open failure");
    public void Stop() { }
    public int Read(short[] buffer, int frames, int timeoutMs) => 0;
}

/// <summary>Starts like a Bluetooth SCO link that never comes up, until Recover()
/// simulates the headset finally connecting (e.g. the user paired it and retries).</summary>
internal sealed class RecoverableSource : IMicrophoneSource
{
    private volatile bool _recovered;
    public AudioFormat Format { get; } = AudioFormat.Mono16Bit48k;
    public void Recover() => _recovered = true;
    public void Stop() { }
    public void Start()
    {
        if (!_recovered)
            throw new InvalidOperationException(
                "Bluetooth SCO link did not come up within 4 s (simulated).");
    }
    public int Read(short[] buffer, int frames, int timeoutMs) => 0;
}
