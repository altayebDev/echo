namespace Echo.Core.Audio;

/// <summary>
/// Single-producer / single-consumer lock-free ring buffer over 16-bit PCM samples.
/// Exactly one thread calls TryWrite, exactly one calls TryRead. Correct without locks
/// because each side owns one monotonic counter, publishes it with a volatile write
/// (release) and reads the peer's counter with a volatile read (acquire).
/// Capacity must be a power of two so index masking (index &amp; mask) replaces modulo.
/// </summary>
public sealed class SpscRingBuffer
{
    private readonly short[] _buffer;
    private readonly int _mask;
    private long _head;   // next index to read   (owned by consumer)
    private long _tail;   // next index to write  (owned by producer)

    public SpscRingBuffer(int capacity)
    {
        if (capacity <= 0 || (capacity & (capacity - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be a power of two.");
        _buffer = new short[capacity];
        _mask = capacity - 1;
    }

    public int Capacity => _mask + 1;

    /// <summary>Samples currently buffered; counters are monotonic longs so the difference never wraps.</summary>
    public long Count => Volatile.Read(ref _tail) - Volatile.Read(ref _head);

    /// <summary>Writes up to count samples, returns how many were accepted (fewer = ring full → producer drops the rest).</summary>
    public int TryWrite(short[] source, int offset, int count)
    {
        var head = Volatile.Read(ref _head);   // acquire: observe consumer progress
        var tail = _tail;                      // plain read: we own this counter
        int n = Math.Min(count, (int)(Capacity - (tail - head)));
        for (int i = 0; i < n; i++)
            _buffer[(tail + i) & _mask] = source[offset + i];
        Volatile.Write(ref _tail, tail + n);   // release: publish
        return n;
    }

    /// <summary>Reads up to count samples, returns how many were available (0 = underrun → consumer starved).</summary>
    public int TryRead(short[] destination, int offset, int count)
    {
        var tail = Volatile.Read(ref _tail);   // acquire
        var head = _head;                      // plain read: we own this counter
        int n = Math.Min(count, (int)(tail - head));
        for (int i = 0; i < n; i++)
            destination[offset + i] = _buffer[(head + i) & _mask];
        Volatile.Write(ref _head, head + n);   // release
        return n;
    }
}
