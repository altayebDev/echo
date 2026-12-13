Patch 7 — Phase 4.4: soft limiter + latency measurement

Base: applies after Patch 6 (touches AndroidAudioModule.cs, which Patch 6
does not). Completes the approved Phase 4 design — the piece GainStage's own
doc has been promising: "The soft limiter delivered in Phase 4.4 makes this
ceiling safe to ride."
A. Soft limiter (SoftLimiter + SoftLimiterStage)

    Position: LAST in the chain — EQ → Gain → Limiter. It sees the boosted
    signal the headset is about to receive, so it protects against loud passages
    and feedback howl. (A single-sample overshoot that GainStage's existing
    ±full-scale clamp already caught can't be undone; the limiter stops the
    clipping from continuing.)
    Curve: Zölzer soft knee, 6 dB wide, centered on a −0.9 dBFS threshold,
    brickwall above the knee top — quiet passages pass bit-identically (the
    fast path skips even the PCM16 rounding), full-scale material lands ≈ 0.86,
    anything louder is held at exactly ≈ 0.9 full scale. No user-facing knob in
    4.4; constants are public on SoftLimiter if you ever want to expose them.
    Dynamics: peak-envelope detector with instant attack and a 150 ms
    exponential release, plus a 50 ms one-pole release on the gain itself so
    recovering passages swell instead of zipper. Allocation-free, single pass,
    per-sample cost is a handful of float ops.
    GainStage.MaxGain (15×) stays as-is — with the limiter behind it the
    ceiling is now genuinely safe to ride.

B. Latency measurement (LatencyProbe + Settings card)

    What it measures: the mic → speaker round trip — the delay you feel
    between the room and the amplified sound. Tens of ms on speaker/wired,
    150–300 ms on Bluetooth. The number includes the device's own buffering
    (the same buffers the real amplification path uses), so it reflects what
    you actually perceive.
    Method: five Hann-windowed 1 kHz pings (8 ms) spaced 400 ms play through
    the sink while the mic records; a sliding-RMS envelope finds each ping's
    first arrival after its known sample position. Everything is driven by
    sample positions, not wall-clock time — the sink's blocking Write is the
    clock on real hardware, and the whole probe is deterministic under fakes.
    Result: per-ping lags → median/min/max; Reliable = ≥ 3 clean pings and
    ≤ 20 ms spread. Device failures come back as LatencyResult.Error, never as
    exceptions — a missing device can't crash the Settings page.
    UI: Settings → "Latency (mic → speaker)" card. The button refuses to run
    while amplification is active (the probe owns the shared source/sink
    singletons) and disables itself while measuring.
    Wiring: both heads now register IMicrophoneSource / IHeadsetSink as
    shared singletons consumed by the pipeline and the probe, plus
    ILatencyProbe. No head-side probe code — the ping/correlate logic is all
    in Echo.Core, so Desktop and Android get it identically.

Tests (+20 → 152 total, all green)

    SoftLimiterTests — bit-exact pass-through below the knee, ≈0.86 landing for
    full-scale, ceiling held for ±1.3 extremes with no NaN, immediate second
    burst still ducked, gain recovery after 300 ms, diagnostics GainReductionDb.
    SoftLimiterStageTests — quiet shorts bit-identical, loud burst reduced and
    never wrapped, zero stays zero.
    LatencyProbeTests — closed-loop fakes: a known 50 ms delay measures ≈ 50 ms
    (± 2 ms envelope-crossing bias); silence → 0 valid pings; 100 ms scatter →
    unreliable; clean teardown (Start/Stop balanced); device failure → Error text.
    SettingsLatencyTests — reliable/unreliable/error text, the
    amplification-running guard (probe not called), missing-probe message.

Verification

    git apply --check for both patches, in order, on a pristine clone of 02e0d6b.
    Fresh clone + both patches: dotnet build src/Echo.Desktop = 0 warnings,
    0 errors; dotnet test = 152 / 152 passed.
    Android head: the whole audio/control surface (AndroidAudioModule,
    AndroidAudioSource, AndroidAudioSink, AndroidHeadsetMonitor,
    AndroidMediaButtonController) type-checked warning-free against the
    Mono.Android API-36 reference assemblies + NetAnalyzers (the sandbox has no
    Android SDK — your machine's build is the final gate; expect 0 warnings
    there now).

