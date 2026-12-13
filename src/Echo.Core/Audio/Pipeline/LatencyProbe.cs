// src/Echo.Core/Audio/Pipeline/LatencyProbe.cs
using System.Diagnostics;

namespace Echo.Core.Audio.Pipeline;

/// <summary>One latency measurement. Reliable = enough clean pings with a tight
/// spread; Error carries the failure reason when the probe could not run.</summary>
public sealed record LatencyResult(
    int MedianMs,
    int MinMs,
    int MaxMs,
    int ValidPings,
    bool Reliable,
    string? Error = null);

/// <summary>Port: round-trip (mic → speaker) latency measurement. Echo.Core ships
/// the ping/correlate logic; the heads only supply the real ports.</summary>
public interface ILatencyProbe
{
    /// <summary>Runs a ~2 s measurement: five short sine pings through the speaker,
    /// microphone listens, per-ping arrival lag = round-trip latency. Throws
    /// nothing — failures come back as LatencyResult.Error.</summary>
    LatencyResult Measure();
}

/// <summary>
/// Phase 4.4 latency measurement. Tells the user how delayed the amplified
/// sound is relative to the room — on Bluetooth headsets this is typically
/// 150-300 ms, on wired/USB or speaker output tens of ms — which is the number
/// that decides whether the amplification feels in sync or echoes.
///
/// Method: play five Hann-windowed 1 kHz pings (8 ms) spaced 400 ms apart
/// through the sink while recording from the source; a sliding-RMS envelope of
/// the capture finds each ping's first arrival after its known sample start.
/// Every step is driven by SAMPLE positions, not wall-clock time, so the probe
/// is fully deterministic under fakes and immune to scheduling jitter: the
/// sink's blocking Write is the clock on real hardware, and the capture drain
/// runs between bursts and then flushes the tail.
///
/// Requires amplification to be STOPPED (Settings guards this) — the probe owns
/// the shared source/sink singletons while it runs.
/// </summary>
public sealed class LatencyProbe : ILatencyProbe
{
    public const int PingHz = 1000;
    public const int PingCycles = 8;
    public const int PingCount = 5;
    public const int PingSpacingMs = 400;
    public const int TailMs = 300;          // capture margin for late (Bluetooth) arrivals
    public const int MinLagMs = 2;          // skip electrical crosstalk: arrivals earlier than this are ignored
    public const int MaxLagMs = 300;        // upper search bound per ping
    public const int BurstFrames = 480;     // 10 ms at 48 kHz
    public const int SpreadToleranceMs = 20;
    public const int MinValidPings = 3;
    public const int WallClockBudgetSec = 15;

    private readonly IMicrophoneSource _source;
    private readonly IHeadsetSink _sink;
    private readonly int _fs;

    public LatencyProbe(IMicrophoneSource source, IHeadsetSink sink, AudioFormat format)
    {
        _source = source;
        _sink = sink;
        _fs = format.SampleRate;
    }

    public LatencyResult Measure()
    {
        try
        {
            return MeasureCore();
        }
        catch (Exception ex)
        {
            // A missing device, a revoked permission or a routing failure must
            // surface as text, not crash the Settings page.
            return new LatencyResult(0, 0, 0, 0, false, ex.Message);
        }
    }

