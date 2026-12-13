// tests/Echo.Core.Tests/LatencyProbeTests.cs
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// Phase 4.4 latency probe. The fakes form a closed loop: the sink records what
/// was written, the source serves that recording shifted by a known delay — so
/// a 50 ms fake round trip must measure ≈ 50 ms. Silence, jitter and device
/// failures map onto the not-reliable / error contracts.
/// </summary>
public sealed class LatencyProbeTests
{
    private sealed class FakeLoopbackSink : IHeadsetSink
    {
        public List<short> Stream { get; } = [];
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public AudioFormat Format => AudioFormat.Mono16Bit48k;
        public void Start() => StartCount++;
        public void Stop() => StopCount++;
        public void Write(short[] buffer, int frames)
        {
            for (int i = 0; i < frames; i++) Stream.Add(buffer[i]);
        }
    }

    /// <summary>Serves the sink's recording delayed by DelayFrames — the fake mic.</summary>
    private sealed class FakeLoopbackSource : IMicrophoneSource
    {
        private readonly FakeLoopbackSink _sink;
        private readonly int _delayFrames;
        private readonly float _scale;
        private readonly Random _rng = new(7);
        private int _cursor;

        public FakeLoopbackSource(FakeLoopbackSink sink, int delayFrames, float scale = 0.4f)
        {
            _sink = sink;
            _delayFrames = delayFrames;
            _scale = scale;
        }

        public AudioFormat Format => AudioFormat.Mono16Bit48k;
        public void Start() { }
        public void Stop() { }

        public int Read(short[] buffer, int frames, int timeoutMs)
        {
            // Mic sample j exists once output sample j − delay has been written.
            int available = Math.Max(_sink.Stream.Count + _delayFrames - _cursor, 0);
            int n = Math.Min(frames, available);
            for (int i = 0; i < n; i++)
            {
                int j = _cursor + i;
                int src = j - _delayFrames;
                double s = src >= 0 && src < _sink.Stream.Count ? _sink.Stream[src] * _scale : 0;
                s += (_rng.NextDouble() - 0.5) * 60;   // mic self-noise, RMS ≈ 17
                buffer[i] = (short)Math.Clamp((int)Math.Round(s), short.MinValue, short.MaxValue);
            }

            _cursor += n;
            return n;
        }
    }

    /// <summary>Serves a prebuilt buffer (for silence and jitter scenarios).</summary>
    private sealed class FakeBufferSource : IMicrophoneSource
    {
        private readonly short[] _stream;
        private int _cursor;
        public FakeBufferSource(short[] stream) => _stream = stream;
        public AudioFormat Format => AudioFormat.Mono16Bit48k;
        public void Start() { }
        public void Stop() { }
        public int Read(short[] buffer, int frames, int timeoutMs)
        {
            int n = Math.Min(frames, _stream.Length - _cursor);
            if (n > 0) Array.Copy(_stream, _cursor, buffer, 0, n);
            _cursor += n;
            return n;
        }
    }

    private sealed class FakeThrowingSource : IMicrophoneSource
    {
        public AudioFormat Format => AudioFormat.Mono16Bit48k;
        public void Start() => throw new InvalidOperationException("no capture device");
        public void Stop() { }
        public int Read(short[] buffer, int frames, int timeoutMs) => 0;
    }

    private sealed class FakeNoopSink : IHeadsetSink
    {
        public AudioFormat Format => AudioFormat.Mono16Bit48k;
        public void Start() { }
        public void Stop() { }
        public void Write(short[] buffer, int frames) { }
    }

