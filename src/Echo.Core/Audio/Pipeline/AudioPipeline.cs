using System.Diagnostics;
using Echo.Core.Audio;

namespace Echo.Core.Audio.Pipeline;

/// <summary>
/// Orchestrates mic → ring buffer → stages → headset on two dedicated threads.
/// Drop policy: when the ring is full we drop the newest frames instead of blocking
/// the capture thread — for passthrough, growing latency is worse than losing samples.
///
/// Phase 5.1 playback headroom: the on-device logcat showed the sink starving at
/// every mix cycle for whole sessions on every route. The chain was feeding the
/// track just-in-time with zero sustained margin, so any capture-cadence jitter
/// burned the priming and the track then lived in a self-sustaining underrun
/// lockstep (blocking Write returns instantly on a dry buffer, and the old
/// Sleep(2) poll added latency to every burst). Three structural fixes:
/// <list type="number">
/// <item>Pre-roll: the process loop lets ~<see cref="DefaultPrimeFrames"/> of real
/// audio accumulate in the ring before the first Write, so playback starts on a
/// fed buffer instead of on fumes.</item>
/// <item>Headroom controller: with an <see cref="ISinkTelemetry"/> sink the loop
/// keeps riding ring data ahead of the play clock until the estimated device
/// buffer level reaches the pre-roll target — the mix side always finds data.
/// Sinks without telemetry keep the old pure blocking-Write pacing. The top-up
/// is bounded to the prime target per pass (patch 13): a deficit the estimate
/// can never repay (it clamps at zero) must not swallow the loop — the main
/// path has to keep breathing for pace logging and stop responsiveness.</item>
/// <item>Semaphore wake: the capture thread signals new data and the process
/// thread waits on it (bounded), instead of polling with Sleep(2).</item>
/// </list>
/// A periodic pace line and stop-time metrics go through the optional
/// diagnostic log sink, so the next logcat can attribute any residual
/// starvation to capture (ring always empty) or processing (ring always full).
/// Patch 13: NOTHING is logged from the steady-state audio path. The patch 12
/// logcat showed the per-underrun log lines (and the per-Write telemetry poll
/// they rode on) throttling the process loop to ~74 % of realtime on-device —
/// 10 ms of audio per burst plus ~4 ms of per-Write overhead is a starvation
/// feedback loop. Underrun totals now surface only in the pace line and the
/// stop-time metrics, which are the lines the field diagnosis actually needs.
/// </summary>
public sealed class AudioPipeline : IAudioEngine, IDisposable
{
    /// <summary>Pre-roll / headroom target: 60 ms at 48 kHz — enough to ride out
    /// mix-cycle jitter and capture wake latency, cheap enough for passthrough.</summary>
    public const int DefaultPrimeFrames = 2880;

