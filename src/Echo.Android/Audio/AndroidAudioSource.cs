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
///
/// Capture rate (Patch 27, tenth device report): pinning the SCO input device
/// exposed the HFP link's true bandwidth — 8 kHz CVSD or 16 kHz mSBC, never
/// 48 kHz — and the report's Huawei HAL could not resample 16k→48k in real
/// time: every 10 ms of audio took ~14 ms to deliver, the pipeline paced at
/// 71 %, the ring starved 2508 times and the sink underran 3112 times in one
/// session. The SCO route therefore opened the AudioRecord at the link's
/// NATIVE rate and a short probe timed the delivery. The adapter resamples
/// capture-domain frames to the 48 kHz port contract itself
/// (<see cref="LinearUpsampler"/>) — a few multiplies per frame on a thread
/// with 10 ms of slack per burst, replacing the HAL's real-time resampler
/// with code we control. The wired and built-in routes are untouched:
/// full-band capture at 48 kHz, byte-identical logs.
///
/// Probe, round two (Patch 28, eleventh device report): the tenth report's
/// own Bluetooth session broke the patch 27 probe two ways. First, both
/// probes ran while the freshly activated eSCO link was still settling —
/// 16 kHz measured ×2.66, 8 kHz ×7.2, and the session's settled pace (73 %)
/// agreed with neither. Second, the total-failure fallback kept the LAST
/// candidate, not the BEST-measured one — so 8 kHz, the probe's own worst
/// measurement, won by default and starved the session with 2097 sink
/// underruns. And the session's settled delivery matched the PREVIOUS
/// report's 48 kHz-over-SCO number (71 % ≈ 73 %) at a different rate with a
/// different resampler owner — the deficit follows the PIN, not the rate.
/// Round two measures all four capture shapes — 16 kHz pinned, 8 kHz pinned,
/// 48 kHz pinned, and 48 kHz UNPINNED (the Phase 4 head: mode + SCO routing
/// alone, capture through the platform's voice-call chain, which the user
/// remembers as "working better") — with a warm-up drain that absorbs the
/// link's settle backlog before the timed window, keeps the first candidate
/// that sustains real time and the best-measured one otherwise, and
/// remembers the winner per process so later starts skip the tour. The pace
/// line now carries the source's own delivery verdict
/// (<c>IMicDeliveryTelemetry</c> via <see cref="MicDeliveryMeter"/>):
/// `mic 5874/8000 fps (73%)` — the next report diagnoses itself.
///
/// Probe, round three (Patch 29, twelfth device report): the round-two
/// report's two Bluetooth sessions finally disagree usefully. Session one
/// (the app's first start) measured every candidate at ×4.0+ — 16 kHz pinned
/// ×4.00, 8 kHz ×4.08, 48 kHz ×4.12, the unpinned Phase-4 shape ×4.12 —
/// concluded "audio will gap", and then settled to 100 % pace within ten
/// seconds and stayed there until Stop. Session two, on a warm link, passed
/// ×0.85 on the first candidate. Same device, same headset, same code: the
/// tour had measured the eSCO negotiation, not the link. On total failure
/// the open now re-measures the best candidate after bounded settle pauses
/// (no reopen, up to <see cref="ScoSettleAttempts"/> times) before any gap
/// warning, and the per-process winner hint is cleared when it fails — as
/// its documentation always claimed.
/// </summary>
internal sealed class AndroidAudioSource : IMicrophoneSource, IMicDeliveryTelemetry, IDisposable
{
    private const string Tag = "echo";
    private const int BridgeCapacity = 8192;   // power of two · ~170 ms headroom at 48 kHz mono
    private const int ScoTimeoutMs = 4000;     // SCO setup typically takes 1-2 s

    /// <summary>The SCO capture candidates, best-expected first: mSBC's native
    /// rate (zero HAL resampling on wideband links), CVSD's native rate, the
    /// HAL-resampled pinned record (the shape patches 26/27 measured at
    /// 71-73 % on the report's DRA-LX2), and — last — the UNPINNED record,
    /// which rides the platform's voice-call capture chain exactly like the
    /// Phase 4 head the user remembers as "working better".</summary>
    private static readonly ScoCandidate[] ScoCandidates =
    {
        new(16_000, Pin: true),
        new(8_000, Pin: true),
        new(48_000, Pin: true),
        new(48_000, Pin: false),
    };

