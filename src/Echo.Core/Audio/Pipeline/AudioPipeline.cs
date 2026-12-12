using Echo.Core.Audio;

namespace Echo.Core.Audio.Pipeline;

/// <summary>
/// Orchestrates mic → ring buffer → stages → headset on two dedicated threads.
/// Drop policy: when the ring is full we drop the newest frames instead of blocking
/// the capture thread — for passthrough, growing latency is worse than losing samples.
/// Phase 4 adds a high-water-mark flush to resync after sustained overload.
/// </summary>
public sealed class AudioPipeline : IAudioEngine, IDisposable
{
    private readonly IMicrophoneSource _source;
    private readonly IHeadsetSink _sink;
    private readonly IAudioStage[] _stages;
    private readonly SpscRingBuffer _ring;
    private readonly int _burstFrames;
    private readonly object _gate = new();

    private Thread? _captureThread;
    private Thread? _processThread;
    private volatile bool _stopping;
    private EngineState _state = EngineState.Stopped;

    private long _framesProcessed;
    private long _overruns;
    private long _underruns;

    public AudioPipeline(
        IMicrophoneSource source,
        IHeadsetSink sink,
        AudioFormat format,
        IAudioStage[]? stages = null,
        int burstFrames = 480,    // 10 ms at 48 kHz — unit of work per loop iteration
        int ringCapacity = 8192)  // ~170 ms headroom, must be a power of two
    {
        _source = source;
        _sink = sink;
        Format = format;
        _stages = stages ?? [];
        _burstFrames = burstFrames;
        _ring = new SpscRingBuffer(ringCapacity);
    }

    public AudioFormat Format { get; }

    public EngineState State { get { lock (_gate) return _state; } }

    public Exception? LastError { get; private set; }

    public event EventHandler? StateChanged;

    public PipelineMetrics Metrics => new(
        Interlocked.Read(ref _framesProcessed),
        Interlocked.Read(ref _overruns),
        Interlocked.Read(ref _underruns));

    public void Start()
    {
        EngineState current = State;
        if (current is EngineState.Starting or EngineState.Running or EngineState.Stopping) return;

        // A failed attempt may have left devices half-open (e.g. the sink opened,
        // then the mic threw) — tear them down exactly like Stop() would, so a
        // retry starts from a clean slate.
        if (current == EngineState.Failed)
        {
            _stopping = true;
            _captureThread?.Join(500);
            _processThread?.Join(500);
            _captureThread = null;
            _processThread = null;
            try { _source.Stop(); _sink.Stop(); }
            catch { /* best-effort teardown; the device may already be closed */ }
        }

        // Fresh attempt: drop the stale error. The red banner describes the
        // previous attempt only; if this one fails, Start's catch block sets a
        // new LastError immediately.
        LastError = null;

        TransitionTo(EngineState.Starting);
        try
        {
            _sink.Start();
            _source.Start();
            _stopping = false;
            _captureThread = NewThread(CaptureLoop, "echo-capture");
            _processThread = NewThread(ProcessLoop, "echo-process");
            _captureThread.Start();
            _processThread.Start();
            TransitionTo(EngineState.Running);
        }
        catch (Exception ex)
        {
            LastError = ex;
            TransitionTo(EngineState.Failed);
        }
    }

    public void Stop()
    {
        if (State is not (EngineState.Running or EngineState.Failed)) return;
        if (State == EngineState.Running) TransitionTo(EngineState.Stopping);

        _stopping = true;
        _captureThread?.Join(500);
        _processThread?.Join(500);
        _captureThread = null;
        _processThread = null;

        try { _source.Stop(); _sink.Stop(); }
        catch { /* best-effort teardown; the device may already be closed */ }

        TransitionTo(EngineState.Stopped);
    }

    public void Dispose() => Stop();

    private static Thread NewThread(ThreadStart body, string name) =>
        new(body) { Name = name, IsBackground = true, Priority = ThreadPriority.AboveNormal };

    private void CaptureLoop()
    {
        var buffer = new short[_burstFrames];
        while (!_stopping)
        {
            int frames;
            try { frames = _source.Read(buffer, _burstFrames, 50); }
            catch (Exception ex) { Fail(ex); return; }

            if (frames > 0 && _ring.TryWrite(buffer, 0, frames) < frames)
                Interlocked.Increment(ref _overruns);   // ring full → newest frames dropped
        }
    }

    private void ProcessLoop()
    {
        var buffer = new short[_burstFrames];
        while (!_stopping)
        {
            int frames = _ring.TryRead(buffer, 0, _burstFrames);
            if (frames == 0)
            {
                Interlocked.Increment(ref _underruns);
                Thread.Sleep(2);   // TODO(Phase 4): replace polling with a semaphore wake-up
                continue;
            }

            foreach (var stage in _stages)
                frames = stage.Process(buffer, frames);

            try { _sink.Write(buffer, frames); }
            catch (Exception ex) { Fail(ex); return; }

            Interlocked.Add(ref _framesProcessed, frames);
        }
    }

    private void Fail(Exception ex)
    {
        LastError = ex;
        _stopping = true;
        TransitionTo(EngineState.Failed);
    }

    private void TransitionTo(EngineState next)
    {
        EventHandler? handlers;
        lock (_gate)
        {
            if (_state == next) return;
            _state = next;
            handlers = StateChanged;
        }
        handlers?.Invoke(this, EventArgs.Empty);
    }
}