    private readonly IMicrophoneSource _source;
    private readonly IHeadsetSink _sink;
    private readonly IAudioStage[] _stages;
    private readonly SpscRingBuffer _ring;
    private readonly int _burstFrames;
    private readonly int _primeFrames;
    private readonly int _pumpBurstsPerPass;
    private readonly double _paceLogSeconds;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _dataAvailable = new(0);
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
        int ringCapacity = 8192,  // ~170 ms headroom, must be a power of two
        int primeFrames = DefaultPrimeFrames,
        double paceLogSeconds = 5.0,
        Action<string>? diagnosticLog = null)
    {
        _source = source;
        _sink = sink;
        Format = format;
        _stages = stages ?? [];
        _burstFrames = burstFrames;
        _ring = new SpscRingBuffer(ringCapacity);
        // The target must be reachable inside the ring, and at least one burst.
        _primeFrames = Math.Max(burstFrames, Math.Min(primeFrames, ringCapacity / 2));
        // One pass may move at most the prime target into the device buffer; a
        // deeper deficit is repaid over consecutive passes instead of swallowing
        // the main loop (patch 13 lockstep: the controller ran the whole session).
        _pumpBurstsPerPass = Math.Max(1, _primeFrames / burstFrames);
        _paceLogSeconds = paceLogSeconds;
        _log = diagnosticLog ?? (_ => { });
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

        // The one-line summary the next logcat needs: ring overruns rising means
        // the process side cannot keep up (CPU); ring starves rising means the
        // capture side cannot keep up (mic/HAL); both near zero with sink
        // underruns means pacing/phase — the headroom controller's domain.
        _log($"[echo] pipeline stopped · frames {Interlocked.Read(ref _framesProcessed)} · " +
             $"ring overruns {Interlocked.Read(ref _overruns)} · ring starves {Interlocked.Read(ref _underruns)}" +
             (_sink is ISinkTelemetry t ? $" · sink underruns {t.UnderrunCount}" : ""));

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

            if (frames > 0)
            {
                if (_ring.TryWrite(buffer, 0, frames) < frames)
                    Interlocked.Increment(ref _overruns);   // ring full → newest frames dropped
                _dataAvailable.Release();                   // wake the process loop
            }
        }
    }

    private void ProcessLoop()
    {
        var buffer = new short[_burstFrames];
        var paceClock = Stopwatch.StartNew();
        long paceFrames = 0;
        bool primed = false;

        while (!_stopping)
        {
            if (!primed)
            {
                // Pre-roll: hold playback until ~PrimeFrames of real audio is in
                // the ring, so the first writes sprint onto a fed track. Bounded —
                // a silent room or a slow SCO link still starts within a second.
                var primeDeadline = DateTime.UtcNow.AddSeconds(1);
                while (!_stopping && _ring.Count < _primeFrames && DateTime.UtcNow < primeDeadline)
                    _dataAvailable.Wait(20);
                if (_stopping) break;
                primed = true;
            }

            // The ring is the source of truth; the semaphore is only an
            // accelerator. Re-checking Count after every Wait timeout means a
            // release that was consumed elsewhere (e.g. by the pre-roll) can
            // never strand data in the ring.
            if (_ring.Count == 0 && !_dataAvailable.Wait(100)) continue;   // quiet room
            while (_dataAvailable.CurrentCount > 0) _dataAvailable.Wait(0);

            int frames = _ring.TryRead(buffer, 0, _burstFrames);
            if (frames == 0)
            {
                Interlocked.Increment(ref _underruns);
                continue;
            }

            foreach (var stage in _stages)
                frames = stage.Process(buffer, frames);

            try { _sink.Write(buffer, frames); }
            catch (Exception ex) { Fail(ex); return; }

            Interlocked.Add(ref _framesProcessed, frames);
            paceFrames += frames;

            // Headroom controller: ride ahead of the play clock while the sink
            // can tell us its buffer level. Each top-up burst moves ring data
            // into the device buffer (FIFO order preserved, total latency
            // unchanged) so the mixer never reaches a dry buffer. Bounded per
            // pass: an estimate pinned at zero (a deficit already written off as
            // silence) must not take the main loop hostage — the pace line below
            // only runs from the main path, and the patch 12 logcat showed the
            // unbounded controller running entire sessions from inside itself.
            if (_sink is ISinkTelemetry telem)
            {
                int pumpBursts = 0;
                while (!_stopping && pumpBursts < _pumpBurstsPerPass &&
                       telem.EstimatedBufferedFrames < _primeFrames &&
                       _ring.TryRead(buffer, 0, _burstFrames) > 0)
                {
                    int f = _burstFrames;
                    foreach (var stage in _stages)
                        f = stage.Process(buffer, f);

                    try { _sink.Write(buffer, f); }
                    catch (Exception ex) { Fail(ex); return; }

                    Interlocked.Add(ref _framesProcessed, f);
                    paceFrames += f;
                    pumpBursts++;
                }
            }

            if (_paceLogSeconds > 0 && paceClock.Elapsed.TotalSeconds >= _paceLogSeconds)
            {
                double seconds = paceClock.Elapsed.TotalSeconds;
                int rate = (int)(paceFrames / seconds);
                string sinkPart = _sink is ISinkTelemetry t
                    ? $" · sink buffered ~{t.EstimatedBufferedFrames}/{t.BufferFrames} frames · sink underruns {t.UnderrunCount}"
                    : "";
                _log($"[echo] pipeline pace: {rate} frames/s ({rate * 100 / Format.SampleRate}%) · " +
                     $"ring {_ring.Count}/{_ring.Capacity}{sinkPart}");
                paceFrames = 0;
                paceClock.Restart();
            }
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
