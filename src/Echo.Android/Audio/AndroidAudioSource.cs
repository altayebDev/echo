// src/Echo.Android/Audio/AndroidAudioSource.cs
using System.Threading;
using Android.App;
using Android.Content;
using Android.Media;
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
/// Bluetooth routing: a headset's mic lives on the SCO/HFP telephony link, which
/// Android keeps OFF for media apps. Start() activates it (MODE_IN_COMMUNICATION →
/// startBluetoothSco) and waits for the SCO input device to appear, so capture and
/// playback both go through the headset.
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
    private bool _scoStarted;
    private bool _commDeviceSet;   // API 31+: communication device was routed (paired with _scoStarted)
    private Thread? _deviceThread;
    private volatile bool _stopping;
    private volatile Exception? _deviceError;
    private long _deviceOverruns;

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

        RouteCaptureToBluetoothHeadset();

        int minBytes = AudioRecord.GetMinBufferSize(Format.SampleRate, ChannelIn.Mono, Encoding.Pcm16bit);
        if (minBytes <= 0)
            throw new InvalidOperationException(
                $"AudioRecord.GetMinBufferSize rejected {Format.SampleRate} Hz mono PCM16 on this device.");

        int bytesPerFrame = Format.Channels * Format.BitsPerSample / 8;            // mono 16-bit → 2
        int bufferBytes = Math.Max(minBytes, bytesPerFrame * _framesPerRead * 4);  // ≥ 40 ms headroom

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

        _record.StartRecording();
        _stopping = false;
        _deviceError = null;

        _deviceThread = new Thread(DeviceLoop)
        {
            Name = "echo-mic", IsBackground = true, Priority = ThreadPriority.AboveNormal,
        };
        _deviceThread.Start();

        Log.Info(Tag, $"[echo] mic started · AudioRecord {Format.SampleRate} Hz mono PCM16 · buffer {bufferBytes} B · SCO route active");
    }

    public void Stop()
    {
        _stopping = true;
        try { _record?.Stop(); } catch { /* may already be stopped */ }   // unblocks a pending Read
        _deviceThread?.Join(500);
        _deviceThread = null;
        try { _record?.Release(); } catch { /* best-effort teardown */ }
        _record = null;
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

    /// <summary>Turns on the SCO/HFP link so AudioRecord captures the headset mic.
    /// Inherent side effect: the headset's OUTPUT also switches from A2DP to SCO.</summary>
    private void RouteCaptureToBluetoothHeadset()
    {
        var am = _audio!;
        try
        {
            if (!am.IsBluetoothScoAvailableOffCall)
                Log.Warn(Tag, "[echo] device reports no off-call SCO support — trying anyway");

            am.Mode = Mode.InCommunication;

            if (!OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                // legacy SCO control (API 23-30): explicit start + poll, unchanged behavior
                am.StartBluetoothSco();
                am.BluetoothScoOn = true;
                _scoStarted = true;

                var deadline = Environment.TickCount64 + ScoTimeoutMs;   // 4000ms
                while (Environment.TickCount64 < deadline)
                {
                    if (HasBluetoothInput(am)) { Log.Info(Tag, "[echo] bluetooth SCO input ready"); return; }
                    Thread.Sleep(100);
                }
                throw new InvalidOperationException(
                    "Bluetooth SCO link did not come up within 4 s — no headset mic found. Is the Bluetooth headset connected?");
            }
            else
            {
                // modern routing (API 31+): communication device API replaces manual SCO toggling
                var sco = FindScoCommunicationDevice(am)
                    ?? throw new InvalidOperationException(
                        "Bluetooth headset mic not found among communication devices. Is the Bluetooth headset connected?");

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
