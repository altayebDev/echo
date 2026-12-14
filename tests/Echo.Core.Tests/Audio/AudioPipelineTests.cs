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

    [Fact]
    public async Task Pipeline_pre_rolls_real_audio_before_the_first_write()
    {
        const int burst = 32, ring = 256, prime = 128;
        var data = Enumerable.Range(1, 256).Select(i => (short)i).ToArray();
        var sink = new RecordingSink();
        // 4 bursts × 10 ms are needed before the ring holds `prime` frames —
        // like a real mic running on its own clock.
        var source = new TimedSource(data, burst, delayMs: 10);
        using var pipeline = new AudioPipeline(source, sink, AudioFormat.Mono16Bit48k,
            burstFrames: burst, ringCapacity: ring, primeFrames: prime);

        var startedAt = DateTime.UtcNow;
        pipeline.Start();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.WrittenFrames < data.Length && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        pipeline.Stop();

        var writes = sink.Writes;
        Assert.True(writes.Length > 0, "sink never received audio");

        // Pre-roll held playback until ~prime frames had accumulated (4 bursts
        // ≈ 40 ms), then the first writes sprinted onto the fed track.
        var firstWrite = writes[0].at;
        Assert.True((firstWrite - startedAt).TotalMilliseconds >= 25,
            $"first write happened after only {(firstWrite - startedAt).TotalMilliseconds:F0} ms — pre-roll ignored");

        var sprint = writes.TakeWhile(w => (w.at - firstWrite).TotalMilliseconds <= 50)
                           .Sum(w => (long)w.frames);
        Assert.True(sprint >= prime,
            $"writes within the first 50 ms summed to {sprint} frames — pre-roll did not feed the track");

        // Delivery stays in order and complete (ring 256 ≥ data 256 → no drops).
        Assert.True(sink.WrittenFrames == data.Length,
            $"sink received {sink.WrittenFrames}/{data.Length}; metrics: {pipeline.Metrics}");
        Assert.Equal(data, sink.Snapshot());
    }

    [Fact]
    public async Task Headroom_controller_refills_after_a_sink_underrun()
    {
        var data = Enumerable.Range(1, 512).Select(i => (short)i).ToArray();
        var lines = new List<string>();
        var sink = new ConsumingTelemetrySink();   // reports level 0 always → controller keeps topping up
        var source = new TimedSource(data, burstFrames: 64, delayMs: 5);
        using var pipeline = new AudioPipeline(source, sink, AudioFormat.Mono16Bit48k,
            burstFrames: 64, ringCapacity: 1024, primeFrames: 256,
            paceLogSeconds: 0, diagnosticLog: lines.Add);

        pipeline.Start();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.WrittenFrames < data.Length && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        pipeline.Stop();

        Assert.True(sink.WrittenFrames >= data.Length,
            $"sink received {sink.WrittenFrames}/{data.Length}; metrics: {pipeline.Metrics}");
        Assert.Contains(lines, l => l.Contains("sink underrun detected"));
    }

    [Fact]
    public async Task Pipeline_logs_pace_lines_and_stop_metrics()
    {
        var data = Enumerable.Range(1, 512).Select(i => (short)i).ToArray();
        var lines = new List<string>();
        var sink = new RecordingSink();
        var source = new TimedSource(data, burstFrames: 64, delayMs: 10);
        using var pipeline = new AudioPipeline(source, sink, AudioFormat.Mono16Bit48k,
            burstFrames: 64, ringCapacity: 1024, primeFrames: 128,
            paceLogSeconds: 0.05, diagnosticLog: lines.Add);

        pipeline.Start();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.WrittenFrames < data.Length && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        pipeline.Stop();

        Assert.Contains(lines, l => l.Contains("pipeline pace"));
        Assert.Contains(lines, l => l.Contains("pipeline stopped") && l.Contains("ring overruns"));
    }
}

/// <summary>Reports a device underrun after its first Write and consumes every
/// frame on Write, so its estimated level is permanently zero. The headroom
/// controller must respond by continuously moving ring data ahead of the play
/// clock instead of ever settling into just-in-time pacing.</summary>
internal sealed class ConsumingTelemetrySink : IHeadsetSink, ISinkTelemetry
{
    private readonly object _gate = new();
    private int _written;
    private int _writeCount;
    private int _underruns;

    public AudioFormat Format { get; } = AudioFormat.Mono16Bit48k;

    public int UnderrunCount { get { lock (_gate) return _underruns; } }
    public int BufferFrames => 4096;
    public int EstimatedBufferedFrames => 0;   // consumed on write, always dry

    public int WrittenFrames { get { lock (_gate) return _written; } }

    public void Start() { }
    public void Stop() { }

    public void Write(short[] buffer, int frames)
    {
        lock (_gate)
        {
            _written += frames;
            _writeCount++;
            if (_writeCount >= 1 && _underruns == 0) _underruns = 1;
        }
    }
}

/// <summary>Delivers its data in fixed-size bursts at a fixed cadence — a stand-in
/// for a mic that runs on its own clock and pays no attention to the consumer.</summary>
internal sealed class TimedSource(short[] data, int burstFrames, int delayMs) : IMicrophoneSource
{
    private int _pos;
    public AudioFormat Format { get; } = AudioFormat.Mono16Bit48k;

    public void Start() { }
    public void Stop() { }

    public int Read(short[] buffer, int frames, int timeoutMs)
    {
        if (_pos >= data.Length) { Thread.Sleep(1); return 0; }

        int n = Math.Min(Math.Min(frames, data.Length - _pos), burstFrames);
        Array.Copy(data, _pos, buffer, 0, n);
        _pos += n;
        Thread.Sleep(delayMs);   // the capture clock
        return n;
    }
}

/// <summary>Records every Write with its timestamp so tests can assert on the
/// pre-roll sprint and pacing behaviour.</summary>
internal sealed class RecordingSink : IHeadsetSink
{
    private readonly List<(DateTime at, int frames)> _writes = [];
    private readonly List<short> _received = [];
    private readonly object _gate = new();

    public AudioFormat Format { get; } = AudioFormat.Mono16Bit48k;
    public void Start() { }
    public void Stop() { }

    public void Write(short[] buffer, int frames)
    {
        lock (_gate)
        {
            _writes.Add((DateTime.UtcNow, frames));
            for (int i = 0; i < frames; i++) _received.Add(buffer[i]);
        }
    }

    public (DateTime at, int frames)[] Writes { get { lock (_gate) return [.. _writes]; } }
    public int WrittenFrames { get { lock (_gate) return _received.Count; } }
    public short[] Snapshot() { lock (_gate) return [.. _received]; }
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
