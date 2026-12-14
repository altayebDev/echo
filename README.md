Patch 11 — Phase 5.1 howl guard: real feedback suppression + wired-first routing

Base: applies on phase 5.1 device feedback: feedback howl guard on Home
(after Patch 10). 4 files, +973/−42. Two new files, two Android files changed.
The diagnosis: why the whistle survived Patch 10

Patch 10 was a warning banner, not a fix — the howl was expected to survive
it. But your threshold report turned it from "expected physics" into
actionable data, because it pinned the two things that make the loop take off
far below where Patch 10's README said it should:

    Android's stock mic AGC is part of the loop. AudioSource.Mic runs
    with AutomaticGainControl on by default on most devices — roughly +20 dB
    of automatic gain inside the feedback path, on top of whatever the
    sliders do. That is why with the normal-hearing profile at 0 the phone
    howled even below 100 % master volume: unity electronic gain + AGC is
    not unity loop gain. With your 10 : 25 profile the EQ boost stacks on top,
    so the loop crosses 1 just above 100 % — exactly what you measured.
    A static gain cap cannot fix a loop that oscillates at one frequency.
    The howl is a single ringing frequency where the loop gain reaches 1; the
    4.4 limiter only catches the result (near-full-scale peaks), and pulling
    master volume down throws away all amplification to kill one frequency.
    Hearing aids break the loop at that frequency — a notch.

What Patch 11 changes (4 files)
1. src/Echo.Core/Audio/Pipeline/FeedbackSuppressorStage.cs — NEW (the howl guard)

An adaptive feedback (Larsen) suppressor, pure Echo.Core, chain position
Classifier → EQ → Gain → Guard → Limiter:

    Detection: a 1024-point FFT every 256 samples (~5.3 ms at 48 kHz, Hann
    window). A howl looks nothing like speech or music: one spectral bin that is
    ≥ 15 dB louder than its ±16-bin neighborhood, above a −40 dBFS absolute
    floor, parked at the same frequency for 12 consecutive frames (~64 ms).
    The 300 Hz–8 kHz detection band skips mains hum; speech vowels and music
    harmonics breathe across bins and never satisfy the dwell.
    Suppression: up to 6 biquad notches (RBJ peaking-EQ, −18 dB, Q 30 ≈
    40 Hz wide at 1.2 kHz) planted on the offending bins. An 18 dB electronic
    cut at exactly the ringing frequency drops the loop gain back below 1 —
    the oscillation dies within tens of milliseconds while amplification
    everywhere else is untouched. Each notch follows a slowly drifting howl
    (± 3 bins) and is released 1.5 s after its tone stops feeding it.
    Position rationale: after the master gain (it must see the boosted
    signal that actually drives the speaker — that is what howls), before the
    limiter (so the limiter's headroom is not wasted on a howl the notch is
    about to remove). The detector listens to the raw input, not the filtered
    output, so a planted notch can't "release and regrow" in a loop.
    Cost: with no active notches the stage is bit-exact passthrough (the
    samples are not even converted to float) — headphone listening pays
    nothing. While guarding: one 1024-pt FFT per 5.3 ms ≈ 7 MFLOPS, zero
    steady-state allocation. GuardChanged fires (audio thread) whenever a
    notch is planted/released, for a future status chip.

2. src/Echo.Android/Audio/AndroidAudioSource.cs — routing + stock-effect discipline

Start() no longer force-routes Bluetooth SCO on every launch. The route is
now chosen by what is actually attached, in this order:

    Wired headset (3.5 mm with mic, or USB-C headset) → no SCO, no
    communication device, no mode change at all. Full-band audio both ways,
    Android routes MODE_NORMAL capture/playback to the cable by itself.
    Wired headphones (no mic) → output on the cable, capture on the
    built-in mic. No SCO.
    Bluetooth headset connected → the existing SCO activation path,
    unchanged (including its clear error when a connected headset refuses SCO).
    Nothing attached → built-in mic + speaker, and Start succeeds
    instead of throwing — previously "no Bluetooth headset found" blocked
    Start entirely, which also blocked speaker-mode testing.

Stock mic processing (both driven by the diagnosis above):

    AutomaticGainControl disabled on every route — the ~20 dB of
    uninvited loop gain your below-100 % howl exposed. Your EQ + master slider
    become the only gain authority (this also makes the volume slider's
    behavior far more predictable).
    AcousticEchoCanceler enabled on the open-speaker route only — it
    subtracts a big chunk of the phone's own speaker from the mic signal
    before the pipeline even sees it. Off with headsets, where the phone
    speaker isn't the output and the passthrough should stay untouched.

3. src/Echo.Android/Audio/AndroidAudioModule.cs — wiring

