// tests/Echo.Core.Tests/Audio/MicDeliveryMeterTests.cs
using Echo.Core.Audio;
using Xunit;

namespace Echo.Core.Tests.Audio;

public class MicDeliveryMeterTests
{
    /// <summary>Deterministic clock for the factor arithmetic — no real
    /// sleeping: seconds are ticks over a fixed 1 MHz frequency.</summary>
    private sealed class FakeClock
    {
        public const long Frequency = 1_000_000;
        public long Ticks { get; private set; }
        public long Now() => Ticks;
        public void AdvanceSeconds(double seconds) => Ticks += (long)(seconds * Frequency);
    }

    private static (MicDeliveryMeter Meter, FakeClock Clock) MeterAt(int nominalRate)
    {
        var clock = new FakeClock();
        var meter = new MicDeliveryMeter(nominalRate, clock.Now, FakeClock.Frequency);
        return (meter, clock);
    }

    [Fact]
    public void Real_time_delivery_reads_1()
    {
        var (meter, clock) = MeterAt(8000);
        clock.AdvanceSeconds(1.0);
        meter.Add(8000);

        Assert.Equal(1.0, meter.QueryReset(), 9);
    }

    [Fact]
    public void Under_real_time_delivery_reads_below_1()
    {
        var (meter, clock) = MeterAt(8000);
        clock.AdvanceSeconds(1.0);
        meter.Add(4000);   // the eleventh report's SCO link: 5874 of 8000 fps

        Assert.Equal(0.5, meter.QueryReset(), 9);
    }

    [Fact]
    public void Query_resets_the_window_so_consecutive_queries_tile()
    {
        var (meter, clock) = MeterAt(8000);

        clock.AdvanceSeconds(1.0);
        meter.Add(8000);
        Assert.Equal(1.0, meter.QueryReset(), 9);   // window 1: exactly real time

        clock.AdvanceSeconds(0.5);
        meter.Add(2000);
        Assert.Equal(0.5, meter.QueryReset(), 9);   // window 2: starts at query 1, not at construction
    }

    [Fact]
    public void Zero_delivery_reads_zero()
    {
        var (meter, clock) = MeterAt(8000);
        clock.AdvanceSeconds(1.0);   // a whole window, no frames — the link went silent

        Assert.Equal(0.0, meter.QueryReset(), 9);
    }

    [Fact]
    public void Non_positive_adds_are_ignored()
    {
        var (meter, clock) = MeterAt(8000);
        clock.AdvanceSeconds(1.0);
        meter.Add(0);
        meter.Add(-5);
        meter.Add(8000);

        Assert.Equal(1.0, meter.QueryReset(), 9);
    }

    [Fact]
    public void Multiple_adds_accumulate_within_a_window()
    {
        var (meter, clock) = MeterAt(8000);
        clock.AdvanceSeconds(0.5);
        meter.Add(3000);
        clock.AdvanceSeconds(0.5);
        meter.Add(5000);

        Assert.Equal(1.0, meter.QueryReset(), 9);   // 8000 frames over 1.0 s at 8000 Hz
    }

    [Fact]
    public void Over_delivery_reads_above_1()
    {
        var (meter, clock) = MeterAt(8000);
        clock.AdvanceSeconds(1.0);
        meter.Add(9600);   // backlog burst — the drain after a settle, ×1.2

        Assert.Equal(1.2, meter.QueryReset(), 9);
    }

    [Fact]
    public void Query_before_any_frames_reads_zero_not_nan()
    {
        var (meter, _) = MeterAt(48000);
        Assert.Equal(0.0, meter.QueryReset(), 9);
    }
}
