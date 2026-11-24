using System.Runtime.InteropServices;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using PortAudioSharp;

namespace Echo.Desktop.Audio;

/// <summary>
/// Adapter: microphone via PortAudio. The device's audio thread pushes frames into a
/// lock-free SPSC ring; the pipeline thread drains it through the IMicrophoneSource port.
/// </summary>
internal sealed class PortAudioSource : IMicrophoneSource, IDisposable
{
    private const int BridgeCapacity = 8192;   // power of two · ~170 ms headroom at 48 kHz mono

    private readonly SpscRingBuffer _bridge = new(BridgeCapacity);
    private readonly short[] _scratch = new short[BridgeCapacity];
    private readonly PortAudioSharp.Stream.Callback _onDeviceData;   // rooted: native code holds this pointer
    private PortAudioSharp.Stream? _stream;
    private long _deviceOverruns;

    public AudioFormat Format { get; }

    public PortAudioSource(AudioFormat format)
    {
        Format = format;
        _onDeviceData = OnDeviceData;
    }

    public void Start()
    {
        PortAudioRuntime.EnsureInitialized();

        int deviceIndex = PortAudio.DefaultInputDevice;
        int device = PortAudio.DefaultInputDevice;
        
        //DeviceIndex device = PortAudio.DefaultInputDevice;
        DeviceInfo info = PortAudio.GetDeviceInfo(device);
        if (info.maxInputChannels < 1)
            throw new InvalidOperationException($"No microphone found on device '{info.name}'.");

        var parameters = new StreamParameters
        {
            device = device,
            channelCount = 1,
            sampleFormat = SampleFormat.Int16,
            suggestedLatency = info.defaultLowInputLatency,
            hostApiSpecificStreamInfo = IntPtr.Zero,
        };

        _stream = new PortAudioSharp.Stream(
            inParams: parameters,
            outParams: null,
            sampleRate: Format.SampleRate,
            framesPerBuffer: 0,
            streamFlags: StreamFlags.NoFlag,
            callback: _onDeviceData,
            userData: IntPtr.Zero);
        _stream.Start();

        Console.WriteLine($"[echo] mic: \"{info.name}\" · suggested low latency {info.defaultLowInputLatency} s");
    }

    public void Stop()
    {
        _stream?.Stop();
        _stream?.Close();
        _stream = null;
        Console.WriteLine($"[echo] mic stopped · device-side overruns: {_deviceOverruns}");
    }

    public int Read(short[] buffer, int frames, int timeoutMs)
    {
        if (_stream is null)
            throw new InvalidOperationException("PortAudioSource.Read called before Start().");

        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            // Adaptive partial read: drain exactly what the device has produced so far.
            // This is what keeps latency from creeping upward under sustained load.
            int available = (int)Math.Min(_bridge.Count, frames);
            if (available > 0)
                return _bridge.TryRead(buffer, 0, available);

            if (Environment.TickCount64 >= deadline) return 0;
            Thread.Sleep(2);
        }
    }

    // PortAudioSource.cs — same pattern, opposite direction
    private StreamCallbackResult OnDeviceData(IntPtr input, IntPtr output, uint frameCount,
        ref StreamCallbackTimeInfo timeInfo, StreamCallbackFlags statusFlags, IntPtr userData)
    {
        const int BytesPerFrame = sizeof(short);

        int frames = (int)frameCount;
        int framesDone = 0;
        while (framesDone < frames)
        {
            int chunk = Math.Min(frames - framesDone, _scratch.Length);
            Marshal.Copy(input + framesDone * BytesPerFrame, _scratch, 0, chunk);

            int written = _bridge.TryWrite(_scratch, 0, chunk);
            if (written < chunk)
                Interlocked.Add(ref _deviceOverruns, chunk - written);   // count lost FRAMES, not chunks

            framesDone += chunk;
        }
        return StreamCallbackResult.Continue;
    }
    
    public void Dispose() => Stop();
}
