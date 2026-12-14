echo-patch12-phase5-1-playback-headroom.patch

Fixes the "static, noisy whistle repeating every ~0.5–1 s" — which your
logcat shows is not (only) a howl problem. It is playback starvation.
What your logcat proved

From logcat.txt (6 sessions, all routes):

    The AudioTrack underrun counter climbs at a steady mix cadence
    (~46/second, gaps never longer than 94 ms) for entire sessions —
    4192 underruns in the 90 s wired session, 1806 in the 43 s Bluetooth
    session. The device buffer is dry at essentially every mix cycle.
    The starved state is entered within 0.2–0.7 s of every start
    (first underrun at t=693/376/467/379/432/234 ms) regardless of buffer
    size — even the ~490 ms Bluetooth buffer with ~245 ms of priming
    collapsed in under half a second.
    device-side overruns: 0 everywhere: the capture side never backed up.
    A chopped, just-in-time handoff — no sustained headroom anywhere — is the
    signature. The howl you hear is a sustained loop tone being replayed in
    chunks with gaps, hence "it repeats the last whistle every 0.5–1 s",
    plus the staticy texture from the mix-cycle dropouts.
    Not the DSP: the full stage chain (Classifier → EQ → Gain → HowlGuard →
    Limiter) was benchmarked at ~78 µs per 10 ms burst (0.8 % of the realtime
    budget), allocation-free. Not data loss: the SPSC ring is correct and
    never dropped (overruns 0).
    Contributing design flaws found: the process loop used Sleep(2) polling
    (adds latency to every burst once dry, self-sustaining the starvation),
    and the sink fed itself just-in-time with only 42 ms of priming. A device
    whose mic HAL delivers with a few ms of extra cadence latency can never
    build headroom in that regime.

Also found in the logcat: the howl guard's GuardChanged event had no
subscriber — guard activity was invisible in the field, and during
starvation its detector was being fed a chopped signal it cannot classify.
What the patch does

    AudioPipeline — pre-roll + headroom controller (the fix). The
    process loop now lets ~60 ms of real audio accumulate before the first
    Write, and with an ISinkTelemetry sink it keeps riding ring data ahead
    of the play clock so the device buffer always holds ~60 ms of audio. The
    mixer never reaches a dry buffer; capture cadence jitter is absorbed
    instead of becoming dropouts. FIFO order and total latency path are
    unchanged (data moves forward only).
    AudioPipeline — semaphore wake. Sleep(2) polling replaced by a
    semaphore signal from the capture thread (with a ring-first re-check, so
    a missed signal can never strand data). Pipeline Metrics are now logged
    at Stop (frames / ring overruns / ring starves / sink underruns) and a
    one-line pace log every 5 s shows the processing rate vs realtime.
    AndroidAudioSink — buffer 4× HAL minimum (~170 ms), real telemetry
    (buffered-level estimate, underrun count) exposed to the controller; the
    fake silence priming removed (pre-roll real audio replaces it).
    AndroidAudioSource — AudioRecord buffer ≥ 120 ms so the mic HAL
    survives thread hiccups without overwriting capture data (HAL-internal
    loss shows up downstream exactly as this starvation did).
    AndroidAudioModule — howl guard events now appear in logcat
    ([echo] howl guard: notch planted @ 1230 Hz · active notches 2) and the
    pipeline's pace/metrics lines go to the echo tag.
    Desktop PortAudioSink implements the same telemetry (bridge depth),
    and 7 new tests cover pre-roll, the underrun refill, and the
    diagnostics. Suite: 192/192 green; Android type-check green.
