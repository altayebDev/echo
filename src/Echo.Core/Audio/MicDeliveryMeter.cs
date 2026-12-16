// src/Echo.Core/Audio/MicDeliveryMeter.cs
using System.Diagnostics;

namespace Echo.Core.Audio;

/// <summary>
/// Rolling frame-delivery meter behind <c>IMicDeliveryTelemetry</c> — the
/// arithmetic that turns "frames the device handed us" into "fraction of
/// real time the link actually delivers". The capture thread adds every read;
/// the pipeline thread queries once per pace tick, and each query closes the
/// window it reads (the next window starts at that instant, so consecutive
/// queries tile the session without double-counting or skipping).
///
/// Why it is Core, not Android-only (patch 28, device report round): the
/// eleventh report's Bluetooth session starved at 70-73 % pace with 2097 sink
/// underruns, and logcat could only imply the cause from the deficit math.
/// With this meter the pace line says it outright —
/// `mic 5874/8000 fps (73%)` — and the next report diagnoses itself.
/// The clock is injectable so the factor arithmetic is testable without
/// sleeping a real second.
/// </summary>
public sealed class MicDeliveryMeter
{
    private readonly int _nominalRate;
    private readonly Func<long> _now;
    private readonly long _frequency;
    private long _frames;
    private long _windowStart;

    /// <summary>Real-clock meter for a device nominally delivering
    /// <paramref name="nominalRate"/> frames per second.</summary>
    public MicDeliveryMeter(int nominalRate)
        : this(nominalRate, Stopwatch.GetTimestamp, Stopwatch.Frequency)
    {
    }

    /// <summary>Test seam: a meter over an injected clock. <paramref name="now"/>
    /// returns timestamps in <paramref name="frequency"/> ticks per second.</summary>
    public MicDeliveryMeter(int nominalRate, Func<long> now, long frequency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(nominalRate, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(frequency, 1);
        ArgumentNullException.ThrowIfNull(now);
        _nominalRate = nominalRate;
        _now = now;
        _frequency = frequency;
        _windowStart = now();
    }

    /// <summary>Records frames delivered in this window. Called from the
    /// capture thread; safe to interleave with <see cref="QueryReset"/>.</summary>
    public void Add(int frames)
    {
        if (frames > 0)
            Interlocked.Add(ref _frames, frames);
    }

    /// <summary>The delivered fraction of real time since the last query
    /// (1.0 = exactly real time), and starts a new window at this instant.
    /// A window with no delivered frames reads 0 — the honest verdict of a
    /// link that went silent.</summary>
    public double QueryReset()
    {
        long end = _now();
        long frames = Interlocked.Exchange(ref _frames, 0);
        long start = Interlocked.Exchange(ref _windowStart, end);
        double seconds = (end - start) / (double)_frequency;
        return seconds > 0 && frames > 0
            ? frames / (_nominalRate * seconds)
            : 0.0;
    }
}
