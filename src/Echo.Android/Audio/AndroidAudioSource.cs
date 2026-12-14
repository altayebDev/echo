// src/Echo.Android/Audio/AndroidAudioSource.cs
using System.Threading;
using Android.App;
using Android.Content;
using Android.Media;
using Android.Media.Audiofx;
using Android.Util;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using AudioFormat = Echo.Core.Audio.AudioFormat;

namespace Echo.Android.Audio;

/// <summary>
/// Adapter: microphone via AudioRecord. Android capture has no callback thread —
/// we provide one: a background thread performs blocking Read() calls and pushes
/// frames into the same lock-free SPSC bridge the pipeline drains via the port.
///
/// Routing (Patch 11, wired-first): the capture route is chosen before AudioRecord
/// opens, by what is actually attached. A wired headset (3.5 mm or USB-C, with or
/// without a mic) wins outright — full-band audio both directions, none of the SCO
/// latency, and the routing is left entirely to Android (MODE_NORMAL). Only when
/// nothing wired is attached does capture reach for the Bluetooth SCO/HFP link,
/// which Android keeps off for media apps — Start() then activates it (the old
/// behavior, unchanged) and waits for the SCO input device. With no headset at all
/// the built-in mic + speaker route starts instead of failing — the howl guard
/// (<see cref="FeedbackSuppressorStage"/>) and the home-page warning are what make
/// that safe. Previously Start() force-routed Bluetooth SCO on every launch: with
/// a wired headset plugged the SCO toast popped, the route was hijacked off the
/// cable, and Start could fail outright.
/// </summary>
internal sealed class AndroidAudioSource : IMicrophoneSource, IDisposable
{
    private const string Tag = "echo";
    private const int BridgeCapacity = 8192;   // power of two · ~170 ms headroom at 48 kHz mono
    private const int ScoTimeoutMs = 4000;     // SCO setup typically takes 1-2 s

    private readonly SpscRingBuffer _bridge = new(BridgeCapacity);
    private readonly int _framesPerRead;
    private AudioRecord? _record;
    private AudioManager? _audio;
    private AutomaticGainControl? _agc;
    private AcousticEchoCanceler? _aec;
    private bool _scoStarted;
    private bool _commDeviceSet;   // API 31+: communication device was routed (paired with _scoStarted)
    private Thread? _deviceThread;
    private volatile bool _stopping;
    private volatile Exception? _deviceError;
    private long _deviceOverruns;

    /// <summary>The capture route Start() settled on, for logs and effects decisions.</summary>
    private enum CaptureRoute { WiredHeadset, WiredHeadphones, BluetoothSco, BuiltIn }

    public AudioFormat Format { get; }

    public AndroidAudioSource(AudioFormat format)
    {
        Format = format;
        _framesPerRead = format.SampleRate / 100;   // 480 frames = 10 ms per blocking Read
    }

    public void Start()
    {
        if (_record is not null) return;

        _audio = (AudioManager?)Application.Context.GetSystemService(Context.AudioService)
            ?? throw new InvalidOperationException("AudioManager unavailable.");

        CaptureRoute route = RouteCapture();

        int minBytes = AudioRecord.GetMinBufferSize(Format.SampleRate, ChannelIn.Mono, Encoding.Pcm16bit);
        if (minBytes <= 0)
            throw new InvalidOperationException(
                $"AudioRecord.GetMinBufferSize rejected {Format.SampleRate} Hz mono PCM16 on this device.");

        int bytesPerFrame = Format.Channels * Format.BitsPerSample / 8;            // mono 16-bit → 2
        int bufferBytes = Math.Max(minBytes, bytesPerFrame * _framesPerRead * 12); // ≥ 120 ms headroom:
        // the echo-mic thread must survive scheduler/GC hiccups without the HAL
        // overwriting capture data — HAL-internal loss reads as a permanent
        // effective production deficit downstream (patch 11 logcat symptom).

        _record = new AudioRecord(
            AudioSource.Mic, Format.SampleRate, ChannelIn.Mono, Encoding.Pcm16bit, bufferBytes);

        // Without RECORD_AUDIO granted, construction either throws or yields an
        // uninitialized object — both funnel into this one descriptive error.
        if (_record.State != State.Initialized)
        {
            _record.Release();
            _record = null;
            ReleaseBluetoothRouting();
            throw new InvalidOperationException(
                "AudioRecord failed to initialize — is RECORD_AUDIO granted at runtime?");
        }

        ConfigureMicEffects(route);

        _record.StartRecording();
        _stopping = false;
        _deviceError = null;

        _deviceThread = new Thread(DeviceLoop)
        {
            Name = "echo-mic", IsBackground = true, Priority = ThreadPriority.AboveNormal,
        };
        _deviceThread.Start();

        Log.Info(Tag, $"[echo] mic started · AudioRecord {Format.SampleRate} Hz mono PCM16 · buffer {bufferBytes} B · route {route}");
    }

