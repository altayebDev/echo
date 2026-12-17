# Echo — Phase 5 plan

Phase 4 is closed: 4.1 nine-band EQ, 4.2 half-gain prescription, 4.3 auto
profiles + editor, 4.4 soft limiter + latency measurement — all pushed,
on-device verified (Settings latency card, loud passage at high volume through
the limiter). Phase 5 takes the three candidates you named, in this order:

- **5.1 Ambient auto-switching** — the app listens to the room and switches
  EQ profiles by itself (Everyday ↔ Party).
- **5.2 Per-band compression** — the recruitment story: loud frequency regions
  get compressed, quiet regions keep their boost.
- **5.3 Desktop loopback EQ** — amplify *system* audio on the desktop head
  instead of (or besides) the microphone.
- **5.4 Settings persistence & safety limits** — the promise the Settings page
  hint has been making since Phase 3, plus pipeline housekeeping.
- **5.5 Feedback management** — added after the first 5.1 device trial
  (the "noisy whistle"): Home warning shipped in Patch 10; a howl auto-duck
  safety net and an optional AEC capture-source experiment come here.

Same working rules as Phase 4: one sub-phase = one patch = one commit; engine
logic lives in Echo.Core so Desktop and Android get it identically; every
patch lands with the test suite green (152 tests as of 4.4) and is followed
by an on-device trial before the next one starts.

> **Status update (after the first 5.1 device trial).** 5.1 shipped as
> Patch 8 but Patch 9 turned into a mandatory hotfix — the new startup line
> closed a DI cycle (service → editor → settings → service) and the app died
> on the splash screen. Patch 9 fixed it and made the composition-root tests
> build the real graph. Patch 10 (unplanned, small) added the Home feedback
> warning after the first "noisy whistle" report.
>
> **Status update (after the second device report).** The whistle survived
> Patch 10 — expected, it was only a warning — and the user's threshold
> measurements (howl below 100 % master volume even with a 0 dB profile;
> just above 100 % with a boosted one) pinned two causes: Android's stock
> mic AGC rides ~20 dB into the loop, and the loop itself needs breaking at
> the ringing frequency, which no static gain cap can do. The planned 5.5
> howl guard was therefore **pulled forward as Patch 11** (FFT howl detector
> + adaptive notch bank + AGC off + AEC on the speaker route + wired-first
> routing, which also fixes the wired-headset start failure and SCO toast
> the user found while testing latency). The remaining sub-phases shift
> again: 5.2 → Patch 12, 5.3 → Patch 13, 5.4 → Patch 14; 5.5's leftovers
> (VoiceCommunication capture experiment, auto-duck belt-and-braces) fold
> into 5.4 and later.
>
> **Status update (patches 12–16, fourth device report).** Patches 12–13
> (playback headroom, audio-path silence) made the path itself lean; Patch 14
> retired the normal-hearing page — the prescription now reads the patient
> audiogram directly (0-filled rows interpolate from measured neighbours);
> Patch 15 AOT'd Release builds (pace 73–78 % → 99–100 %) and added a burst
> profile to the pace line. The decisive user experiment: a flat "0db
> changes" profile in live preview is howl-free while the prescription
> profiles howl — the loop energy IS the prescription gain (worst band
> 6 kHz, 75/70 dB HL), and the guard's 5.9–6.5 kHz notch dance confirms it.
> The user decided to **finish the plan's phases first, then return to
> sound tuning**. Patch 16 therefore closed 5.1's last gaps as the user
> specified: activate any profile from the EQ card or the editor
> ("Set as the active profile"), − / + 1 dB steppers, and the ambient
> auto-switch now follows *user-assigned* quiet/loud scene profiles
> (Settings pickers; the generated "-auto" pair stays the default;
> activating an assigned target keeps switching on, any other profile
> still overrides). Patch 16 also fixed the Debug `dotnet test` MSB4236
> (AOT flag now Release-only). Suite 205/205. Next: 5.2 per-band
> compression (Patch 17).

