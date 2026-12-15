// src/Echo.Desktop/Audio/WasapiInterop.cs
using System;
using System.Runtime.InteropServices;

namespace Echo.Desktop.Audio;

/// <summary>
/// Phase 5.3: the smallest WASAPI surface the loopback source needs, declared
/// by hand with [ComImport]. No native shim, no extra build step — the .NET
/// runtime ships built-in COM interop on Windows, and these declarations are
/// just vtable contracts (member order must mirror the COM interface exactly,
/// which is why unused methods are declared with trailing comments). Everything
/// here compiles on every platform and is only *activated* on Windows; the
/// source guards that with OperatingSystem.IsWindows().
/// </summary>
internal static class Wasapi
{
    public const int ClsCtxAll = 23;                                  // CLSCTX_ALL
    public const int ShareModeShared = 0;                             // AUDCLNT_SHAREMODE_SHARED
    public const int StreamFlagsLoopback = 0x0002_0000;               // AUDCLNT_STREAMFLAGS_LOOPBACK
    public const int StreamFlagsAutoConvertPcm = unchecked((int)0x8000_0000);   // AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
    public const int StreamFlagsSrcDefaultQuality = 0x0800_0000;      // AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY
    public const int AudclntEUnsupportedFormat = unchecked((int)0x8889_0008);
    public const int RpcEChangedMode = unchecked((int)0x8001_0106);

    public static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IidAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

    /// <summary>1 hNS = 100 ns. 100 ms of device buffer for the loopback ring.</summary>
    public const long BufferDurationHns = 1_000_000;
}

/// <summary>Data flow of an endpoint. We capture the render side (eRender).</summary>
internal enum DataFlow { Render = 0, Capture = 1 }

/// <summary>Endpoint role (eConsole = what games and media apps play through).</summary>
internal enum DeviceRole { Console = 0, Multimedia = 1, Communications = 2 }

/// <summary>Coclass for CoCreateInstance(IMMDeviceEnumerator).</summary>
[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal sealed class MMDeviceEnumeratorComObject
{
}

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    void EnumAudioEndpoints(DataFlow dataFlow, int stateMask, out IntPtr endpoints);   // unused; vtable slot 1
    void GetDefaultAudioEndpoint(DataFlow dataFlow, DeviceRole role, out IMMDevice device);
    void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device); // unused; vtable slot 3
    void RegisterEndpointNotificationCallback(IntPtr client);                          // unused; vtable slot 4
    void UnregisterEndpointNotificationCallback(IntPtr client);                        // unused; vtable slot 5
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    void Activate(ref Guid iid, int clsContext, IntPtr activationParams,
        [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    void OpenPropertyStore(out IntPtr propertyStore);   // unused; vtable slot 2
    void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);   // unused; vtable slot 3
    void GetState(out int state);                        // unused; vtable slot 4
}

[ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    void Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity,
        IntPtr format, IntPtr audioSessionGuid);
    void GetBufferSize(out int bufferFrames);            // unused
    void GetStreamLatency(out long latency);             // unused
    void GetCurrentPadding(out int padding);             // unused (capture uses packet sizes)
    void IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);   // unused
    void GetMixFormat(out IntPtr format);                // caller frees via Marshal.FreeCoTaskMem
    void GetDevicePeriod(out long defaultPeriod, out long minPeriod);   // unused
    void Start();
    void Stop();
    void Reset();                                        // unused
    void SetEventHandle(IntPtr handle);                  // unused (polling design)
    void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

[ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    void GetBuffer(out IntPtr data, out int frames, out int flags,
        out long devicePosition, out long qpcPosition);
    void ReleaseBuffer(int frames);
    void GetNextPacketSize(out int frames);
}