    private const int ScoWarmupReads = 3;      // reads discarded before timing — they absorb the link's settle backlog
    private const int ScoProbeReadsMax = 15;   // ~150 ms of timed audio per candidate
    private const int ScoProbeReadsMin = 8;    // a hopeless candidate is abandoned after ~80 ms
    private const double ScoAbortFactor = 2.0; // cumulative delivery beyond ×2.0 nominal can no longer win
    private const double ScoSlowFactor = 1.30; // > 1.30× nominal wall time = under ~77 % real time
    private const int ScoProbeBudgetMs = 6000; // total probe wall time per Start; the ~1 s SCO sink buffer and the pre-roll absorb the wait
    private const int ScoSettleAttempts = 2;   // patch 29: re-measurements of the best candidate after the settle delay, before the gap verdict
    private const int ScoSettleDelayMs = 1500; // per attempt — eSCO negotiation finishes a few seconds after activation; the round-two report's cold session reached 100 % within ~10 s of routing

    /// <summary>One probe candidate: capture rate + whether the record is
    /// pinned to the SCO input device. Pin true is patch 26's belt-and-braces
    /// binding; pin false is the Phase 4 routing — mode + communication
    /// device alone, capture through the platform's voice-call chain.</summary>
    private readonly record struct ScoCandidate(int Rate, bool Pin);

    /// <summary>Per-process memory of the winning candidate: the first SCO
    /// start probes everything (a few seconds), later starts try the winner
    /// first and skip the tour. A hint that fails its probe is cleared and
    /// the full matrix runs again — documented since patch 28, actual code
    /// since patch 29.</summary>
    private static ScoCandidate? _lastWorking;

    private readonly SpscRingBuffer _bridge = new(BridgeCapacity);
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
    private int _captureRate;                  // the rate AudioRecord actually opened at (48 kHz except on SCO)
    private int _captureBufferBytes;           // for the mic-started line
    private LinearUpsampler? _upsampler;       // non-null only when the capture rate is below the port contract
    private short[]? _upOut;                   // resample staging, sized once per Start
    private MicDeliveryMeter? _delivery;       // capture-side delivery telemetry for the pace line (patch 28)

    /// <summary>The capture route Start() settled on, for logs and effects decisions.</summary>
    private enum CaptureRoute { WiredHeadset, WiredHeadphones, BluetoothSco, BuiltIn }

    public AudioFormat Format { get; }

    public AndroidAudioSource(AudioFormat format, IAppSettings settings)
    {
        Format = format;
        _settings = settings;
    }

    public void Start()
    {
        if (_record is not null) return;

        _audio = (AudioManager?)Application.Context.GetSystemService(Context.AudioService)
            ?? throw new InvalidOperationException("AudioManager unavailable.");

        CaptureRoute route = RouteCapture();
        _upsampler = null;
        _upOut = null;

        if (route == CaptureRoute.BluetoothSco)
            OpenScoCapture(route);   // candidate matrix + delivery probe; keeps the first real-time candidate or the best
        else
            OpenRecord(Format.SampleRate, route);

        if (_captureRate != Format.SampleRate)
        {
            _upsampler = new LinearUpsampler(_captureRate, Format.SampleRate);
            _upOut = new short[_upsampler.MaxOutputFrames(_captureRate / 100)];
        }

        _delivery = new MicDeliveryMeter(_captureRate);   // fresh per Start — probe audio never pollutes the window

        _stopping = false;
        _deviceError = null;

        _deviceThread = new Thread(DeviceLoop)
        {
            Name = "echo-mic", IsBackground = true, Priority = ThreadPriority.AboveNormal,
        };
        _deviceThread.Start();

        Log.Info(Tag, _upsampler is null
            ? $"[echo] mic started · AudioRecord {Format.SampleRate} Hz mono PCM16 · buffer {_captureBufferBytes} B · route {route}"
            : $"[echo] mic started · AudioRecord {_captureRate} Hz mono PCM16 → {Format.SampleRate} Hz (×{_upsampler.Step}) · buffer {_captureBufferBytes} B · route {route}");
    }

