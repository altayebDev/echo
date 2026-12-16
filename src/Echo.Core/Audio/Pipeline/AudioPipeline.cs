using System.Diagnostics;
using System.Globalization;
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
/// Patch 15: patches 12 and 13 each removed real per-Write work and the pace
/// still sat at 73–78 % with the ring full and the device buffer dry — so the
/// deficit's location was a hypothesis, not a measurement. The pace line now
/// ends in a per-phase burst profile (wait / capture-ring / each stage / sink
/// write, in milliseconds per burst) accumulated from the same window the
/// rate is computed over; the next logcat attributes the deficit exactly
/// instead of another guess. The profile costs a handful of clock reads per
/// burst (~1 µs) and allocates nothing in the steady state.
/// </summary>
public sealed class AudioPipeline : IAudioEngine, IDisposable
{
    /// <summary>Pre-roll / headroom target: 60 ms at 48 kHz — enough to ride out
    /// mix-cycle jitter and capture wake latency, cheap enough for passthrough.</summary>
    public const int DefaultPrimeFrames = 2880;

    private readonly IMicrophoneSource _source;
    private readonly IHeadsetSink _sink;
    private readonly IAudioStage[] _stages;
    private readonly string[] _stageNames;   // burst-profile labels, resolved once
    private readonly long[] _stageTicks;     // per-stage Stopwatch ticks, process thread only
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

    // Burst-profile accumulators (patch 15): written and read only by the
    // echo-process thread, so plain longs are safe. Reset with the pace window.
    private long _waitTicks;
    private long _ringTicks;
    private long _writeTicks;
    private long _profileBursts;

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
        _stageNames = new string[_stages.Length];
        for (int i = 0; i < _stages.Length; i++) _stageNames[i] = _stages[i].GetType().Name;
        _stageTicks = new long[_stages.Length];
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
            long tWait = Stopwatch.GetTimestamp();
            if (_ring.Count == 0 && !_dataAvailable.Wait(100)) continue;   // quiet room
            _waitTicks += Stopwatch.GetTimestamp() - tWait;
            while (_dataAvailable.CurrentCount > 0) _dataAvailable.Wait(0);

            long tRing = Stopwatch.GetTimestamp();
            int frames = _ring.TryRead(buffer, 0, _burstFrames);
            _ringTicks += Stopwatch.GetTimestamp() - tRing;
            if (frames == 0)
            {
                Interlocked.Increment(ref _underruns);
                continue;
            }

            frames = RunStages(buffer, frames);

            long tWrite = Stopwatch.GetTimestamp();
            try { _sink.Write(buffer, frames); }
            catch (Exception ex) { Fail(ex); return; }
            _writeTicks += Stopwatch.GetTimestamp() - tWrite;

            Interlocked.Add(ref _framesProcessed, frames);
            paceFrames += frames;
            _profileBursts++;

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
                    int f = RunStages(buffer, _burstFrames);

                    long tPumpWrite = Stopwatch.GetTimestamp();
                    try { _sink.Write(buffer, f); }
                    catch (Exception ex) { Fail(ex); return; }
                    _writeTicks += Stopwatch.GetTimestamp() - tPumpWrite;

                    Interlocked.Add(ref _framesProcessed, f);
                    paceFrames += f;
                    _profileBursts++;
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
                // Patch 28: when the source can report its own delivery, the
                // pace line names it. The eleventh report's Bluetooth session
                // starved at ~72 % and logcat could only imply the cause from
                // the deficit math; with the mic part the cause is the log —
                // `mic 5874/8000 fps (73%)` is the SCO link saying it delivers
                // under real time. Adapters that don't implement
                // IMicDeliveryTelemetry (desktop PortAudio) keep the line
                // byte-identical. One DeliveryFactor() call per tick — it is
                // query-and-reset, a second call would read an empty window.
                string micPart = "";
                if (_source is IMicDeliveryTelemetry mic)
                {
                    double factor = mic.DeliveryFactor();
                    micPart = $" · mic {mic.CaptureRate * factor:F0}/{mic.CaptureRate} fps ({(int)Math.Round(factor * 100)}%)";
                }
                _log($"[echo] pipeline pace: {rate} frames/s ({rate * 100 / Format.SampleRate}%) · " +
                     $"ring {_ring.Count}/{_ring.Capacity}{sinkPart}{micPart}{BurstProfile()}");
                paceFrames = 0;
                paceClock.Restart();
                ResetProfile();
            }
        }
    }

    /// <summary>Runs the chain over one burst in place, with per-stage wall-clock
    /// accounting for the pace line's burst profile. A `for` over the array, not
    /// `foreach` — no enumerator, and the index pairs with <see cref="_stageTicks"/>.</summary>
    private int RunStages(short[] buffer, int frames)
    {
        for (int s = 0; s < _stages.Length; s++)
        {
            long t = Stopwatch.GetTimestamp();
            frames = _stages[s].Process(buffer, frames);
            _stageTicks[s] += Stopwatch.GetTimestamp() - t;
        }
        return frames;
    }

    /// <summary>The ms-per-burst attribution line for the pace log: where the
    /// loop actually spent its time in the window the rate was measured over.
    /// Empty until the first burst has been profiled.</summary>
    private string BurstProfile()
    {
        long bursts = _profileBursts;
        if (bursts == 0) return "";
        double msPerTick = 1000.0 / Stopwatch.Frequency / bursts;
        var sb = new System.Text.StringBuilder(" · burst profile:")
            .Append(" wait ").Append((_waitTicks * msPerTick).ToString("F2", CultureInfo.InvariantCulture))
            .Append(", ring ").Append((_ringTicks * msPerTick).ToString("F2", CultureInfo.InvariantCulture));
        for (int s = 0; s < _stageNames.Length; s++)
            sb.Append(", ").Append(_stageNames[s]).Append(' ').Append((_stageTicks[s] * msPerTick).ToString("F2", CultureInfo.InvariantCulture));
        sb.Append(", write ").Append((_writeTicks * msPerTick).ToString("F2", CultureInfo.InvariantCulture));
        sb.Append(" ms/burst");
        return sb.ToString();
    }

    private void ResetProfile()
    {
        _waitTicks = 0;
        _ringTicks = 0;
        _writeTicks = 0;
        _profileBursts = 0;
        Array.Clear(_stageTicks);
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
