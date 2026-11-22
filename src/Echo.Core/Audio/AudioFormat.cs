namespace Echo.Core.Audio;

/// <summary>
/// Describes a linear PCM stream. A frame is one sample set across all channels
/// (mono: 1 frame = 1 sample). 16-bit PCM is what AudioRecord/AudioTrack speak natively.
/// </summary>
public sealed record AudioFormat(int SampleRate, int Channels, int BitsPerSample)
{
    public static AudioFormat Mono16Bit48k { get; } = new(48_000, 1, 16);

    /// <summary>Duration of <paramref name="frames"/> frames in milliseconds.</summary>
    public double DurationMs(int frames) => frames * 1000.0 / SampleRate;
}
