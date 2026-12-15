// tests/Echo.Core.Tests/Audio/NativeWaveFormatTests.cs
using System.Runtime.InteropServices;
using Echo.Core.Audio;
using Xunit;

namespace Echo.Core.Tests.Audio;

/// <summary>
/// Phase 5.3: the native WAVEFORMATEX/EXTENSIBLE parser the WASAPI loopback
/// source hands the endpoint's mix format through. The byte layout is the OS's
/// contract; these tests build the real bytes in unmanaged memory and assert
/// the parsed result — including the extensible tag whose SubFormat GUID (at
/// offset 24) decides float vs int16, which is what the mix format usually is.
/// </summary>
public sealed class NativeWaveFormatTests
{
    [Fact]
    public void Plain_ieee_float_tag_parses_directly()
    {
        IntPtr p = Build(PcmFormat.TagIeeeFloat);

        PcmFormat f = PcmFormat.FromNative(p);
        Assert.Equal(48000, f.SampleRate);
        Assert.Equal(2, f.Channels);
        Assert.Equal(32, f.BitsPerSample);
        Assert.True(f.IsFloat);
        Marshal.FreeHGlobal(p);
    }

    [Fact]
    public void Extensible_float_is_what_mix_formats_usually_are()
    {
        // 18 bytes WAVEFORMATEX (tag 0xFFFE, cbSize 22) + 2 valid-bits + 4 mask + 16 GUID
        IntPtr p = Marshal.AllocHGlobal(40);
        var wfx = new PcmFormat.NativeWaveFormatEx
        {
            FormatTag = PcmFormat.TagExtensible,
            Channels = 2,
            SamplesPerSec = 44100,
            AvgBytesPerSec = 44100 * 2 * 4,
            BlockAlign = 8,
            BitsPerSample = 32,
            ExtraSize = PcmFormat.ExtensibleSize
        };
        Marshal.StructureToPtr(wfx, p, false);
        Marshal.WriteInt16(p, 18, 32);                     // wValidBitsPerSample
        Marshal.WriteInt32(p, 20, 3);                      // dwChannelMask (front L/R)
        byte[] sub = new Guid("00000003-0000-0010-8000-00AA00389B71").ToByteArray();
        Marshal.Copy(sub, 0, IntPtr.Add(p, 24), 16);       // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT

        PcmFormat f = PcmFormat.FromNative(p);
        Assert.Equal(44100, f.SampleRate);
        Assert.Equal(2, f.Channels);
        Assert.Equal(32, f.BitsPerSample);
        Assert.True(f.IsFloat);
        Marshal.FreeHGlobal(p);
    }

    [Fact]
    public void Extensible_and_plain_pcm_parse_as_int16()
    {
        IntPtr extensible = Marshal.AllocHGlobal(40);
        var wfx = new PcmFormat.NativeWaveFormatEx
        {
            FormatTag = PcmFormat.TagExtensible,
            Channels = 2,
            SamplesPerSec = 48000,
            AvgBytesPerSec = 48000 * 2 * 2,
            BlockAlign = 4,
            BitsPerSample = 16,
            ExtraSize = PcmFormat.ExtensibleSize
        };
        Marshal.StructureToPtr(wfx, extensible, false);
        Marshal.Copy(new Guid("00000001-0000-0010-8000-00AA00389B71").ToByteArray(), 0,
            IntPtr.Add(extensible, 24), 16);               // KSDATAFORMAT_SUBTYPE_PCM

        PcmFormat f = PcmFormat.FromNative(extensible);
        Assert.False(f.IsFloat);
        Assert.Equal(16, f.BitsPerSample);
        Marshal.FreeHGlobal(extensible);

        IntPtr plain = Build(PcmFormat.TagPcm);
        Assert.False(PcmFormat.FromNative(plain).IsFloat);
        Marshal.FreeHGlobal(plain);
    }

    [Fact]
    public void Unknown_tags_and_a_zero_pointer_fail_cleanly()
    {
        IntPtr muLaw = Build(7);                           // WAVE_FORMAT_MULAW: unsupported
        PcmFormat f = PcmFormat.FromNative(muLaw);
        Assert.False(f.IsFloat);                           // → the source throws with the format named
        Marshal.FreeHGlobal(muLaw);

        Assert.Throws<ArgumentException>(() => PcmFormat.FromNative(IntPtr.Zero));
    }

    [Fact]
    public void The_requested_format_round_trips_through_the_allocator()
    {
        IntPtr requested = PcmFormat.AllocFloatFormat(48000, 2);
        try
        {
            PcmFormat f = PcmFormat.FromNative(requested);
            Assert.Equal(new PcmFormat(48000, 2, 32, IsFloat: true), f);
        }
        finally
        {
            Marshal.FreeCoTaskMem(requested);
        }
    }

    private static IntPtr Build(short formatTag)
    {
        var wfx = new PcmFormat.NativeWaveFormatEx
        {
            FormatTag = formatTag,
            Channels = 2,
            SamplesPerSec = 48000,
            AvgBytesPerSec = 48000 * 2 * 4,
            BlockAlign = 8,
            BitsPerSample = 32,
            ExtraSize = 0
        };
        IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<PcmFormat.NativeWaveFormatEx>());
        Marshal.StructureToPtr(wfx, p, false);
        return p;
    }
}