    public void Stop()
    {
        _stopping = true;
        try { _record?.Stop(); } catch { /* may already be stopped */ }   // unblocks a pending Read
        _deviceThread?.Join(500);
        _deviceThread = null;
        try { _record?.Release(); } catch { /* best-effort teardown */ }
        _record = null;
        _upsampler = null;
        _upOut = null;
        _delivery = null;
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

    int IMicDeliveryTelemetry.CaptureRate => _captureRate;

    double IMicDeliveryTelemetry.DeliveryFactor() => _delivery?.QueryReset() ?? 0.0;

    // ---- capture open + rate probe -----------------------------------------

    /// <summary>Constructs, effect-configures and starts the AudioRecord at
    /// <paramref name="rate"/>, replacing any record a previous probe
    /// candidate left open, and pins it to the route's input device unless
    /// <paramref name="pin"/> is false (the unpinned candidate rides the
    /// platform's voice-call routing instead — Phase 4 behavior). Sets
    /// <see cref="_captureRate"/> and the buffer size the mic-started line
    /// reports. A construction failure tears down the SCO routing and throws
    /// — Start fails loudly either way; probe candidates open through
    /// <see cref="TryOpenRecord"/> so one bad candidate cannot kill the link
    /// the next one needs.</summary>
    private void OpenRecord(int rate, CaptureRoute route, bool pin = true)
    {
        if (!TryOpenRecord(rate, route, pin, out string? error))
            throw new InvalidOperationException(error);
    }

    /// <summary>The probe-safe record open: identical to
    /// <see cref="OpenRecord"/> except that a failure releases ONLY the record
    /// and reports why — the SCO routing stays up for the next candidate.
    /// Releasing the routing on a probe failure would tear down the link
    /// every later candidate depends on (patch 28: a probe that fails must
    /// not end the session).</summary>
    private bool TryOpenRecord(int rate, CaptureRoute route, bool pin, out string? error)
    {
        CloseRecord();

        int minBytes;
        try
        {
            minBytes = AudioRecord.GetMinBufferSize(rate, ChannelIn.Mono, Encoding.Pcm16bit);
        }
        catch (Exception ex)
        {
            // Some OEM builds throw instead of returning ≤ 0 — treat as unsupported.
            error = $"GetMinBufferSize threw: {ex.Message}";
            return false;
        }

        if (minBytes <= 0)
        {
            error = $"AudioRecord.GetMinBufferSize rejected {rate} Hz mono PCM16 on this device.";
            return false;
        }

        int bytesPerFrame = Format.Channels * Format.BitsPerSample / 8;            // mono 16-bit → 2
        int framesPerRead = rate / 100;                                            // 10 ms of capture-domain audio per blocking Read
        int bufferBytes = Math.Max(minBytes, bytesPerFrame * framesPerRead * 12);  // ≥ 120 ms headroom:
        // the echo-mic thread must survive scheduler/GC hiccups without the HAL
        // overwriting capture data — HAL-internal loss reads as a permanent
        // effective production deficit downstream (patch 11 logcat symptom).

        _record = new AudioRecord(
            AudioSource.Mic, rate, ChannelIn.Mono, Encoding.Pcm16bit, bufferBytes);

        // Without RECORD_AUDIO granted, construction either throws or yields an
        // uninitialized object — both funnel into this one descriptive error.
        if (_record.State != State.Initialized)
        {
            _record.Release();
            _record = null;
            error = "AudioRecord failed to initialize — is RECORD_AUDIO granted at runtime?";
            return false;
        }

        // Patch 26: bind the record to the device the route decision picked.
        // AudioSource.Mic alone is only a hint — several devices keep it on
        // the built-in mic even with a wired headset attached, which is
        // exactly the "phone mic audible in the headset" device report.
        // Patch 28: the unpinned candidate skips this on purpose — mode +
        // communication-device routing alone, capture through the platform's
        // voice-call chain (the shape Phase 4 shipped).
        if (pin && _preferredInput is not null)
        {
            if (_record.SetPreferredDevice(_preferredInput))
                Log.Info(Tag, $"[echo] mic pinned to {_preferredInput.Type} · {_preferredInput.ProductName}");
            else
                Log.Warn(Tag, "[echo] preferred mic device was rejected — Android's default routing applies");
        }
        else if (!pin)
        {
            Log.Info(Tag, "[echo] record left unpinned · capture rides the platform's voice-call routing (Phase 4 behavior)");
        }

        ConfigureMicEffects(route == CaptureRoute.BuiltIn && OutputIsPhoneSpeaker(_audio!));

        _record.StartRecording();
        _captureRate = rate;
        _captureBufferBytes = bufferBytes;
        error = null;
        return true;
    }

    /// <summary>Closes the current probe record without touching anything else
    /// — the SCO routing, the effects release included in the next candidate's
    /// configure pass, all stay up.</summary>
    private void CloseRecord()
    {
        if (_record is null) return;
        try { _record.Stop(); } catch { /* may already be stopped */ }
        try { _record.Release(); } catch { /* best-effort teardown */ }
        _record = null;
    }

    /// <summary>The SCO route's open sequence (patch 28, round two): every
    /// candidate in <see cref="ScoCandidates"/> — the remembered winner first,
    /// when there is one — gets a real measurement: a warm-up drain that
    /// absorbs the link's settle backlog (patch 27 timed the first 100 ms
    /// after StartRecording, caught the link mid-settle, and the verdicts
    /// contradicted the session's steady state), then ~150 ms of timed reads.
    /// The first candidate that sustains real time (≤ ×{ScoSlowFactor}
    /// nominal) wins outright; when none passes, the best-measured candidate
    /// is reopened and kept, with the verdict and the escape hatch in the
    /// log. A candidate that cannot even be constructed is skipped, not
    /// fatal; the probe's wall-time budget caps how long a pathological
    /// device can delay Start. Format.SampleRate only when no candidate is
    /// constructible at all: the old behavior, with a warning. Patch 29: a
    /// total-failure verdict no longer lands immediately — the reopened best
    /// candidate gets up to <see cref="ScoSettleAttempts"/> settle
    /// re-measurements (a bounded pause before each) first, because a cold
    /// link fails the whole matrix and then settles to real time on its own;
    /// only a best candidate still slow after the settle window earns the
    /// gap warning.</summary>
    private void OpenScoCapture(CaptureRoute route)
    {
        long budgetStart = Environment.TickCount64;
        var tried = new List<(ScoCandidate Candidate, double Factor)>();

        if (_lastWorking is { } hint)
            Log.Info(Tag, $"[echo] sco probe · trying last session's winner first ({hint.Rate} Hz {(hint.Pin ? "pinned" : "voice-chain")})");

        foreach (ScoCandidate candidate in OrderedCandidates())
        {
            if (Environment.TickCount64 - budgetStart > ScoProbeBudgetMs)
            {
                Log.Warn(Tag, "[echo] sco probe · wall-time budget spent — keeping the best measured candidate so far");
                break;
            }

            if (!TryOpenRecord(candidate.Rate, route, candidate.Pin, out string? openError))
            {
                Log.Warn(Tag, $"[echo] sco probe · {candidate.Rate} Hz not constructible — {openError}");
                continue;
            }

            double factor = ProbeDeliveryFactor(candidate.Rate, out int framesRead, out double actualMs, out double nominalMs);
            bool pass = factor <= ScoSlowFactor;
            Log.Info(Tag,
                $"[echo] sco probe · {candidate.Rate} Hz {(candidate.Pin ? "pinned" : "voice-chain")} · " +
                $"{framesRead} frames in {actualMs:F0} ms · nominal {nominalMs:F0} ms · ×{factor:F2} · {(pass ? "ok" : "slow")}");

            if (pass)
            {
                _lastWorking = candidate;
                Log.Info(Tag, $"[echo] sco capture · kept {candidate.Rate} Hz {(candidate.Pin ? "pinned" : "voice-chain routing")} · delivery ×{factor:F2}");
                return;
            }

            tried.Add((candidate, factor));
            if (_lastWorking == candidate)
                _lastWorking = null;   // the documented contract, honored since patch 29: a hint that fails is cleared
            CloseRecord();
        }

        if (tried.Count == 0)
        {
            Log.Warn(Tag, "[echo] no SCO capture candidate constructible — opening at 48000 Hz pinned (patch 26 behavior)");
            OpenRecord(Format.SampleRate, route);
            return;
        }

        (ScoCandidate best, double bestFactor) = tried.MinBy(t => t.Factor);
        TryOpenRecord(best.Rate, route, best.Pin, out _);   // reopen the winner — the probe already proved it constructible
        if (_record is null)
        {
            // The link died between the probe and the reopen — no record, no
            // session. The 48 kHz fallback either opens or throws, and Start
            // failing loudly is the established contract for a dead route.
            Log.Warn(Tag, "[echo] sco capture · best candidate failed to reopen — falling back to 48000 Hz pinned");
            OpenRecord(Format.SampleRate, route);
            return;
        }

        // Patch 29, settle re-probe: a cold SCO link fails the whole matrix.
        // The round-two report's first Bluetooth session measured ×4.0+ on
        // every candidate while the eSCO link negotiated, warned "audio will
        // gap", and the same session ran 100 % pace ten seconds later — the
        // second session, on a warm link, passed ×0.85 immediately. The
        // verdict that matters is the link after its settle window, so
        // before declaring defeat the reopened best candidate is re-measured
        // where it stands: no reopen (the tour already proved it
        // constructible) and no new candidates, and the delivery meter is
        // not constructed yet, so probe audio cannot pollute the pace line.
        // The wait replaces the choppy first seconds that session actually
        // delivered: continuous audio a moment later beats audio now that
        // starves. Bounded: at most ScoSettleAttempts × (ScoSettleDelayMs +
        // one probe window) of extra Start time, on this path only.
        for (int attempt = 1; attempt <= ScoSettleAttempts; attempt++)
        {
            Thread.Sleep(ScoSettleDelayMs);
            if (_stopping || _record is null)
                return;   // a concurrent Stop tore the route down mid-settle — nothing to measure, nothing to warn about

            double settled = ProbeDeliveryFactor(best.Rate, out int frames, out double actualMs, out double nominalMs);
            bool pass = settled <= ScoSlowFactor;
            Log.Info(Tag,
                $"[echo] sco capture · settle re-probe {attempt}/{ScoSettleAttempts} · " +
                $"{frames} frames in {actualMs:F0} ms · nominal {nominalMs:F0} ms · ×{settled:F2} · {(pass ? "ok" : "slow")}");

            if (!pass) continue;

            _lastWorking = best;
            Log.Info(Tag,
                $"[echo] sco capture · kept {best.Rate} Hz {(best.Pin ? "pinned" : "voice-chain routing")} after settle · delivery ×{settled:F2} — " +
                $"the tour's ×{bestFactor:F2} was the link still negotiating, not its steady state");
            return;
        }

        Log.Warn(Tag,
            $"[echo] sco capture · no candidate sustained real time, settled or not — keeping {best.Rate} Hz {(best.Pin ? "pinned" : "voice-chain routing")} · " +
            $"best delivery ×{bestFactor:F2} ({(int)Math.Round(100 / bestFactor)}% of real time) — audio will gap; " +
            "a wired headset, or the phone mic in Settings, avoids this");
    }

    /// <summary>The probe order: the per-process winner hint first (it passed
    /// a full probe once — one measurement should confirm it), then the
    /// static matrix minus the hint. The hint is copied to a local before the
    /// yields: definite-assignment in iterator methods is state-machine
    /// based, and a pattern variable assigned before a yield return reads as
    /// unassigned after resumption (CS0165).</summary>
    private static IEnumerable<ScoCandidate> OrderedCandidates()
    {
        ScoCandidate hint = _lastWorking ?? default;
        if (_lastWorking is not null) yield return hint;
        foreach (ScoCandidate candidate in ScoCandidates)
            if (candidate != hint) yield return candidate;
    }

    /// <summary>Delivery factor of the just-opened record: wall time per unit
    /// of audio actually delivered, ×1.00 = exactly real time. Warm-up reads
    /// run first and are discarded — the timed window must measure the link's
    /// settled cadence, not its startup backlog. An early abort after
    /// <see cref="ScoProbeReadsMin"/> timed reads keeps a hopeless candidate
    /// (beyond ×<see cref="ScoAbortFactor"/> and climbing) from burning the
    /// whole budget; a failed read (negative return) stops the window and the
    /// zero-frame arithmetic reads infinity — no audio is no pass.</summary>
    private double ProbeDeliveryFactor(int rate, out int framesRead, out double actualMs, out double nominalMs)
    {
        int framesPerRead = rate / 100;
        var chunk = new short[framesPerRead];

        for (int i = 0; i < ScoWarmupReads; i++)
            _ = _record!.Read(chunk, 0, chunk.Length);   // discarded: absorbs the settle backlog

        long frames = 0;
        long start = Environment.TickCount64;
        for (int reads = 0; reads < ScoProbeReadsMax; reads++)
        {
            int shorts = _record!.Read(chunk, 0, chunk.Length);
            if (shorts < 0) break;                       // error code — no audio came
            frames += shorts;                            // mono PCM16: 1 short = 1 frame

            double cumulativeNominalMs = frames * 1000.0 / rate;
            double cumulativeFactor = (Environment.TickCount64 - start) / cumulativeNominalMs;
            if (reads + 1 >= ScoProbeReadsMin && cumulativeFactor > ScoAbortFactor)
                break;                                   // hopeless — stop burning the budget
        }

        actualMs = Environment.TickCount64 - start;
        framesRead = (int)frames;
        nominalMs = frames * 1000.0 / rate;
        return nominalMs > 0 ? actualMs / nominalMs : double.PositiveInfinity;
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
                if (HasBluetoothScoOutput(am)) { PreferScoInput(am); return; }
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

    /// <summary>Named for what it actually checks (patch 28): the OUTPUT list
    /// — the legacy path's SCO link-up signal, which precedes the input device
    /// appearing. The input device itself is resolved by PreferScoInput.</summary>
    private static bool HasBluetoothScoOutput(AudioManager am)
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
    /// per Start; plugging a headset mid-run takes effect on the next start.
    /// Patch 27: releases any effects a previous probe candidate's session
    /// still holds before attaching to the fresh one.</summary>
    private void ConfigureMicEffects(bool openSpeakerRoute)
    {
        ReleaseMicEffects();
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
        int framesPerRead = _captureRate / 100;   // 10 ms of capture-domain audio per blocking Read
        var chunk = new short[framesPerRead];
        while (!_stopping)
        {
            int shorts = _record!.Read(chunk, 0, chunk.Length);   // blocking: waits for 10 ms of mic data
            if (shorts < 0)
            {
                _deviceError = new InvalidOperationException($"AudioRecord.Read failed with code {shorts}.");
                break;
            }
            if (shorts == 0) { Thread.Sleep(2); continue; }

            _delivery!.Add(shorts);   // capture-domain frames — the pace line's mic part (patch 28)

            if (_upsampler is null)
            {
                int written = _bridge.TryWrite(chunk, 0, shorts);
                if (written < shorts)
                    Interlocked.Add(ref _deviceOverruns, shorts - written);   // lost FRAMES (mono: 1 short = 1 frame)
            }
            else
            {
                // SCO-native capture: resample to the 48 kHz port contract before the bridge.
                int produced = _upsampler.Transform(chunk, shorts, _upOut!);
                int written = _bridge.TryWrite(_upOut!, 0, produced);
                if (written < produced)
                    Interlocked.Add(ref _deviceOverruns, produced - written);   // lost frames, 48 kHz domain
            }
        }
    }

    public void Dispose() => Stop();
}