    /// <summary>Replicates the probe's stimulus geometry for prebuilt mic streams.</summary>
    private static void WritePing(short[] stream, int fs, int start, int delayFrames, float scale)
    {
        int pingFrames = LatencyProbe.PingCycles * fs / LatencyProbe.PingHz;
        for (int i = 0; i < pingFrames; i++)
        {
            double window = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (pingFrames - 1)));
            double s = Math.Sin(2 * Math.PI * LatencyProbe.PingHz * i / (double)fs) * window * scale;
            stream[start + delayFrames + i] =
                (short)Math.Clamp((int)Math.Round(stream[start + delayFrames + i] + s * 32767), short.MinValue, short.MaxValue);
        }
    }

    private static short[] BuildMic(int fs, int[]? perPingDelays, float scale = 0.4f)
    {
        int spacing = LatencyProbe.PingSpacingMs * fs / 1000;
        int pingFrames = LatencyProbe.PingCycles * fs / LatencyProbe.PingHz;
        int tail = LatencyProbe.TailMs * fs / 1000;
        int total = (LatencyProbe.PingCount - 1) * spacing + pingFrames + tail;
        var mic = new short[total + fs];
        for (int k = 0; k < LatencyProbe.PingCount; k++)
            WritePing(mic, fs, k * spacing, (perPingDelays ?? [0])[k], scale);
        return mic;
    }

    [Fact]
    public void A_known_delay_measures_as_that_delay()
    {
        var sink = new FakeLoopbackSink();
        var probe = new LatencyProbe(
            new FakeLoopbackSource(sink, delayFrames: 50 * 48),   // 50 ms round trip
            sink, AudioFormat.Mono16Bit48k);

        LatencyResult r = probe.Measure();

        Assert.Null(r.Error);
        Assert.True(r.Reliable);
        Assert.Equal(5, r.ValidPings);
        Assert.InRange(r.MedianMs, 47, 53);
        Assert.InRange(r.MinMs, 47, 53);
        Assert.InRange(r.MaxMs, 47, 53);
        Assert.Equal(1, sink.StartCount);
        Assert.Equal(1, sink.StopCount);   // clean teardown even on success
    }

    [Fact]
    public void Silent_microphone_reports_no_valid_pings()
    {
        int fs = AudioFormat.Mono16Bit48k.SampleRate;
        var probe = new LatencyProbe(
            new FakeBufferSource(new short[fs * 3]),   // 3 s of digital silence
            new FakeNoopSink(), AudioFormat.Mono16Bit48k);

        LatencyResult r = probe.Measure();

        Assert.Null(r.Error);
        Assert.False(r.Reliable);
        Assert.Equal(0, r.ValidPings);
        Assert.Equal(0, r.MedianMs);
    }

    [Fact]
    public void Scattered_arrivals_are_flagged_unreliable()
    {
        int fs = AudioFormat.Mono16Bit48k.SampleRate;
        var probe = new LatencyProbe(
            new FakeBufferSource(BuildMic(fs, [30 * 48, 55 * 48, 80 * 48, 105 * 48, 130 * 48])),
            new FakeNoopSink(), AudioFormat.Mono16Bit48k);

        LatencyResult r = probe.Measure();

        Assert.Null(r.Error);
        Assert.False(r.Reliable);          // 100 ms spread exceeds the 20 ms tolerance
        Assert.Equal(5, r.ValidPings);
        Assert.InRange(r.MinMs, 28, 32);   // ±2 ms: RMS-envelope crossing biases ~1 ms
        Assert.InRange(r.MaxMs, 128, 132);
    }

    [Fact]
    public void Every_ping_is_found_when_arrivals_are_consistent()
    {
        int fs = AudioFormat.Mono16Bit48k.SampleRate;
        var probe = new LatencyProbe(
            new FakeBufferSource(BuildMic(fs, [24 * 48, 24 * 48, 24 * 48, 24 * 48, 25 * 48])),
            new FakeNoopSink(), AudioFormat.Mono16Bit48k);

        LatencyResult r = probe.Measure();

        Assert.Null(r.Error);
        Assert.True(r.Reliable);
        Assert.Equal(5, r.ValidPings);
        Assert.InRange(r.MedianMs, 23, 26);   // ±2 ms: RMS-envelope crossing biases ~1 ms
    }

    [Fact]
    public void Device_failure_becomes_an_error_not_an_exception()
    {
        var probe = new LatencyProbe(
            new FakeThrowingSource(), new FakeNoopSink(), AudioFormat.Mono16Bit48k);

        LatencyResult r = probe.Measure();

        Assert.NotNull(r.Error);
        Assert.Contains("no capture device", r.Error);
        Assert.False(r.Reliable);
    }

    [Fact]
    public void Quiet_arrivals_below_the_threshold_floor_are_ignored()
    {
        int fs = AudioFormat.Mono16Bit48k.SampleRate;
        var probe = new LatencyProbe(
            new FakeBufferSource(BuildMic(fs, [0, 0, 0, 0, 0], scale: 0.005f)),   // far below the floor
            new FakeNoopSink(), AudioFormat.Mono16Bit48k);

        LatencyResult r = probe.Measure();

        Assert.Null(r.Error);
        Assert.False(r.Reliable);
        Assert.Equal(0, r.ValidPings);
    }
}