    public void Stop()
    {
        _stopping = true;
        try { _record?.Stop(); } catch { /* may already be stopped */ }   // unblocks a pending Read
        _deviceThread?.Join(500);
        _deviceThread = null;
        try { _record?.Release(); } catch { /* best-effort teardown */ }
        _record = null;
        ReleaseMicEffects();
        Log.Info(Tag, $"[echo] mic stopped · device-side overruns: {Interlocked.Read(ref _deviceOverruns)}");
        ReleaseBluetoothRouting();
    }

    public int Read(short[] buffer, int frames, int timeoutMs)
    {
        if (_record is null)
            throw new InvalidOperationException("AndroidAudioSource.Read called before Start().");
        if (_deviceError is not null) throw _deviceError;

        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            int available = (int)Math.Min(_bridge.Count, frames);
            if (available > 0)
                return _bridge.TryRead(buffer, 0, available);

            if (_deviceError is not null) throw _deviceError;
            if (Environment.TickCount64 >= deadline) return 0;
            Thread.Sleep(2);
        }
    }

    // ---- routing -----------------------------------------------------------

    /// <summary>Picks the capture route from what is attached and prepares it.
    /// Wired first (Patch 11): full-band, no SCO latency, and Android routes
    /// MODE_NORMAL media/capture to the wired devices on its own. Bluetooth SCO
    /// only when nothing wired is attached. Built-in mic + speaker as the final
    /// fallback instead of a thrown exception — Start must not die just because
    /// no headset is around.</summary>
    private CaptureRoute RouteCapture()
    {
        var am = _audio!;
        AudioDeviceInfo[]? outputs = null;
        try { outputs = am.GetDevices(GetDevicesTargets.Outputs); }
        catch { /* a weird AudioManager state routes via the fallback below */ }

        bool wiredHeadset = HasOutput(outputs, AudioDeviceType.WiredHeadset);
        bool wiredHeadphones = HasOutput(outputs, AudioDeviceType.WiredHeadphones);
        bool usbHeadset = OperatingSystem.IsAndroidVersionAtLeast(26) &&
            HasOutput(outputs, AudioDeviceType.UsbHeadset);

        if (wiredHeadset || usbHeadset)
        {
            // 3.5 mm (or USB-C) headset with a mic. No SCO, no communication
            // device, no mode change — previously this exact situation was
            // force-routed to Bluetooth SCO (toast + hijack + possible failure).
            Log.Info(Tag, "[echo] route: wired headset mic · no SCO");
            return CaptureRoute.WiredHeadset;
        }

        if (wiredHeadphones)
        {
            // Wired headphones without a mic: output on the cable, capture on
            // the built-in mic. The earphones seal into the ear and the mic sits
            // on the phone body — no meaningful loop.
            Log.Info(Tag, "[echo] route: wired headphones · built-in mic");
            return CaptureRoute.WiredHeadphones;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            var sco = FindScoCommunicationDevice(am);
            if (sco is null)
            {
                Log.Info(Tag, "[echo] route: built-in mic + speaker · no headset found");
                return CaptureRoute.BuiltIn;
            }
            RouteCaptureToBluetoothScoApi31(am, sco);
            return CaptureRoute.BluetoothSco;
        }

        // legacy (API 23-30): SCO only makes sense when a Bluetooth headset is
        // actually connected; otherwise startBluetoothSco would spin for 4 s and
        // then fail Start — fall back to the built-in route immediately instead.
        if (!HasBluetoothScoDevice(am))
        {
            Log.Info(Tag, "[echo] route: built-in mic + speaker · no Bluetooth headset");
            return CaptureRoute.BuiltIn;
        }
        RouteCaptureToBluetoothScoLegacy(am);
        return CaptureRoute.BluetoothSco;
    }

    private static bool HasOutput(AudioDeviceInfo[]? devices, AudioDeviceType type)
    {
        if (devices is null) return false;
        foreach (AudioDeviceInfo device in devices)
            if (device.Type == type) return true;
        return false;
    }

    private static bool HasBluetoothScoDevice(AudioManager am)
    {
        try
        {
            return HasOutput(am.GetDevices(GetDevicesTargets.Outputs), AudioDeviceType.BluetoothSco);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Legacy (API 23-30) SCO activation: explicit start + poll. Throws
    /// when the link never comes up — with a Bluetooth headset connected but
    /// refusing SCO, silence would be a worse outcome than a clear error.</summary>
    private void RouteCaptureToBluetoothScoLegacy(AudioManager am)
    {
        try
        {
            if (!am.IsBluetoothScoAvailableOffCall)
                Log.Warn(Tag, "[echo] device reports no off-call SCO support — trying anyway");

            am.Mode = Mode.InCommunication;
            am.StartBluetoothSco();
            am.BluetoothScoOn = true;
            _scoStarted = true;

            var deadline = Environment.TickCount64 + ScoTimeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                if (HasBluetoothInput(am)) { Log.Info(Tag, "[echo] bluetooth SCO input ready"); return; }
                Thread.Sleep(100);
            }
            throw new InvalidOperationException(
                "Bluetooth SCO link did not come up within 4 s — no headset mic found. Is the Bluetooth headset connected?");
        }
        catch { ReleaseBluetoothRouting(); throw; }
    }

    /// <summary>API 31+ SCO activation: the communication device API replaces
    /// manual SCO toggling. Same failure contract as the legacy path.</summary>
    private void RouteCaptureToBluetoothScoApi31(AudioManager am, AudioDeviceInfo sco)
    {
        try
        {
            if (!am.SetCommunicationDevice(sco))
                Log.Warn(Tag, "[echo] SetCommunicationDevice returned false — waiting anyway");
            _commDeviceSet = true;

            var deadline = Environment.TickCount64 + ScoTimeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                if (am.CommunicationDevice is not null)
                {
                    Log.Info(Tag, "[echo] bluetooth SCO routed as communication device");
                    return;
                }
                Thread.Sleep(100);
            }
            throw new InvalidOperationException(
                "Bluetooth communication device did not activate within 4 s — no headset mic found. Is the Bluetooth headset connected?");
        }
        catch { ReleaseBluetoothRouting(); throw; }
    }

    private static AudioDeviceInfo? FindScoCommunicationDevice(AudioManager am)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31))
            return null;   // legacy path never consults communication devices (CA1416 guard)

        foreach (var device in am.AvailableCommunicationDevices)
        {
            if (device.Type == AudioDeviceType.BluetoothSco)
                return device;
        }
        return null;
    }

    private static bool HasBluetoothInput(AudioManager am)
    {
        var devices = am.GetDevices(GetDevicesTargets.Outputs) ?? Array.Empty<AudioDeviceInfo>();
        foreach (var device in devices)
        {
            if (device.Type == AudioDeviceType.BluetoothSco)
                return true;
        }
        return false;
    }

    private void ReleaseBluetoothRouting()
    {
        AudioManager? am = _audio;      // from the field — Start may fail halfway through
        if (am is null) return;
        try
        {
            if (_commDeviceSet && OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                am.ClearCommunicationDevice();
                _commDeviceSet = false;
            }
            if (_scoStarted && !OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                am.BluetoothScoOn = false;
                am.StopBluetoothSco();
                _scoStarted = false;
            }
            am.Mode = Mode.Normal;
        }
        catch { /* best-effort teardown */ }
    }

    // ---- stock mic effects ---------------------------------------------------

    /// <summary>Android's stock mic processing fights an amplified passthrough.
    /// AutomaticGainControl rides the loop gain up (~20 dB on some devices —
    /// enough to howl BELOW unity master volume, as reported on-device); a
    /// hearing aid's gain authority must be the user's own sliders, so AGC is
    /// disabled on every route. The stock AcousticEchoCanceler subtracts a big
    /// chunk of the phone's own speaker from the mic signal — it only has a
    /// reference model for that speaker, so it goes on exactly where the phone
    /// speaker is the output (the built-in fallback route) and stays off with
    /// headsets to keep the passthrough untouched. Decided once per Start;
    /// plugging a headset mid-run takes effect on the next start.</summary>
    private void ConfigureMicEffects(CaptureRoute route)
    {
        var session = _record!.AudioSessionId;

        if (AutomaticGainControl.IsAvailable)
        {
            try
            {
                _agc = AutomaticGainControl.Create(session);
                _agc?.SetEnabled(false);
                Log.Info(Tag, "[echo] mic AGC disabled");
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"[echo] AGC disable failed: {ex.Message}");
            }
        }

        if (route == CaptureRoute.BuiltIn && AcousticEchoCanceler.IsAvailable)
        {
            try
            {
                _aec = AcousticEchoCanceler.Create(session);
                _aec?.SetEnabled(true);
                Log.Info(Tag, "[echo] AEC enabled · open speaker route");
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"[echo] AEC enable failed: {ex.Message}");
            }
        }
    }

    private void ReleaseMicEffects()
    {
        try { _agc?.Release(); } catch { /* already released with the session */ }
        try { _aec?.Release(); } catch { /* already released with the session */ }
        _agc = null;
        _aec = null;
    }

    // The stand-in for PortAudio's native callback thread: pull from the HAL, push to the bridge.
    private void DeviceLoop()
    {
        var chunk = new short[_framesPerRead];
        while (!_stopping)
        {
            int shorts = _record!.Read(chunk, 0, chunk.Length);   // blocking: waits for 10 ms of mic data
            if (shorts < 0)
            {
                _deviceError = new InvalidOperationException($"AudioRecord.Read failed with code {shorts}.");
                break;
            }
            if (shorts == 0) { Thread.Sleep(2); continue; }

            int written = _bridge.TryWrite(chunk, 0, shorts);
            if (written < shorts)
                Interlocked.Add(ref _deviceOverruns, shorts - written);   // lost FRAMES (mono: 1 short = 1 frame)
        }
    }

    public void Dispose() => Stop();
}