    private LatencyResult MeasureCore()
    {
        int pingFrames = PingCycles * _fs / PingHz;                     // 8 cycles @ 1 kHz = 384 @ 48 kHz
        int spacingFrames = PingSpacingMs * _fs / 1000;
        int tailFrames = TailMs * _fs / 1000;
        int totalFrames = (PingCount - 1) * spacingFrames + pingFrames + tailFrames;
        int micFrames = totalFrames + _fs / 2;                          // 0.5 s safety margin

        // ---- build the stimulus (sample-position driven, no wall clock) ----
        short[] stimulus = new short[totalFrames];
        for (int k = 0; k < PingCount; k++)
        {
            int start = k * spacingFrames;
            for (int i = 0; i < pingFrames; i++)
            {
                double window = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (pingFrames - 1)));   // Hann
                double s = Math.Sin(2 * Math.PI * PingHz * i / (double)_fs) * window * 0.8;
                stimulus[start + i] = (short)Math.Round(s * 32767);
            }
        }

        short[] mic = new short[micFrames];
        int written = 0, captured = 0;
        long deadline = Stopwatch.GetTimestamp() + TimeSpan.FromSeconds(WallClockBudgetSec).Ticks;

        _sink.Start();
        try
        {
            _source.Start();
        }
        catch
        {
            try { _sink.Stop(); } catch { /* best-effort teardown */ }
            throw;
        }

        try
        {
            var burst = new short[BurstFrames];
            while (written < totalFrames && Stopwatch.GetTimestamp() < deadline)
            {
                int n = Math.Min(BurstFrames, totalFrames - written);
                Array.Copy(stimulus, written, burst, 0, n);
                _sink.Write(burst, n);                    // blocking: the sink is the clock
                written += n;
                captured += DrainMic(mic, captured, micFrames - captured, burst);
            }

            // Flush the tail so the last ping's (possibly late) arrival lands in the capture.
            while (captured < totalFrames && Stopwatch.GetTimestamp() < deadline)
                captured += DrainMic(mic, captured, micFrames - captured, burst);
        }
        finally
        {
            try { _source.Stop(); } catch { /* best-effort teardown */ }
            try { _sink.Stop(); } catch { /* best-effort teardown */ }
        }

        return Analyze(mic, captured, spacingFrames, pingFrames);
    }

    private int DrainMic(short[] dst, int dstOffset, int maxFrames, short[] tmp)
    {
        int want = Math.Min(BurstFrames, maxFrames);
        if (want <= 0) return 0;
        int n = _source.Read(tmp, want, 20);
        if (n <= 0) return 0;
        Array.Copy(tmp, 0, dst, dstOffset, n);
        return n;
    }

    private LatencyResult Analyze(short[] mic, int captured, int spacingFrames, int pingFrames)
    {
        int minLag = MinLagMs * _fs / 1000;
        int maxLag = MaxLagMs * _fs / 1000;
        int window = Math.Max(8, _fs / 400);            // ~2.5 ms sliding RMS window (keeps onset bias small)

        // Sliding-RMS envelope (O(n): add entering sample², drop leaving sample²).
        var env = new double[Math.Max(captured, 1)];
        double sumSq = 0;
        for (int i = 0; i < captured; i++)
        {
            double s = mic[i];
            sumSq += s * s;
            if (i >= window) sumSq -= mic[i - window] * (double)mic[i - window];
            env[i] = Math.Sqrt(sumSq / window);
        }

        // Background floor = median envelope (pings cover ~2% of the capture).
        var sorted = (double[])env.Clone();
        Array.Sort(sorted, 0, captured);
        float background = captured > 0 ? (float)sorted[captured / 2] : 0f;
        float threshold = Math.Max(background * 6f, 800f);   // absolute floor ≈ 0.024 FS

        var lags = new List<int>();
        for (int k = 0; k < PingCount; k++)
        {
            int start = k * spacingFrames;
            // The ping's onset arrives at start + L where L can be shorter than
            // the ping itself (fast direct path) — search from start + minLag so
            // only electrical crosstalk (< MinLagMs) is excluded.
            int from = start + minLag;
            int to = Math.Min(captured, start + maxLag);
            for (int i = Math.Max(from, 0); i < to; i++)
            {
                if (env[i] >= threshold)
                {
                    lags.Add((int)Math.Round((i - start) * 1000.0 / _fs));
                    break;
                }
            }
        }

        if (lags.Count == 0)
            return new LatencyResult(0, 0, 0, 0, false);

        lags.Sort();
        int median = lags[lags.Count / 2];
        int min = lags[0];
        int max = lags[^1];
        bool reliable = lags.Count >= MinValidPings && max - min <= SpreadToleranceMs;

        return new LatencyResult(median, min, max, lags.Count, reliable);
    }
}
