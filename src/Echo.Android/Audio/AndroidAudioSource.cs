// src/Echo.Android/Audio/AndroidAudioSource.cs
using System.Threading;
using Android.App;
using Android.Content;
using Android.Media;
using Android.Media.Audiofx;
using Android.Util;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;
using AudioFormat = Echo.Core.Audio.AudioFormat;

namespace Echo.Android.Audio;

/// <summary>
/// Adapter: microphone via AudioRecord. Android capture has no callback thread —
/// we provide one: a background thread performs blocking Read() calls and pushes
/// frames into the same lock-free SPSC bridge the pipeline drains via the port.
///
/// Routing (Patch 11 wired-first, Patch 26 input-first): the capture route is
/// chosen before AudioRecord opens, and — the patch 26 change — the AudioRecord
/// is then PINNED to an input device via SetPreferredDevice. Patch 11 decided
/// the route from the output list alone and left capture to Android's default:
/// with plain headphones attached the phone's built-in mic was captured, and
/// the device report heard phone-handling noise in the headset and concluded
/// the app "uses both mics" — there is one AudioRecord, but nobody had told
/// it which device to bind to. Now the input list is consulted first: a wired
/// (3.5 mm or USB-C) headset with a mic is pinned outright — full-band audio
/// both directions, none of the SCO latency. The settings toggle
/// (IAppSettings.AllowPhoneMic, default off) is the user's override: on, the
/// phone's built-in mic is preferred — phone on the table, headset on the
/// ears; off, the headset mic is the rule and the phone mic fills in only
/// when the connected headset has none (an earpiece or plain headphones).
/// Only when nothing wired is attached does capture reach for the Bluetooth
/// SCO/HFP link, which Android keeps off for media apps — Start() then
/// activates it (the old behavior, unchanged) and waits for the SCO input
/// device, which is pinned too once it appears. With no headset at all the
/// built-in mic + speaker route starts instead of failing — the howl guard
/// (<see cref="FeedbackSuppressorStage"/>) and the home-page warning are what
/// make that safe. Previously Start() force-routed Bluetooth SCO on every
/// launch: with a wired headset plugged the SCO toast popped, the route was
/// hijacked off the cable, and Start could fail outright.
/// </summary>
internal sealed class AndroidAudioSource : IMicrophoneSource, IDisposable
{
    private const string Tag = "echo";
    private const int BridgeCapacity = 8192;   // power of two · ~170 ms headroom at 48 kHz mono
    private const int ScoTimeoutMs = 4000;     // SCO setup typically takes 1-2 s

    private readonly SpscRingBuffer _bridge = new(BridgeCapacity);
    private readonly int _framesPerRead;
    private readonly IAppSettings _settings;   // AllowPhoneMic is read per Start — the toggle applies from the next Start listening
    private AudioRecord? _record;
    private AudioManager? _audio;
    private AutomaticGainControl? _agc;
    private AcousticEchoCanceler? _aec;
    private AudioDeviceInfo? _preferredInput;  // resolved by RouteCapture, bound after AudioRecord construction
    private bool _scoStarted;
    private bool _commDeviceSet;   // API 31+: communication device was routed (paired with _scoStarted)
    private Thread? _deviceThread;
    private volatile bool _stopping;
    private volatile Exception? _deviceError;
    private long _deviceOverruns;

    /// <summary>The capture route Start() settled on, for logs and effects decisions.</summary>
    private enum CaptureRoute { WiredHeadset, WiredHeadphones, BluetoothSco, BuiltIn }

    public AudioFormat Format { get; }

