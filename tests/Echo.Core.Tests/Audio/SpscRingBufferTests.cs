using Echo.Core.Audio;
using Xunit;

namespace Echo.Core.Tests.Audio;

public class SpscRingBufferTests
{
    [Fact]
    public void Write_then_read_preserves_data()
    {
        var ring = new SpscRingBuffer(8);
        var input = new short[] { 10, 20, 30, 40, 50 };

        Assert.Equal(5, ring.TryWrite(input, 0, 5));

        var output = new short[5];
        Assert.Equal(5, ring.TryRead(output, 0, 5));
        Assert.Equal(input, output);
    }

    [Fact]
    public void Wrap_around_preserves_sequence()
    {
        var ring = new SpscRingBuffer(8);   // small → indices wrap constantly
        var input = Enumerable.Range(1, 20).Select(i => (short)i).ToArray();
        var output = new short[20];

        int written = 0, read = 0;
        while (read < input.Length)
        {
            if (written < input.Length)
                written += ring.TryWrite(input, written, Math.Min(3, input.Length - written));
            read += ring.TryRead(output, read, Math.Min(7, output.Length - read));
        }

        Assert.Equal(input, output);
    }

    [Fact]
    public void Write_beyond_capacity_is_partially_accepted()
    {
        var ring = new SpscRingBuffer(4);
        var input = new short[] { 1, 2, 3, 4, 5, 6 };

        Assert.Equal(4, ring.TryWrite(input, 0, 6));   // only 4 fit
        Assert.Equal(4, ring.Count);
    }

    [Fact]
    public void Read_on_empty_returns_zero()
    {
        var ring = new SpscRingBuffer(4);
        Assert.Equal(0, ring.TryRead(new short[4], 0, 4));
    }

    [Fact]
    public async Task Concurrent_producer_consumer_preserves_sequence()
    {
        const int total = 30_000;
        var ring = new SpscRingBuffer(1024);
        var output = new short[total];
        var drained = new TaskCompletionSource();

        var consumer = Task.Run(() =>
        {
            int pos = 0;
            while (pos < total)
                pos += ring.TryRead(output, pos, Math.Min(512, total - pos));
            drained.SetResult();
        });

        var producer = Task.Run(() =>
        {
            var buf = new short[512];
            int pos = 0;
            while (pos < total)
            {
                int n = Math.Min(512, total - pos);
                for (int i = 0; i < n; i++) buf[i] = (short)(pos + i + 1);
                pos += ring.TryWrite(buf, 0, n);
            }
        });

        await producer;
        var finished = await Task.WhenAny(drained.Task, Task.Delay(10_000));
        Assert.True(finished == drained.Task, "consumer starved — deadlock or lost samples");

        for (int i = 0; i < total; i++)
            Assert.Equal((short)(i + 1), output[i]);
    }
}
