// src/Echo.Core/Audio/Downmix.cs
namespace Echo.Core.Audio;

/// <summary>
/// Phase 5.3: channel downmix for the desktop loopback source — the boundary
/// where stereo system audio becomes the mono pipeline. The rule is the plain
/// average across channels: for stereo that is exactly (L+R)/2, which cannot
/// clip (two full-scale opposite channels land at zero, not at ±2), and for
/// N channels it treats every speaker equally.
///
/// Pure static math, no state — the WASAPI capture thread calls it per packet
/// and the tests pin it sample-exactly, so the conversion the desktop head
/// performs is verified in Core where the suite runs.
/// </summary>
public static class Downmix
{
    /// <summary>Interleaved float32 frames → mono PCM16. Each frame's channels
    /// are averaged (stereo = (L+R)/2) and scaled by 32768, clamped to the
    /// short range — a float packet may exceed ±1.0 before the mix, and a
    /// wrapped short would be a full-scale polarity flip.</summary>
    /// <returns>The number of mono frames written (always <paramref name="frames"/>,
    /// assuming the destination is large enough).</returns>
    public static int FloatToMono16(float[] interleaved, int frames, int channels, short[] destination)
    {
        if (channels < 1) throw new ArgumentOutOfRangeException(nameof(channels));
        if (interleaved.Length < frames * channels)
            throw new ArgumentException("interleaved buffer shorter than frames × channels", nameof(interleaved));
        if (destination.Length < frames)
            throw new ArgumentException("destination shorter than frames", nameof(destination));

        if (channels == 1)
        {
            for (int i = 0; i < frames; i++)
                destination[i] = ClampToShort(interleaved[i] * 32768f);
        }
        else
        {
            float invChannels = 1f / channels;
            for (int i = 0; i < frames; i++)
            {
                int baseIndex = i * channels;
                float sum = 0f;
                for (int c = 0; c < channels; c++) sum += interleaved[baseIndex + c];
                destination[i] = ClampToShort(sum * invChannels * 32768f);
            }
        }
        return frames;
    }

    /// <summary>Interleaved int16 frames → mono PCM16 by channel average.
    /// Mono input is a bit-exact copy (the average of one channel is itself).</summary>
    public static int Int16ToMono16(short[] interleaved, int frames, int channels, short[] destination)
    {
        if (channels < 1) throw new ArgumentOutOfRangeException(nameof(channels));
        if (interleaved.Length < frames * channels)
            throw new ArgumentException("interleaved buffer shorter than frames × channels", nameof(interleaved));
        if (destination.Length < frames)
            throw new ArgumentException("destination shorter than frames", nameof(destination));

        if (channels == 1)
        {
            Array.Copy(interleaved, destination, frames);
        }
        else
        {
            for (int i = 0; i < frames; i++)
            {
                int baseIndex = i * channels;
                int sum = 0;
                for (int c = 0; c < channels; c++) sum += interleaved[baseIndex + c];
                // rounded average, clamped — short sums cannot overflow an int
                destination[i] = (short)Math.Clamp(
                    (int)MathF.Round(sum / (float)channels), short.MinValue, short.MaxValue);
            }
        }
        return frames;
    }

    private static short ClampToShort(float x)
    {
        int scaled = (int)MathF.Round(x);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }
}
