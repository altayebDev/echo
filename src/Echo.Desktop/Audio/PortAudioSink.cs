using System.Runtime.InteropServices;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using PortAudioSharp;

namespace Echo.Desktop.Audio;

/// <summary>
/// Adapter: headphone output via PortAudio. The device's audio thread calls back when
/// it needs frames; we hand it what the pipeline wrote into the bridge ring, zero-filling
/// any shortfall with silence — silence always beats garbage.
///
/// Patch 12: reports bridge telemetry (ISinkTelemetry) so the pipeline's headroom
/// controller can keep ~60 ms pre-rolled here too — the bridge is the playback
/// reservoir on desktop, so its depth is the honest "buffered level".
/// </summary>
internal sealed class PortAudioSink : IHeadsetSink, ISinkTelemetry, IDisposable
{
    private const int BridgeCapacity = 8192;

    private readonly SpscRingBuffer _bridge = new(BridgeCapacity);
    private readonly short[] _scratch = new short[BridgeCapacity];
    private readonly PortAudioSharp.Stream.Callback _onDeviceNeedsData;
    private PortAudioSharp.Stream? _stream;
    private long _silenceUnderruns;
    private long _droppedFrames;

    public AudioFormat Format { get; }

    // ---- ISinkTelemetry ----------------------------------------------------

    public int BufferFrames => BridgeCapacity;

    public int UnderrunCount => (int)Interlocked.Read(ref _silenceUnderruns);

    public int EstimatedBufferedFrames => (int)_bridge.Count;

    public PortAudioSink(AudioFormat format)
    {
        Format = format;
        _onDeviceNeedsData = OnDeviceNeedsData;
    }

    public void Start()
    {
        PortAudioRuntime.EnsureInitialized();

        int deviceIndex = PortAudio.DefaultInputDevice;
        int device = PortAudio.DefaultOutputDevice;
        
        //DeviceIndex device = PortAudio.DefaultOutputDevice;
        DeviceInfo info = PortAudio.GetDeviceInfo(device);
        if (info.maxOutputChannels < 1)
            throw new InvalidOperationException($"No output channels found on device '{info.name}'.");

        var parameters = new StreamParameters
        {
            device = device,
            channelCount = 1,
            sampleFormat = SampleFormat.Int16,
            suggestedLatency = info.defaultLowOutputLatency,
            hostApiSpecificStreamInfo = IntPtr.Zero,
        };

        _stream = new PortAudioSharp.Stream(
            inParams: null,
            outParams: parameters,
            sampleRate: Format.SampleRate,
            framesPerBuffer: 0,
            streamFlags: StreamFlags.NoFlag,
            callback: _onDeviceNeedsData,
            userData: IntPtr.Zero);
        _stream.Start();

        Console.WriteLine($"[echo] headphones: \"{info.name}\" · suggested low latency {info.defaultLowOutputLatency} s");
    }

    public void Stop()
    {
        _stream?.Stop();
        _stream?.Close();
        _stream = null;
        Console.WriteLine($"[echo] headphones stopped · silence underruns: {_silenceUnderruns} · dropped frames: {_droppedFrames}");
    }

    public void Write(short[] buffer, int frames)
    {
        if (_stream is null)
            throw new InvalidOperationException("PortAudioSink.Write called before Start().");

        int written = _bridge.TryWrite(buffer, 0, frames);
        if (written < frames)
            Interlocked.Add(ref _droppedFrames, frames - written);   // real-time drop policy
    }

    // PortAudioSink.cs
    private StreamCallbackResult OnDeviceNeedsData(IntPtr input, IntPtr output, uint frameCount,
        ref StreamCallbackTimeInfo timeInfo, StreamCallbackFlags statusFlags, IntPtr userData)
    {
        const int BytesPerFrame = sizeof(short);   // Int16 + mono

        int frames = (int)frameCount;
        int framesDone = 0;
        while (framesDone < frames)
        {
            int chunk = Math.Min(frames - framesDone, _scratch.Length);

            int read = _bridge.TryRead(_scratch, 0, chunk);
            if (read < chunk)
            {
                Array.Clear(_scratch, read, chunk - read);
                Interlocked.Increment(ref _silenceUnderruns);
            }

            Marshal.Copy(_scratch, 0, output + framesDone * BytesPerFrame, chunk);
            framesDone += chunk;
        }
        return StreamCallbackResult.Continue;
    }
    
    public void Dispose() => Stop();
}