> **Status update (patches 17–21, sixth device report).** 5.1's UI debts
> cleared first: stacked scene pickers (17), the overflow menu trimmed to
> Edit / view · Duplicate · Delete (18), volume nudge buttons −10 / 100 % /
> +10 with tick-snapped sliders (19), the About page filled with the app's
> story (20). Suite 208/208. Patch 21 now ships **5.2 per-band compression
> exactly as designed below**: LR4 3-way crossover (750 Hz / 3 kHz splits),
> per-channel peak envelope (5 ms attack / 100 ms release) and a Zölzer
> soft-knee 2:1 compressor at −30 dBFS, sitting EQ → Compressor → Gain →
> Guard/Limiter in both heads. No user-facing knob; constants public for
> the on-device trial. Next: 5.3 desktop loopback EQ.
>
> **Status update (patch 22, seventh device report).** One red test on
> device, and it was the allocation one: it watched `GC.CollectionCount(0)`
> — a *process-wide* counter — while xUnit runs test classes in parallel,
> so the loop failed on the *other* tests' garbage (13 gen-0 collections
> during a verified allocation-free 1.6 s). It now counts its own thread's
> bytes exactly, after a warmed-up burst helper; the engine itself is
> untouched. Test-only change; suite 219/219. Next: 5.3 desktop loopback
> EQ.
>
> **Status update (patch 23, plan's 5.3 as designed).** 5.3 shipped with
> one deliberate deviation from the design below: no native shim. The
> desktop head's `WasapiLoopbackSource` declares the smallest WASAPI
> surface by hand with `[ComImport]` COM interop — vtable-order commented,
> all COM on one dedicated capture thread — so there is no native build
> step on the Windows machine. The architecture is as planned: two
> `AudioPipeline` instances (mic, WASAPI loopback) share the stage
> singletons and the sink under an `AudioInputSelector` that *is* the
> `IAudioEngine` the UI already talks to; switching stops the active
> pipeline, resets filter state via the new `IResettableStage`
> (parameters — band gains, thresholds — survive), and starts the other.
> Stereo → mono is the (L+R)/2 downmix in Echo.Core, sample-exactly
> tested; format negotiation requests 48 kHz float via AUTOCONVERTPCM
> with a mix-format fallback that logs what it got. System audio is
> gated on a headset; the howl warning applies to mic mode only (no open
> mic in the loopback path). Android registers the selector with a null
> loopback pipeline — hidden card, safe no-op, behavior unchanged. The
> WASAPI path is compile-verified in the sandbox and Windows-gated for
> the user's trial. Suite 241/241 (+22). Next: 5.4 settings persistence &
> safety limits.
>
> **Status update (patch 24, eighth device report).** The first on-device
> build of 5.3 did not compile: `AddKeyedSingleton<AudioPipeline>(
> "microphone", sp => …)` — the keyed overload's factory is
> `Func<IServiceProvider, object?, T>` whose second slot is the service
> key, and a one-parameter lambda does not convert (CS1593). The sandbox
> has no Android SDK, so the Android head had never compiled there; the
> fix was verified by building the real `AndroidAudioModule.cs` against
> real Echo.Core and the real DI abstractions with only the three
> hardware adapters stubbed — the old shape reproduces the error exactly,
> the fixed shape builds clean. One token changed (`(sp, _)`, the shape
> the desktop head already used); behavior byte-for-byte unchanged. Suite
> stays 241/241 — a compile error is pinned by the compiler, not by
> tests. Next: 5.4 settings persistence & safety limits.
>
> **Status update (patch 25, plan's 5.4 as designed, minus one item).**
> The settings surface grew exactly as planned — `IViewOptions` is now
> `IAppSettings` (same viewoptions.json, versioned DTO, per-key defaults,
> legacy files untouched) with the last volume, both safety ceilings,
> compression on/off (default on), ambient sensitivity and the last desktop
> input; the store caches the file in memory so the volume slider pays no
> disk read per drag tick, and the limits are re-clamped defensively on
> load. Safety limits are live, not cosmetic: the volume ceiling narrows
> GainStage.Ceiling and lowering it clamps the *current* gain in the same
> setter; the EQ ceiling clamps boosts in ApplyActiveToEngine (cuts
> untouched) and re-reads settings per apply. Recalibrate-from-audiogram
> sits on the EQ page above the presets. The one planned item that needed
> no code: the ProcessLoop semaphore wake-up already shipped in the patch
> 13/15 era — the design note below predates it. Suite 268/268 (+27). The
> whole Phase 5 list is now shipped; next: field trials of 5.2–5.4, then
> the user's own profiles against the real noise and howl.
>
> **Status update (patch 28, eleventh device report).** The report's verdict
> on the Bluetooth session — "I don't think the bluetooth's mic is working
> properly, at (may be early) phase 4 it was working better" — broke the
> patch 27 probe two ways, and the logcat proved both. First, both probes
> timed their reads while the freshly activated eSCO link was still settling
> (16 kHz measured ×2.66, 8 kHz ×7.2 — the session's settled 73 % agreed
> with neither). Second, the total-failure fallback kept the LAST candidate,
> not the best-measured one, so 8 kHz — the probe's own worst measurement —
> won by default: pace pinned at 70-73 %, ring 0/8192 throughout, 841 ring
> starves and 2097 sink underruns by stop. And the settled delivery number
> matched the previous report's 48 kHz-over-SCO session (71 % ≈ 73 %) at a
> different rate with a different resampler owner — the deficit follows the
> PIN, not the rate. Patch 28 makes the SCO open a candidate matrix: 16 kHz
> pinned → 8 kHz pinned → 48 kHz pinned → 48 kHz UNPINNED (the Phase 4 head,
> capture through the platform's voice-call chain), each measured after a
> warm-up drain that absorbs the settle backlog; first real-time candidate
> wins outright, best-measured otherwise; the winner is remembered per
> process so later starts skip the tour. TryOpenRecord/CloseRecord split
> OpenRecord so a probe failure can no longer tear down the routing (or end
> the session). New Core `MicDeliveryMeter` + `IMicDeliveryTelemetry`: the
> pace line now carries the source's own verdict — `mic 5874/8000 fps (73%)`
> — so the next report diagnoses itself. Suite 289/289 (+10).
>
> **Status update (patch 27, tenth device report).** Patch 26's SCO input
> pinning exposed the HFP link's real bandwidth: the soundcore Q11i session
> started healthy — `mic pinned to BluetoothSco · soundcore Q11i`, route
> detection and pinning all correct — and then paced at 71 % (34.4 k of
> 48 k frames/s) with 2508 ring starves and 3112 sink underruns by stop. The
> link carries 8 kHz CVSD or 16 kHz mSBC, never 48 kHz; opening the
> AudioRecord at 48 kHz asks the device HAL to resample in real time, and
> the DRA-LX2's HAL can't (~14 ms wall time per 10 ms of audio). Patch 27
> moves the resampling onto our side of the HAL boundary: the SCO route
> opens capture at 16 kHz (8 kHz if that cannot be constructed), a ~100 ms
> probe times the delivery straight after StartRecording and demotes a rate
> that cannot sustain real time before the pipeline ever reads, and a new
> Core `LinearUpsampler` (integer-ratio linear interpolation, 9 tests)
> feeds the 48 kHz port contract from the echo-mic thread. Wired and
> built-in routes untouched — full-band 48 kHz capture, byte-identical
> logs. Field data from the same report recorded: the wired sessions
> (wired headphones + pinned built-in mic) ran 98-101 % with 0 sink
> underruns, confirming patch 26's routing end to end; session 2-4's ~1242
> ring starves with pace 98-100 % and 0 underruns are absorbed by the sink
> buffer — a watch item, not a defect. Suite 279/279 (+9); the real
> AndroidAudioSource now compiles against the shim harness's Android.Media
> stubs, so Android-head edits get a compile gate before delivery. Next:
> on-device trial of the SCO session (the `sco probe` lines are the
> verdict), then the user's own profiles against the real noise and howl.
>
> **Status update (patch 26, ninth device report).** The report's first
> item was the sharpest diagnosis yet: "when I touch the phone I can hear
> it in the headset" — and the logcat named the cause, `route: wired
> headphones · built-in mic`. There was never literally a second mic: one
> AudioRecord, left to Android's default because patch 11 decided its
> route from the *output* list alone. Patch 26 makes capture input-first
> and pins the record with SetPreferredDevice — wired headset mic when
> Android exposes one, SCO input once the link is up, and every fallback
> now logs its reason, so the route line always says which mic and why.
> The report's safety ask ships with it: Settings → Microphone → "Prefer
> the phone's microphone", default off (headset mic first, phone mic only
> when the headset has none), persisted as `AllowPhoneMic`, applied per
> Start. AEC keys on the output being the phone speaker, not the route
> label. The same report's UI debts: the EQ overflow menu was dead because
> MenuFlyout items live outside the ItemsControl's visual tree (all three
> `$parent[ItemsControl]` command bindings resolved to null) — rows now
> carry an Owner and the menu binds through the DataContext; recalibrate's
> explanation hides behind an (i) flyout; the volume nudges moved beside
> the `Volume N%` label. Field data recorded: 1500 % + full boost howls,
> 1500 % + ~35 % boost does not — the loop's gain budget, exactly what
> 5.4's EQ boost ceiling caps. "Noisy Air: nothing new" noted. Suite
> 270/270 (+2); Android files compile-checked against the real
> Mono.Android ref surface. Next: on-device trial of the routing (the
> pinned-device line in logcat is the verdict), then the user's own
> profiles against the real noise and howl.

---

## 5.1 Ambient auto-switching (Patch 8)

**Idea.** The phone already has the best scene sensor there is — the
microphone that feeds the pipeline. A tiny analysis tap on the raw mic signal
classifies the room, and when the scene changes the app activates the matching
auto profile. Loud street / party / kitchen noise → **Party -auto** (less
boost, low dip). Quiet room / conversation → **Everyday -auto**. No buttons:
the EQ you tuned in 4.3 starts following your day.

**Design.**

- `AmbientScene` — `Quiet` / `Loud`. Two classes, two auto profiles; richer
  scene taxonomies (speech-in-noise, music) come later if 5.1 proves useful.
- `AmbientClassifierStage : IAudioStage` — **first** in the chain
  (Classifier → EQ → Gain → Limiter), analysis-only, bit-exact passthrough:
  it reads samples, never writes them.
  - Per 100 ms chunk: RMS in dBFS of the raw mic signal (input-referred —
    independent of the master volume slider, so it measures the *room*, not
    the app's output).
  - 1 s rolling window of chunk levels; window mean is the scene level.
  - **Hysteresis**: enter "loud" at ≥ −24 dBFS, go back to "quiet" only below
    −32 dBFS. The 8 dB no-man's-land in between means a room hovering around
    the threshold can never make the EQ flap.
  - **Dwell**: the window must sit on the *other* side for 3 s before a
    switch — a passing truck or a shouted sentence doesn't yank your EQ;
    moving into a genuinely loud place does, ~3 s after arrival.
  - Zero allocation in the steady state (pre-allocated window ring, sums only);
    raises one `SceneChanged` event per actual scene change, on the audio
    thread. Constants are public for on-device tuning.
- `AmbientAutoSwitchService` (Echo.Core, next to `EqProfileService`):
  - On scene change: Loud → activate **Party -auto**, Quiet → activate
    **Everyday -auto** — through the normal `IEqProfileStore.Save`, so the
    single-active invariant, `ApplyActiveToEngine`, the EQ page list and the
    editor all see exactly what a manual activation would have done.
  - **Self-healing**: if the target auto profile was deleted, it is
    regenerated first (`EqProfileService.RegenerateAutos`), then activated.
  - **Manual override wins**: activating a *user* profile from the EQ page
    turns auto-switching off (and the preference persists). The app never
    overrides a sound you chose on purpose. Activating an auto profile by
    hand is always allowed and doesn't disable anything.
  - **Preview guard**: while the EQ editor's live preview holds the engine,
    switching is suspended (the pending scene is applied the moment the
    editor hands the sound back) — the preview never gets stomped mid-slide.
  - Off by default; the flag persists (`IViewOptions` gains
    `AmbientAutoSwitchEnabled`, same JSON file as the extended-frequencies
    preference).
- **UI.** Settings: "Ambient auto-switch" card with a toggle and a one-line
  explanation. Home: a small status chip while amplification runs —
  `Ambient: quiet · Everyday -auto` / `Ambient: loud · Party -auto` — so the
  mechanism is visible, not magic. No chip when off or stopped.
- **Wiring.** Both heads register `AmbientClassifierStage` (singleton, first
  stage) and `AmbientAutoSwitchService`; `App.OnFrameworkInitializationCompleted`
  calls its `Initialize()` right after `EqProfileService.Initialize()`.
  No head-side logic — all in Echo.Core.

**Tests (+ ~20 → ~172).** Bit-exact passthrough; level math (−20 dBFS sine
measures ≈ −20); silence stays quiet; loud noise → Loud after the dwell;
hysteresis (level wandering inside the 8 dB gap never switches); flips back
after a quiet dwell; disabled service never switches; scene → correct auto
profile activated; deleted auto is recreated then activated; manual user
profile disables auto-switch and persists; preview suspension queues the
switch until release.

**On-device trial (after Patch 8).** Enable in Settings, start amplification:
silence → chip says quiet/Everyday; play loud music across the room → chip
flips to loud/Party within a few seconds; leave the room → flips back. Toggle
off → chip disappears, EQ stops moving.

---

## 5.2 Per-band compression (Patch 12)

**Idea.** The half-gain prescription is a static compromise, and the reason
it's *half* is recruitment (documented in `Prescription.cs`): a damaged ear
compresses loudness on its own, so full gain would hurt on loud passages.
4.4's limiter only protects against clipping — it reacts at full scale, far
above the comfortable range. Per-band compression closes that gap: quiet
sounds keep their boost, loud sounds in a given frequency region get less.
This is the WDRC (wide-dynamic-range compression) every hearing aid does.

**Design.**

- **3 frequency channels**, not 9: low (≈ 125–750 Hz), mid (≈ 750 Hz–3 kHz),
  high (≥ 3 kHz). Split with two 4th-order Linkwitz-Riley crossovers —
  power-complementary by construction, so the recombined signal is
  mathematically flat (verified by a test to ±0.5 dB), unlike summing nine
  peaking filters which comb and phase-shift. 3 channels is where budget
  hearing aids live (2–4 channels); the architecture allows more later by
  adding crossovers, not by redesign.
- Each channel: envelope follower (fast attack ≈ 5 ms, release ≈ 100 ms),
  soft-knee compressor reusing the Zölzer curve machinery from
  `SoftLimiter` (threshold ≈ −30 dBFS per channel, ratio 2:1), then the
  compressed channels are summed back.
- **Chain position**: EQ → **Compressor** → Gain → Limiter. The compressor
  must see the EQ-shaped signal (that's the frequency balance the ear needs
  help with) but act *input-referred*, before the master boost; the limiter
  stays last as the never-exceed safety net.
- No user-facing knob in 5.2 — same as the limiter in 4.4. Constants public;
  a "compression strength" preference is a 5.4 candidate.
- The classifier from 5.1 is untouched — compression and auto-switching are
  orthogonal (one shapes dynamics, one picks the static curve).

**Tests (+ ~18).** Flat-sum through the crossover bank (pink noise,
±0.5 dB); per-channel independence (low-band burst compresses, high band
untouched); attack/release timing bounds; loud passage → less output gain
than quiet passage *in the same channel*; limiter downstream sees reduced
peaks; bit-exact silence; allocation-free steady state.

**On-device trial.** Speech in quiet (should feel unchanged), then the same
speech against a loud fan / in traffic (louder consonants duck less harshly,
no more ducking-by-volume-slider), and the 4.4 loud-passage test again —
the limiter should barely engage now.

---

## 5.3 Desktop loopback EQ (Patch 13)

**Idea.** On the desktop head the microphone pipeline is for the room; the
other big use case is amplifying *what the computer plays* — video calls,
music, videos — through your own EQ curve. Loopback captures the system
output stream directly, so no mic, no room noise, no feedback risk from the
capture side (the usual headphone requirement still applies on the output
side when boosting).

**Design.**

- Desktop-only, Windows-first: **WASAPI loopback** (`AUDCLNT_STREAMFLAGS_LOOPBACK`)
  via a native shim — the desktop head already links PortAudio through
  `PortAudioRuntime`, so the loopback source follows the same pattern (native
  shim + `IAudioSource`-shaped adapter; PortAudio itself has no loopback
  support). Linux/macOS: explicitly out of scope for 5.3 (no portable loopback
  API; PipeWire's monitor devices would be a separate follow-up).
- **Stereo → mono**: loopback is stereo; the pipeline is mono 48 kHz. A
  downmix stage (L+R)/2 sits at the head boundary — Echo.Core's stages never
  see stereo. Output goes to the existing `PortAudioSink`.
- Second `AudioPipeline` instance (loopback source → same EQ/Gain/Limiter
  stages → sink), sharing the stage singletons with the mic pipeline. The
  two pipelines are mutually exclusive: switching mode stops one before the
  other starts (same guard pattern the latency probe uses).
- **Home UI**: an input selector — Microphone / System audio — enabled only
  on desktop heads; hidden on Android. selecting system audio requires a
  connected headset (feedback on open speakers is worse with loopback since
  the signal is already at listening level).
- Risk call-out: this is the biggest platform lift of Phase 5 (native shim,
  device format negotiation, exclusive-mode quirks). If the first working
  build is stereo-in/stereo-out instead of mono downmix, that's an acceptable
  intermediate step — the plan degrades gracefully.

**Tests (Echo.Core, + ~10).** Downmix math; mode-switch guard (mutual
exclusion, clean stop/start); shared-stage state survives a mode switch (EQ
gains persist, filter states reset). The WASAPI shim itself is build-gated:
verify on your Windows machine (sandbox has no Windows).

**On-device trial.** Play a video with known quiet dialogue → loopback +
Everyday curve raises dialogue audibility; ride the volume slider; confirm
no echo against the original system output (loopback latency ≈ one device
period, well under the ~50 ms annoyance threshold — the 4.4 latency card
measures mic→speaker, not this path; a loopback-specific figure can be added
if it feels off).

---

## 5.4 Settings persistence & safety limits (Patch 14)

**Idea.** The Settings hint says "Persistence, amplification presets and
safety limits arrive in Phase 5" — this closes the promise, and collects the
knobs 5.1/5.2/5.3 introduced into one place.

**Design.**

- Grow `IViewOptions` into the full settings surface (`IAppSettings`, same
  JSON file, versioned DTO): ambient auto-switch on/off + sensitivity
  (threshold offset), last-used volume percent (restored on start — the
  current 100 % default resets everyone's volume on every launch),
  last-used desktop input mode, compression on/off (default on).
- **Safety limits card**: master volume ceiling (100–1500 %, default 1500 %)
  wired to `GainStage.MaxGain` at runtime; EQ boost ceiling (+0…+40 dB,
  default +40) clamped in `ApplyActiveToEngine`. Both persisted; both
  re-clamped defensively on load.
- **Pipeline housekeeping**: replace the `ProcessLoop` polling
  (`Thread.Sleep(2)` + the `TODO(Phase 4)` comment) with a semaphore
  wake-up — fewer spurious wakeups, slightly lower idle CPU on Android.
- Presets: "amplification presets" are already the EQ profiles of 4.3; the
  5.4 addition is a one-tap "Recalibrate from audiogram" (regenerate autos)
  surfaced next to them, retiring the Settings-page burying of that action.

**Tests (+ ~12).** Settings DTO round-trip including legacy files (the
current two-field `viewoptions.json` must load unchanged); volume ceiling
clamping end-to-end (slider can't exceed it, engine obeys it); EQ ceiling
clamping in `ApplyActiveToEngine`; semaphore wake correctness (no lost
frames under burst, metrics unchanged).

**On-device trial.** Restart persistence (volume, toggles, mode), limits
act as expected, no regression in latency card, battery idle drain visibly
unchanged or better.

---

## 5.5 Feedback management (shipped early as Patch 11 — remainder below)

**The report.** First Phase 5.1 device run: pressing *Start listening* with
no headphones attached produces a loud whistle. Diagnosis: not a regression —
patches 8/9 provably did not touch the signal path (the ambient classifier is
bit-exact passthrough; patch 9 never touched audio). It is the classic
acoustic feedback loop: the pipeline feeds raw `AudioSource.Mic` through up
to 15× gain into the phone speaker, the speaker's output re-enters the mic,
and any loop with gain ≥ 1 at some frequency howls at that frequency.

**What Patch 10 shipped.** An amber warning on Home while amplification
runs with no headphones attached (headset monitor + a 2 s poll, so plugging
in clears it live), plus README guidance: run the 5.1 ambient trials with
headphones on — with the open speaker the howl itself also drives the ambient
classifier to "loud", which is correct behavior but confounds the test.

**What Patch 11 shipped (pulled forward after the second report).**
1. **Howl guard DSP** (`FeedbackSuppressorStage`, Echo.Core — planned as
   "adaptive feedback cancellation, out of scope", but a *detector + notch
   bank* turned out to be tractable and testable): 1024-pt FFT every 5.3 ms,
   narrow-parked-loud-bin detection (≥ 15 dB prominence, ≥ −40 dBFS, 12-frame
   dwell), up to six RBJ notches (−18 dB, Q 30) planted on the howl frequency,
   following slow drift and releasing 1.5 s after the tone dies. Sits
   Classifier → EQ → Gain → **Guard** → Limiter on Android.
2. **Stock mic processing discipline**: Android's `AutomaticGainControl`
   disabled on every route (it rode ~20 dB into the loop — howling below
   unity); `AcousticEchoCanceler` enabled on the built-in speaker route only.
3. **Wired-first capture routing**: wired headset/USB wins (no SCO at all —
   fixes the SCO toast + failed start with the 3.5 mm cable), Bluetooth SCO
   only when nothing wired is attached, and the built-in mic + speaker route
   starts instead of throwing when no headset exists.

**Remaining (folded into 5.4 / later).**
1. **Howl auto-duck (belt-and-braces) — shipped as Patch 32.** The notch
   guard handles the howl itself; the gain-ramp safety net for *pathological*
   cases (howls spread over many frequencies, six notches exhausted) landed
   when the device evidence arrived: the patch 31 trial ran whole sessions
   with five of six notches holding, wired and SCO alike. Trigger refined to
   match that evidence — notch bank ≥ 5 of 6 while the limiter rides its
   ceiling (the short-domain chain's reduction tops out near 1.3 dB, so
   "near-ceiling" means full-scale signal, not −6 dB) — then the master gain
   ramps down 3 dB a second to a −12 dB floor via a `GainStage.Duck`
   multiplier, a Home chip names it, and the user's next volume press takes
   it back (a stopped engine always releases). `SoftLimiterStage` itself
   needed no new API — `SoftLimiter.GainReductionDb` was already the
   diagnostics read; the ramp rides the gain stage, not the limiter.
2. **Optional `VoiceCommunication` capture experiment.** A Settings toggle:
   capture from the voice-call source (platform AEC/NS/AGC processing chain)
   instead of raw `Mic` for stubborn devices. Trade-offs: added latency,
   per-device variance, platform AGC fighting our gain staging — hence an
   experiment toggle, never a default. (Patch 11 already enables the
   *effect-level* AEC on the speaker route; this is the deeper
   processing-chain variant.) Patch 28's unpinned SCO candidate already rides
   the same chain's *routing* (mode + communication device, no device pin);
   this item would additionally swap the capture *source* — a different,
   deeper lever for the devices the candidate matrix still cannot satisfy.
3. **Explicitly out of scope:** true adaptive feedback cancellation
   (frequency-shifting / correlation-driven adaptive filters) —
   hearing-aid-grade DSP, far beyond the project's scope.

---

## Ordering & rationale

1. **5.1 first** — highest value per line of code, builds directly on 4.3's
   profile machinery, and its classifier is pure Echo.Core (zero risk to the
   Android head). Also the only candidate whose on-device tuning (thresholds)
   can inform 5.2's compression thresholds.
2. **5.2 second** — the DSP-heavy one; lands after 5.1 so both on-device
   trials can run together (limiter engagement before/after compression).
3. **5.3 third** — platform-heavy, Windows-gated, needs your machine.
4. **5.4 last** — pure consolidation; its volume-restore interacts with every
   earlier UI change, so it goes last to avoid re-work.

Every sub-phase ships as a numbered patch (`git apply` + commit message
included in its README, same as Patches 6–8), and none of them changes the
on-device-verified Phase 4 behavior without saying so in its README.