FeedbackSuppressorStage registered as a singleton and inserted between
GainStage and SoftLimiterStage in the pipeline.
4. tests/Echo.Core.Tests/FeedbackSuppressorStageTests.cs — NEW (+11 tests)

Silence and noise (quiet and hot) pass through bit-exact with zero notches; a
−20 dBFS howl at 1200 Hz gets one notch within ±100 Hz of the tone; the same
window of audio shows ≥ 9 dB suppression; a howl over a broadband floor eats
the howl and spares the floor; two distant howls get two notches; a notch is
released after the tone stops; irregular burst sizes are handled; Reset
clears memory; broken ctor config throws.
What to expect on device
Scenario
	
Before
	
After Patch 11
Bluetooth headset, start listening	SCO route, AGC on, howl possible	same SCO route, AGC off, howl caught in ~0.1 s if it starts
3.5 mm cable (BT also connected)	SCO toast, route hijacked off the cable, start failing	starts on the cable instantly, no SCO toast — full band, this is where the latency drop lives (SCO uplink ≈ 8 kHz + ~200 ms; wired ≈ 40–60 ms round trip)
Nothing attached (speaker test)	"Bluetooth headset mic not found" error, no start	starts; a howl shows as a brief rising chirp, then the guard eats it; the Patch 10 amber warning still shows
Whistle mapping test (your a/b)	howl below 100 % / above 100 %	the loop is broken at the ringing frequency — expect either no howl at all or a short chirp then suppression

Two behavior notes, both deliberate:

    AGC off changes the raw loudness character of the mic (quieter, more
    dynamic). That is correct for a hearing aid — but if some other app
    sounded better with AGC, that is the difference, not a regression in the EQ.
    The guard eats any sound that holds one narrow frequency, loud, for more
    than ~64 ms — a sustained organ note or whistle in the content would get
    notched for 1.5 s after it stops. That is the trade every non-AFC feedback
    suppressor makes; the hold is short so speech is never affected.

Verification (sandbox)

    New stage + tests compiled as a standalone suite on the same SDK the repo
    targets (net10.0, Roslyn latest, nullable enabled): 11 / 11 passed.
    Android files (AndroidAudioModule, AndroidAudioSource, AndroidAudioSink,
    AndroidHeadsetMonitor) type-checked against Mono.Android ref 36 + NetAnalyzers
    with nullable enabled: clean (one binding fix made during this: the
    session-id accessor is AudioSessionId, caught by the check).
    git apply --check + apply verified on a simulated post-Patch-10 tree; the
    applied result is byte-identical to the full-file copies in this folder.
    The sandbox clone predates your Phase 3–4 work (it lacks the EqProfile
    layer), so run dotnet test on your tree after applying — expect the
    previous 178 green plus 11 = 189.

Apply
bash

git checkout main && git pull
git apply --check echo-patch11-phase5-1-howl-guard.patch
git apply echo-patch11-phase5-1-howl-guard.patch
git add -A && git commit -m "phase 5.1 howl guard: adaptive feedback suppression + wired-first routing"
git push

If git apply refuses on AndroidAudioSource.cs (earlier patches may have
touched it differently on your side), copy the four files from this folder
over your tree instead — they are the complete post-patch content.
On-device trial for this patch

    Wired latency test (your open question): connect the headset by cable
    only (turn Bluetooth off on the phone to be sure), Start listening — it
    must start with no SCO message; the mic→speaker delay should be visibly
    lower than the SCO route's (Settings latency card measures this path).
    Whistle re-map: your a/b protocol again — normal-hearing profile at 0,
    sweep master volume up from below 100 %; then the 10 : 25 profile. Expect
    no sustained howl at any setting — at worst a ~0.1 s chirp before the guard
    closes in.
    Bluetooth sanity: BT-only start still routes SCO (logcat
    [echo] route: bluetooth — adb logcat -s echo shows every decision:
    route, AGC off, AEC on/off, notch plants/releases).

With the howl under control, 5.1's ambient trial (headphones on) and then 5.2
per-band compression (Patch 12) are next.
Changed files
text

src/Echo.Core/Audio/Pipeline/FeedbackSuppressorStage.cs   (NEW — howl guard DSP)
src/Echo.Android/Audio/AndroidAudioSource.cs              (wired-first routing, AGC off, AEC on speaker)
src/Echo.Android/Audio/AndroidAudioModule.cs              (guard wired into the chain)
tests/Echo.Core.Tests/FeedbackSuppressorStageTests.cs     (NEW — +11 tests)

The echo-patch11-phase5-1-howl-guard/ directory holds the post-patch copies
if you prefer copying over git apply; the patch file itself is
../echo-patch11-phase5-1-howl-guard.patch.