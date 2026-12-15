// src/Echo.Core/Audio/NativeWaveFormat.cs
using System.Runtime.InteropServices;

namespace Echo.Core.Audio;

/// <summary>
/// Phase 5.3: the negotiated capture format of a native audio endpoint,
/// parsed from a Windows WAVEFORMATEX / WAVEFORMATEXTENSIBLE pointer. The
/// loopback source asks for 48 kHz stereo float and normally gets exactly
/// that (the engine's AUTOCONVERT flag does the conversion); when the engine
/// refuses, the source falls back to the endpoint's mix format and this struct
/// is what tells us — and the trial report — what we are actually capturing.
/// Parsing lives in Core so the byte-layout logic runs under the test suite;
/// the desktop head only passes the pointer through.
/// </summary>
public sealed record PcmFormat(int SampleRate, int Channels, int BitsPerSample, bool IsFloat)
{
    public const short TagPcm = 1;                    // WAVE_FORMAT_PCM
    public const short TagIeeeFloat = 3;              // WAVE_FORMAT_IEEE_FLOAT
    public const short TagExtensible = unchecked((short)0xFFFE);   // WAVE_FORMAT_EXTENSIBLE
    public const short ExtensibleSize = 22;

    private static readonly Guid SubTypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid SubTypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");

    /// <summary>Reads a native WAVEFORMATEX (or EXTENSIBLE) at
    /// <paramref name="waveFormatPtr"/>. The pointer layout is the OS's:
    /// 18 bytes of WAVEFORMATEX (cbSize included), and for the extensible tag
    /// the SubFormat GUID sits at offset 24 after the valid-bits word and the
    /// channel mask.</summary>
    public static PcmFormat FromNative(IntPtr waveFormatPtr)
    {
        if (waveFormatPtr == IntPtr.Zero)
            throw new ArgumentException("no WAVEFORMATEX to parse", nameof(waveFormatPtr));

        var wfx = Marshal.PtrToStructure<NativeWaveFormatEx>(waveFormatPtr);

        bool isFloat = wfx.FormatTag switch
        {
            TagIeeeFloat => true,
            TagPcm => false,
            TagExtensible => ReadSubFormat(waveFormatPtr) == SubTypeIeeeFloat,
            _ => false
        };
        return new PcmFormat(wfx.SamplesPerSec, Math.Max(1, (int)wfx.Channels), wfx.BitsPerSample, isFloat);
    }

    private static Guid ReadSubFormat(IntPtr waveFormatPtr)
    {
        // WAVEFORMATEXTENSIBLE: [18 bytes WAVEFORMATEX][2 bytes wValidBits][4 bytes channel mask][16 bytes GUID]
        byte[] guid = new byte[16];
        Marshal.Copy(IntPtr.Add(waveFormatPtr, 24), guid, 0, 16);
        return new Guid(guid);
    }

    /// <summary>The marshalled mirror of the OS struct — field order is the
    /// wire format, do not reorder.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NativeWaveFormatEx
    {
        public short FormatTag;
        public short Channels;
        public int SamplesPerSec;
        public int AvgBytesPerSec;
        public short BlockAlign;
        public short BitsPerSample;
        public short ExtraSize;
    }

    /// <summary>Builds a native WAVEFORMATEX (non-extensible) pointer for the
    /// 32-bit float / <paramref name="channels"/> / <paramref name="sampleRate"/>
    /// request. The caller owns the pointer: free with Marshal.FreeCoTaskMem.</summary>
    public static IntPtr AllocFloatFormat(int sampleRate, int channels)
    {
        var wfx = new NativeWaveFormatEx
        {
            FormatTag = TagIeeeFloat,
            Channels = (short)channels,
            SamplesPerSec = sampleRate,
            AvgBytesPerSec = sampleRate * channels * 4,
            BlockAlign = (short)(channels * 4),
            BitsPerSample = 32,
            ExtraSize = 0
        };
        IntPtr ptr = Marshal.AllocCoTaskMem(Marshal.SizeOf<NativeWaveFormatEx>());
        Marshal.StructureToPtr(wfx, ptr, false);
        return ptr;
    }
}
