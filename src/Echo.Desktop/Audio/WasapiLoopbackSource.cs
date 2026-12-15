// src/Echo.Desktop/Audio/WasapiLoopbackSource.cs
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;

namespace Echo.Desktop.Audio;

/// <summary>
/// Phase 5.3: system-audio capture — the desktop's second input. Windows WASAPI
/// shared-mode **loopback**: the capture client is attached to the *render*
/// endpoint (the default output device) with AUDCLNT_STREAMFLAGS_LOOPBACK, so
/// the engine hands us exactly the frames it plays — what a video call, a
/// music player or a video outputs, before the volume knob of the speaker
/// hardware, after everything else the OS mixes. No microphone in the path:
/// loopback cannot hear the room, so there is no acoustic feedback loop.
///
/// Design, following PortAudioSource's shape so the pipeline sees two equals:
/// - **All COM on one thread.** Start() spawns the capture thread; it
///   CoInitializeEx's itself, builds IMMDeviceEnumerator → IMMDevice →
///   IAudioClient → IAudioCaptureClient, and signals readiness (or the
///   failure) back to Start() through an event — Start() throws synchronously
///   so AudioPipeline turns a bad device into EngineState.Failed with a real
///   message. Stop() sets a flag and joins.
/// - **Format.** We request 48 kHz stereo IEEE float with
///   AUTOCONVERTPCM|SRC_DEFAULT_QUALITY, so the engine converts whatever the
///   device really runs (44.1 kHz, 5.1, whatever) into our format. If the
///   engine refuses the flag, we fall back to the endpoint's mix format as-is
///   (PcmFormat.FromNative) and still work when it is float or 16-bit PCM at
///   any rate the downmix accepts; anything else throws with the exact format
///   in the message so the trial report can name it.
/// - **Downmix at the boundary.** N channels → mono by plain average
///   (stereo = (L+R)/2) — <see cref="Downmix"/>, sample-exactly tested in Core.
///   Float → PCM16 with clamping, into the same lock-free SPSC ring the mic
///   callback uses; the pipeline's Read drains it with the same
///   adaptive-partial-read pattern.
/// - **Overruns are counted, never blocked.** A full ring drops the newest
///   frames (same drop policy as the pipeline's own ring).
/// </summary>
internal sealed class WasapiLoopbackSource : IMicrophoneSource, IDisposable
{
    private const int BridgeCapacity = 8192;   // power of two · ~170 ms headroom at 48 kHz mono
    private const int PollMilliseconds = 8;    // capture poll cadence: well under the 100 ms buffer

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, int coInit);

    private const int CoInitMultithreaded = 0x0;          // COINIT_MULTITHREADED
    private const int CoInitSFalse = 1;                   // S_FALSE: already initialized
    private const int RpcEChangedModeHresult = unchecked((int)0x8001_0106);

    private readonly SpscRingBuffer _bridge = new(BridgeCapacity);
    private readonly short[] _mono = new short[BridgeCapacity];
    private float[]? _floatScratch;            // sized to the negotiated format on the capture thread
    private short[]? _shortScratch;

    private Thread? _thread;
    private ManualResetEventSlim? _stopSignal;
    private ManualResetEventSlim? _readySignal;
    private long _overruns;

    // COM lifetime: created and released on the capture thread only.
    private object? _comEnumerator, _comDevice, _comClient, _comCapture;

    public AudioFormat Format { get; }

    public WasapiLoopbackSource(AudioFormat format) => Format = format;

    public void Start()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                "System-audio (loopback) capture is Windows-only in Phase 5.3 (WASAPI loopback).");
        if (_thread is not null) return;   // already capturing

        Exception? failure = null;
        _stopSignal = new ManualResetEventSlim(false);
        _readySignal = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            failure = CaptureThreadBody();
            _readySignal.Set();            // wake Start() on both the success and the failure path
        })
        {
            Name = "echo-loopback",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _thread = thread;
        thread.Start();

        if (!_readySignal.Wait(5000))
        {
            // The thread may still be stuck in device init — signal it to leave
            // when it surfaces, but do not dispose the events it might still
            // touch (the thread's finally guards with try/catch). GC reclaims.
            _stopSignal.Set();
            _thread = null;
            throw new TimeoutException("WASAPI loopback did not initialize within 5 s.");
        }
        if (failure is not null)
        {
            _thread = null;
            throw failure;
        }
    }

    public void Stop()
    {
        _stopSignal?.Set();
        _thread?.Join(1000);
        _thread = null;
        _stopSignal?.Dispose();
        _stopSignal = null;
        _readySignal?.Dispose();
        _readySignal = null;
        Console.WriteLine($"[echo] loopback stopped · device-side overruns: {Interlocked.Read(ref _overruns)}");
    }

    /// <summary>Same adaptive partial read as PortAudioSource: drain exactly
    /// what has arrived so latency cannot creep upward under sustained load.</summary>
    public int Read(short[] buffer, int frames, int timeoutMs)
    {
        if (_thread is null)
            throw new InvalidOperationException("WasapiLoopbackSource.Read called before Start().");

        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            int available = (int)Math.Min(_bridge.Count, frames);
            if (available > 0)
                return _bridge.TryRead(buffer, 0, available);

            if (Environment.TickCount64 >= deadline) return 0;
            Thread.Sleep(2);
        }
    }

    public void Dispose() => Stop();

    // ---- capture thread: the only place COM is touched ---------------------

    private Exception? CaptureThreadBody()
    {
        Exception? failure = null;
        try
        {
            // COINIT_MULTITHREADED; S_OK/S_FALSE are both fine. If the thread
            // was already STA (RPC_E_CHANGED_MODE) keep going — WASAPI is
            // apartment-agnostic, and this is our own dedicated thread.
            int coInit = CoInitializeEx(IntPtr.Zero, CoInitMultithreaded);
            if (coInit != 0 && coInit != CoInitSFalse && coInit != RpcEChangedModeHresult)
                Marshal.ThrowExceptionForHR(coInit);

            // Route the coclass activation through `object`: the RCW the CLR
            // builds for CoCreateInstance is QI'd for our interface there.
            object enumeratorObject = new MMDeviceEnumeratorComObject();
            var enumerator = (IMMDeviceEnumerator)enumeratorObject;
            _comEnumerator = enumeratorObject;
            enumerator.GetDefaultAudioEndpoint(DataFlow.Render, DeviceRole.Console, out IMMDevice device);
            _comDevice = device;

            var iidClient = Wasapi.IidAudioClient;
            device.Activate(ref iidClient, Wasapi.ClsCtxAll, IntPtr.Zero, out object clientObject);
            _comClient = clientObject;
            var client = (IAudioClient)clientObject;

            PcmFormat negotiated = Initialize(client);

            var iidCapture = Wasapi.IidAudioCaptureClient;
            client.GetService(ref iidCapture, out object captureObject);
            _comCapture = captureObject;
            var capture = (IAudioCaptureClient)captureObject;

            Console.WriteLine(
                $"[echo] loopback: capturing the default output · {negotiated.SampleRate} Hz, " +
                $"{negotiated.Channels} ch {(negotiated.IsFloat ? "float32" : "int16")} → mono 48 kHz" +
                (negotiated.SampleRate != Format.SampleRate
                    ? " (engine refused 48 kHz — playback will pitch-shift; set the device default format to 48000 Hz)"
                    : ""));

            client.Start();
            RunCaptureLoop(capture, negotiated);
            client.Stop();
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            try { _readySignal.Set(); }
            catch (ObjectDisposedException) { /* Start() already timed out and gave up */ }
            ReleaseCom();
        }
        return failure;
    }

    /// <summary>Tries the 48 kHz stereo float request with AUTOCONVERTPCM
    /// first; falls back to the endpoint's mix format with the LOOPBACK flag
    /// alone. Returns the format actually negotiated.</summary>
    private static PcmFormat Initialize(IAudioClient client)
    {
        IntPtr requested = PcmFormat.AllocFloatFormat(PcmFormatRequestSampleRate, PcmFormatRequestChannels);
        try
        {
            client.Initialize(Wasapi.ShareModeShared,
                Wasapi.StreamFlagsLoopback | Wasapi.StreamFlagsAutoConvertPcm | Wasapi.StreamFlagsSrcDefaultQuality,
                Wasapi.BufferDurationHns, 0, requested, IntPtr.Zero);
            return new PcmFormat(PcmFormatRequestSampleRate, PcmFormatRequestChannels, 32, IsFloat: true);
        }
        catch (COMException ex) when (ex.HResult == Wasapi.AudclntEUnsupportedFormat)
        {
            client.GetMixFormat(out IntPtr mix);
            try
            {
                client.Initialize(Wasapi.ShareModeShared, Wasapi.StreamFlagsLoopback,
                    Wasapi.BufferDurationHns, 0, mix, IntPtr.Zero);
                PcmFormat mixFormat = PcmFormat.FromNative(mix);
                if (!mixFormat.IsFloat && mixFormat.BitsPerSample != 16)
                    throw new NotSupportedException(
                        $"Endpoint mix format is {mixFormat.SampleRate} Hz / {mixFormat.Channels} ch / " +
                        $"{mixFormat.BitsPerSample}-bit non-float — Echo's loopback reads float32 or int16.");
                return mixFormat;
            }
            finally
            {
                Marshal.FreeCoTaskMem(mix);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(requested);
        }
    }

    private const int PcmFormatRequestSampleRate = 48_000;
    private const int PcmFormatRequestChannels = 2;

    private void RunCaptureLoop(IAudioCaptureClient capture, PcmFormat format)
    {
        int channels = format.Channels;
        int bytesPerSample = format.BitsPerSample / 8;
        _floatScratch = format.IsFloat ? new float[BridgeCapacity * channels] : null;
        _shortScratch = format.IsFloat ? null : new short[BridgeCapacity * channels];

        while (!_stopSignal!.IsSet)
        {
            capture.GetNextPacketSize(out int packetFrames);
            while (packetFrames > 0)
            {
                capture.GetBuffer(out IntPtr data, out int frames, out _, out _, out _);
                if (frames > 0)
                {
                    int written = ConvertAndPush(data, frames, channels, bytesPerSample, format.IsFloat);
                    if (written < frames)
                        Interlocked.Add(ref _overruns, frames - written);
                }
                capture.ReleaseBuffer(frames);
                capture.GetNextPacketSize(out packetFrames);
            }
            _stopSignal.Wait(PollMilliseconds);
        }
    }

    /// <summary>One WASAPI packet: interleaved multi-channel samples →
    /// downmixed mono PCM16 into the ring. Returns the frames that made it in
    /// (the tail of a full ring is dropped and counted as an overrun).</summary>
    private int ConvertAndPush(IntPtr data, int frames, int channels, int bytesPerSample, bool isFloat)
    {
        int framesDone = 0;
        while (framesDone < frames)
        {
            int chunk = Math.Min(frames - framesDone, BridgeCapacity);
            int sourceFrames = chunk * channels;
            IntPtr source = IntPtr.Add(data, framesDone * channels * bytesPerSample);

            int monoFrames;
            if (isFloat)
            {
                Marshal.Copy(source, _floatScratch!, 0, sourceFrames);
                monoFrames = Downmix.FloatToMono16(_floatScratch!, chunk, channels, _mono);
            }
            else
            {
                Marshal.Copy(source, _shortScratch!, 0, sourceFrames);
                monoFrames = Downmix.Int16ToMono16(_shortScratch!, chunk, channels, _mono);
            }

            int room = _bridge.TryWrite(_mono, 0, monoFrames);
            framesDone += chunk;
            if (room < monoFrames)
            {
                Interlocked.Add(ref _overruns, monoFrames - room);
                return framesDone - (monoFrames - room);   // this burst's tail never entered the ring
            }
        }
        return frames;
    }

    private void ReleaseCom()
    {
        foreach (object? rcw in new[] { _comCapture, _comClient, _comDevice, _comEnumerator })
        {
            if (rcw is not null)
            {
                try { Marshal.FinalReleaseComObject(rcw); }
                catch { /* the RCW may already be gone at teardown */ }
            }
        }
        _comCapture = _comClient = _comDevice = _comEnumerator = null;
    }
}