    public AndroidAudioSource(AudioFormat format, IAppSettings settings)
    {
        Format = format;
        _settings = settings;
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

        // Patch 26: bind the record to the device the route decision picked.
        // AudioSource.Mic alone is only a hint — several devices keep it on
        // the built-in mic even with a wired headset attached, which is
        // exactly the "phone mic audible in the headset" device report.
        if (_preferredInput is not null)
        {
            if (_record.SetPreferredDevice(_preferredInput))
                Log.Info(Tag, $"[echo] mic pinned to {_preferredInput.Type} · {_preferredInput.ProductName}");
            else
                Log.Warn(Tag, "[echo] preferred mic device was rejected — Android's default routing applies");
        }

        ConfigureMicEffects(route == CaptureRoute.BuiltIn && OutputIsPhoneSpeaker(_audio));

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

    /// <summary>Picks the capture route from what is attached and resolves the
    /// input device to pin. Patch 26: the INPUT list is consulted first — a
    /// wired headset with a mic appears there as its own device, and pinning
    /// it via SetPreferredDevice is what actually moves capture off the
    /// built-in mic (Android's default for AudioSource.Mic is only a hint).
    /// Order: the settings toggle (phone mic preferred) → wired headset mic →
    /// wired-headset output without an input device (mic undetected) → plain
    /// headphones (cable, no mic) → Bluetooth SCO → built-in fallback. The
    /// BuiltIn route is logged with its reason, so logcat always says which
    /// mic is capturing and why.</summary>
    private CaptureRoute RouteCapture()
    {
        var am = _audio!;
        AudioDeviceInfo[]? inputs = null;
        AudioDeviceInfo[]? outputs = null;
        try { inputs = am.GetDevices(GetDevicesTargets.Inputs); }
        catch { /* a weird AudioManager state falls through to the outputs view */ }
        try { outputs = am.GetDevices(GetDevicesTargets.Outputs); }
        catch { /* a weird AudioManager state routes via the fallback below */ }

        bool allowPhoneMic = _settings.AllowPhoneMic;

        AudioDeviceInfo? builtInMic = FindInput(inputs, AudioDeviceType.BuiltinMic);
        AudioDeviceInfo? wiredMic = FindInput(inputs, AudioDeviceType.WiredHeadset)
            ?? (OperatingSystem.IsAndroidVersionAtLeast(26)
                ? FindInput(inputs, AudioDeviceType.UsbHeadset)
                : null);

        bool wiredHeadsetOutput = HasOutput(outputs, AudioDeviceType.WiredHeadset)
            || (OperatingSystem.IsAndroidVersionAtLeast(26)
                && HasOutput(outputs, AudioDeviceType.UsbHeadset));
        bool wiredHeadphonesOutput = HasOutput(outputs, AudioDeviceType.WiredHeadphones);

        _preferredInput = null;

        // The settings toggle (device report round): an explicit preference
        // for the phone's own mic — "phone on the table, headset on the ears".
        // It wins over every headset mic; with it off (the default) the
        // headset mic is the rule and the phone mic only fills in when there
        // is nothing else to capture from.
        if (allowPhoneMic && builtInMic is not null)
        {
            _preferredInput = builtInMic;
            Log.Info(Tag, "[echo] route: phone mic preferred (settings) · headset mic ignored");
            return CaptureRoute.BuiltIn;
        }

        if (wiredMic is not null)
        {
            // 3.5 mm (or USB-C) headset whose MIC Android actually exposes.
            // Pinning it is the fix for the built-in-mic capture the device
            // report heard: the cable wins the input, not just the output.
            _preferredInput = wiredMic;
            Log.Info(Tag, "[echo] route: wired headset mic · input device will be pinned");
            return CaptureRoute.WiredHeadset;
        }

        if (wiredHeadsetOutput)
        {
            // Outputs advertise a headset with a mic but the input list has
            // no wired input device — the connector's mic contact is dead or
            // the plug standard doesn't match (CTIA/OMTP). Playback stays on
            // the cable; capture falls to the built-in mic by necessity, with
            // the reason in the log instead of a silent default.
            Log.Info(Tag, "[echo] route: wired headset output · no headset mic found — phone mic by necessity");
            if (builtInMic is not null) _preferredInput = builtInMic;
            return CaptureRoute.BuiltIn;
        }

        if (wiredHeadphonesOutput)
        {
            // Wired headphones without a mic: output on the cable, capture on
            // the built-in mic. The earphones seal into the ear and the mic sits
            // on the phone body — no meaningful loop.
            Log.Info(Tag, "[echo] route: wired headphones · phone mic (no headset mic on the cable)");
            if (builtInMic is not null) _preferredInput = builtInMic;
            return CaptureRoute.WiredHeadphones;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            var sco = FindScoCommunicationDevice(am);
            if (sco is null)
            {
                Log.Info(Tag, "[echo] route: built-in mic + speaker · no headset found");
                if (builtInMic is not null) _preferredInput = builtInMic;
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
            if (builtInMic is not null) _preferredInput = builtInMic;
            return CaptureRoute.BuiltIn;
        }
        RouteCaptureToBluetoothScoLegacy(am);
        return CaptureRoute.BluetoothSco;
    }

    private static AudioDeviceInfo? FindInput(AudioDeviceInfo[]? devices, AudioDeviceType type)
    {
        if (devices is null) return null;
        foreach (AudioDeviceInfo device in devices)
            if (device.Type == type) return device;
        return null;
    }

    /// <summary>True when what the user hears leaves the phone's own speaker —
    /// the only output the stock AcousticEchoCanceler has a reference model
    /// for. Any headset output (wired, USB, Bluetooth) turns it off: with the
    /// phone mic preferred by the settings toggle but a headset on the ears,
    /// the canceller has nothing to subtract and stays out of the path
    /// (previously the decision rode on the route enum alone, which conflated
    /// "built-in mic" with "open speaker").</summary>
    private static bool OutputIsPhoneSpeaker(AudioManager am)
    {
        try
        {
            AudioDeviceInfo[]? outputs = am.GetDevices(GetDevicesTargets.Outputs);
            if (outputs is null) return true;   // cannot disprove — the old BuiltIn rule
            foreach (AudioDeviceInfo device in outputs)
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(26) &&
                    device.Type == AudioDeviceType.UsbHeadset)
                    return false;
                switch (device.Type)
                {
                    case AudioDeviceType.WiredHeadset:
                    case AudioDeviceType.WiredHeadphones:
                    case AudioDeviceType.BluetoothA2dp:
                    case AudioDeviceType.BluetoothSco:
                        return false;
                }
            }
            return true;
        }
        catch
        {
            return true;   // cannot disprove — the old BuiltIn rule
        }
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
                if (HasBluetoothInput(am)) { PreferScoInput(am); return; }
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
                    PreferScoInput(am);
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

    /// <summary>Pins the SCO input device once the link is up, so the record
    /// binds to the headset's Bluetooth mic instead of whatever AudioSource.Mic
    /// defaults to. The communication-device routing usually gets there on its
    /// own — this is the same belt-and-braces the wired path applies; when the
    /// input list has not caught up yet the routing still stands (best-effort).</summary>
    private void PreferScoInput(AudioManager am)
    {
        try
        {
            AudioDeviceInfo? sco = FindInput(am.GetDevices(GetDevicesTargets.Inputs), AudioDeviceType.BluetoothSco);
            if (sco is not null)
            {
                _preferredInput = sco;
                Log.Info(Tag, "[echo] bluetooth SCO input device will be pinned");
            }
        }
        catch { /* routing via the communication device still applies */ }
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
    /// speaker is the output (patch 26 checks the OUTPUT list, not the route
    /// label: with the phone mic preferred in settings but a headset on the
    /// ears, the canceller has nothing to subtract and stays off). Decided once
    /// per Start; plugging a headset mid-run takes effect on the next start.</summary>
    private void ConfigureMicEffects(bool openSpeakerRoute)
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

        if (openSpeakerRoute && AcousticEchoCanceler.IsAvailable)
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
