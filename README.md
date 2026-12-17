# Echo — patch notes

This README doubles as the delivery log. Every patch gets a section here,
**oldest first**, so the notes read in the order the work actually happened —
patch 26 now sits before patch 27, and the newest patch is at the bottom.
Apply every patch of the latest round, in order (this round ships
patch 35 alone — patches 33 and 34 are already in your tree).

| Patch | One line |
| --- | --- |
| 15 | Phase 5.1 — burst-profile instrumentation + Release AOT (the 78 % → 100 % turn) |
| 17 | scene pickers stacked (UI-only) |
| 18 | overflow menu drops "Set active" (UI-only) |
| 19 | volume nudge buttons + tick-snapped sliders |
| 20 | the About page tells the story |
| 21 | Phase 5.2 — per-band compression (WDRC) |
| 22 | Phase 5.2 — the zero-allocation test counts only its own thread |
| 23 | Phase 5.3 — desktop loopback EQ (system audio as the second input) |
| 24 | Phase 5.3 — the Android head fills the keyed factory's second slot |
| 25 | Phase 5.4 — settings persistence & safety limits |
| 26 | device report — the headset mic, finally + EQ overflow-menu fix |
| 27 | device report — SCO capture at the link's native rate + delivery probe |
| 28 | device report — the SCO candidate matrix + mic delivery telemetry |
| 29 | device report — settle re-probe for the cold link · Bandwidth explainer · README reorganized |
| 30 | device report — the prescription stays under the whistle line · the band row takes its owner's values |
| 31 | device report — the ceiling sliders read out (dB / % next to their labels) |
| 32 | Phase 5.5 — howl auto-duck (the notch bank's belt-and-braces) |
| 33 | EQ editor — a copy button carries the viewed ear's curve onto the other ear |
| 34 | hearing test core — a threshold search, a tone-player contract and a guided session VM (page lands in patch 35) |
| 35 | hearing test on device — the audiogram page grows its measure card, the guided session gets its page and its AudioTrack voice |

## Apply the latest round (repo root, next to the patch files)

```bash
git apply --check echo-patch35-hearing-test-page.patch       # silent when OK
git apply echo-patch35-hearing-test-page.patch
dotnet test          # expect 340 passed locally too
git add -A
git commit -m "patch 35: the hearing test lands on the device — the audiogram page grows its measure card, the guided session gets its page and its AudioTrack voice, and Done/Discard walk the journal back home"
git push
```

## Build and listen-test in Release

```bash
dotnet build src/Echo.Android -t:Run -c Release -f net10.0-android
```

or in Rider: switch the run configuration from Debug to **Release**, then
Run. The first Release build is slower (the AOT step compiles ahead of
time); every launch after that is normal. Then the usual session — wired
headset, `adb logcat -s echo`, raise gain into the howl, stop after ~30 s —
and replace `logcat.txt`.

---

## Patch 15 — Phase 5.1: burst-profile instrumentation & Release AOT

Patches 12 and 13 each removed real per-Write work — and your new logcat
shows the pace moved from 74 % to 78 %. Four percent. When two structural
fixes buy four points, the deficit was never in the audio path's *work*; it
is in the *runtime executing that work*. This patch stops guessing about
that: it instruments the loop so the next logcat attributes the deficit
exactly, and it makes Release builds compile the whole DSP chain to native
code — which is the fix.

### What your logcat proved

The good news first: patch 14 is verified. `dotnet test` → **188/188**, the
prescription is live, and the guard is fighting where your audiogram said it
would — notches planted at **6000, 4172, 6375, 516 and 6047 Hz**, planted
*and* released, exactly the 6 kHz / 500 Hz bands the half-gain rule pushes
hardest. Prime-then-play works too: `playback started · 2880 frames (60 ms)
pre-queued`.

The bad news is the same story as patch 12, only slightly less of it:

- `pipeline stopped · frames 1119360` over the 29.99 s session = **37 327
  frames/s — 77.8 % of realtime**. Playback consumed ~1 439 400 frames; the
  pipeline delivered 1 119 360. The missing **320 000 frames (6.7 s of
  silence, 22 % of the session) are the "low noise" you hear** — choppy,
  gap-filled audio reads as rough static.
- **`ring overruns 668`** — 668 × 480 = 320 640 mic frames deleted at the
  ring. That matches the playback deficit to within 0.2 %: the capture side
  is healthy, the process loop simply cannot keep up.
- **`sink buffered ~0/8208`** on every pace line, **`sink underruns` climbing
  105 → 695** — the device buffer never holds anything; the mixer eats every
  frame the moment it lands.
- Pace lines 73 → 76 → 77 → 78 → 78 → 78 %: it is pinned below 100 %, not
  oscillating. A CPU-bound loop, not a pacing bug.

### Why patches 12–13 could not fix this

Patch 13 removed the per-Write `UnderrunCount` poll and the per-change log
lines — genuinely wasteful work — and the pace rose 74.25 % → 77.8 %. So the
per-Write telemetry was worth ~4 %, not the ~30 % the lockstep math assumed;
it was a *symptom amplifier*, not the engine. What remains is the loop's own
cost: per burst of 480 frames the chain runs a 9-biquad EQ over every sample,
a **1024-point FFT every 5.3 ms** in the howl guard, the notch cascade, the
limiter and the RMS classifier — on a phone — while the csproj said
`AndroidEnableProfiledAot=false`. Debug deploys run Mono JIT; that flag
additionally kept every Release build off profiled AOT. The DSP chain has
been running on the softest possible runtime the whole time, and a ~10 ms
per-burst budget cannot absorb that.

### What the patch does

1. **`Echo.Android.csproj` — Release builds AOT the DSP.**
   `AndroidEnableProfiledAot` → `true`. A Release build pre-compiles the
   profiled assemblies to native code: the EQ biquads, the guard's FFT and
   the whole stage chain stop being interpreted IL. **Listen-test a Release
   build** (commands below). Debug still deploys and debugs normally — just
   do not judge the pace from it.
2. **The pace line now ends in a burst profile.** Every 5 s line carries
   where the loop actually spent its time, in milliseconds per burst:
   `· burst profile: wait 0.00, ring 0.02, AmbientClassifierStage 0.05,
   EqualizerStage 0.31, GainStage 0.01, FeedbackSuppressorStage 1.20,
   SoftLimiterStage 0.08, write 11.85 ms/burst`
   — wait (no data), ring (copy), one entry per stage by name, and the sink
   write. If pace is ever below 100 % again, that line names the guilty
   phase directly; no more hypothesis patches. The profile costs a handful
   of clock reads per burst and allocates nothing.
3. **The guard's FFT duty is halved.** Analysis stride `Hop` 256 → 512
   (one FFT per ~10.7 ms instead of ~5.3 ms), `DwellFrames` 12 → 6 and the
   streak decay 3 → 6 — the wall-clock dwell (~64 ms) and release
   responsiveness are *identical*, so detection latency is unchanged, at
   half the detector's CPU cost. This matters most in a Debug build, and it
   buys margin even under AOT.
4. **The guard hears 125 Hz now.** Your audiogram patch prescribes +33 dB at
   125 Hz and 250 Hz, so a Larsen loop there is reachable — and the old
   300 Hz detection floor was blind to it. `MinFreqHz` 300 → 90 (mains hum
   at 50/60 Hz stays out of range one bin below), and low-band notches widen
   to cover at least 1.5 FFT bins: a fixed Q 30 notch at 140 Hz was a 4.7 Hz
   sliver a half-bin-off howl could slip past. High bands are unchanged
   (Q 30 ≈ 200 Hz wide at 6 kHz); a ~70 Hz cut at 500 Hz is still surgical
   next to the ~115 Hz 1/3-octave notches commercial suppressors use.
5. **Tests: 190/190 green** (188 before: two new — a 125 Hz howl gets a
   notch, and that notch eats it by ≥ 6 dB despite parking a bin away).

### What you should see and hear

In a **Release** build: `pipeline pace: 48000 frames/s (100%)` on every 5 s
line, `sink underruns` standing still, `headset stopped · underruns: 0` (or
a handful). The low static should be **gone** — it was the 22 % of audio the
loop could not deliver. The whistles should be quieter or absent, and any
that survive get named by `notch planted @ …` lines, now including the low
bands.

If pace is still below 100 %: send the pace lines verbatim. The burst
profile will say `write 11.9 ms/burst` (HAL per-call cost → the next patch
batches writes), or a stage name dominating (we optimize that stage), or all
numbers tiny with pace still low (a scheduler problem — a different fix, and
we will know it is one).

### What to capture next

One wired Release session, ~30 s, gain raised into the howl:

- **`pipeline pace: 48000 frames/s (100%)`** on every pace line and
  `headset stopped · underruns: 0` (or a handful) → the loop is fixed; the
  burst profile is now just confirmation, and what you still hear is pure
  acoustics at the high-gain bands — the notch lines name those frequencies.
- **Pace still < 100 %** → the `burst profile` fields are the verdict; paste
  the pace lines and the next patch targets exactly what they name.

## Patch 17 — scene pickers stacked (UI-only)

The Settings page put the Quiet-scene and Loud-scene pickers side by side in
two fixed 280 px columns. On a phone the card is ~300 px of usable width, so
the Loud picker (label, dropdown and all) ran off the right edge — the
screenshot shows the truncation. Patch 17 stacks them:

- **One picker per line**, each stretching the full card width — no fixed
  pixel widths anywhere.
- A **label above each dropdown**: `Quiet scene (everyday)` and
  `Loud scene (party)`, slightly bolder so the pairing reads at a glance.
- No logic changes: same bindings (`SelectedQuietProfile` /
  `SelectedLoudProfile`), same auto-switch behavior, same tests
  (205 passing).

Apply, rebuild, and check Settings — both pickers with their labels should
now be fully on screen, and the ambient note ("Quiet environment detected ·
… is active") keeps updating underneath as before.

## Patch 18 — overflow menu drops "Set active" (UI-only)

The profile row offered "Set active" in **two places**: the one-tap button
next to the name and the first entry of the three-dots menu. Patch 18
removes the menu entry — the menu is now exactly
**Edit / view · Duplicate · Delete** — and the row's visible **Set active**
button stays as the one way to activate (it hides itself while the profile
is already active, same as before).

No logic changes: same `ActivateCommand`, same tests (205 passing).

About the two listen tests: the 'tweeks' session is the expected clean
picture (no howl, `sink underruns 0`, `headset stopped · underruns: 0`);
the 'Everyday -auto' session is the known behavior — the audiogram-driven
gains push the loop into howling at 3–6 kHz and the guard chases it with up
to six concurrent notches before the room settles. That gap between your
tuned profile and the auto profile is exactly what Phase 5.2 (per-band
compression) will narrow.

## Patch 19 — volume nudge buttons + tick-snapped sliders

Dragging a 240 px slider across a 500 % stage cannot land on exactly
100 % — and 100 % (unity, "as heard") is precisely the value you want when
comparing profiles. Patch 19 gives the volume control exact stops:

- **Three buttons under the sliders**: `−10 %` · `100 %` · `+10 %`.
  The step is a fixed 10 points — the same grid the slider ticks already
  use, so every press lands on a mark. A relative step (say 50 % of the
  current value) was considered and rejected: at 1000 % it would jump 500
  points, half the first stage, in one tap. Big moves stay the slider's
  job; the buttons are for precision.
- **`100 %` resets to unity** — the exact passthrough reference point,
  one tap.
- **The sliders now snap to ticks** (`IsSnapToTickEnabled`): dragging also
  lands on multiples of 10, including 100, and stops being a precision
  sport everywhere.
- Buttons clamp at mute (0) and the 1500 % ceiling; stage sliders still
  reveal exactly as before (500 %, 1000 %). 3 new VM tests → 208 passing.

Apply, rebuild, and on Home tap `100 %` after any listening experiment to
return to the exact room-passthrough reference.

## Patch 20 — the About page tells the story

The About page was still the Avalonia template ("Welcome to Avalonia!").
Patch 20 fills it with what the app actually is, in the same card layout
the rest of the pages use:

- **Identity** — Echo, one-line pitch, and the version
  (`0.1.0 (Phase 5.1)`, bumped from the stale "Phase 1").
- **What Echo is** — phone + headset → on-device 48 kHz pipeline: 9-band EQ
  (125 Hz – 8 kHz), master volume to 1500 %, feedback suppressor, soft
  limiter; nothing leaves the device.
- **What it does** — amplify, prescribe from the audiogram (half-gain /
  Byrne, neighbour-fill for unmeasured rows), Everyday + Party with the
  ambient auto-switch, user profiles with steppers and live preview, and
  the guard rails (howl notches, limiter, no-headset warning).
- **Use it safely** — start at 100 % and raise slowly; wear headphones;
  stop first, tune second.
- **Important** — the PSAP disclaimer from the view model, amber-bordered
  so it reads as the legal line it is.
- **Under the hood** — Avalonia + .NET, plain-C# DSP over
  AudioRecord/AudioTrack, Release AOT, unit-tested suite.

Text only — every claim maps to shipped code; no logic changes (208
passing).

## Patch 21 — Phase 5.2: per-band compression (WDRC)

The half-gain prescription is a static compromise, and the reason it is
*half* is recruitment: a damaged ear compresses loudness on its own, so
full gain hurts on loud passages. The 4.4 limiter only reacts at full
scale, far above the comfortable range. Patch 21 ships the WDRC layer
every hearing aid runs, exactly as planned in 5.2:

- **3 frequency channels, not 9** — low ≈ 125–750 Hz, mid ≈ 750 Hz–3 kHz,
  high ≥ 3 kHz, split by two 4th-order Linkwitz-Riley crossovers
  (`LinkwitzRiley3Way`: two cascaded 2nd-order Butterworth sections per
  leg). LR4 legs are power-complementary, so the recombined signal has no
  comb filtering — the test sweeps 12 sine probes across the spectrum and
  pins the sum to ±1.5 dB (measured worst ≈ −1 dB just above 750 Hz: the
  3-way mid leg carries the second split's filter phase; the textbook
  mathematically-flat claim is the 2-way case). More channels later means
  more crossovers, not a redesign.
- **Per channel**: peak envelope follower (5 ms attack / 100 ms release)
  feeding a Zölzer soft-knee compressor — the same curve construction the
  SoftLimiter uses, generalised from the limiter's brickwall (ratio ∞) to
  **2:1 at −30 dBFS** with the same 6 dB knee. Below the knee the channel
  is an identity; above it, over-threshold dB are halved. Downward only,
  no makeup gain.
- **Chain**: Classifier → EQ → **Compressor** → Gain → Guard → Limiter in
  both heads. It sees the EQ-shaped signal but acts input-referred, before
  the master boost; the limiter stays last as the never-exceed net — the
  test shows a hot passage through 15× lands at less than half the
  limiter's engagement once compression ran first.
- **No user-facing knob** (same call as the 4.4 limiter). All constants
  public (`PerBandCompressor.ThresholdDb`, `Ratio`, `AttackTauSec`…), plus
  `MaxGainReductionDb` diagnostics for the next logcat — the pace line now
  also carries the `CompressorStage` ms/burst slot.
- **Tests +11 → 219**: crossover flatness sweep and band rejection (200 Hz
  down 40+ dB in mid, 70+ dB in high), quiet-passes / loud-compressed,
  compression confined to its own channel (6 kHz component untouched
  within 0.5 dB while the 200 Hz burst yields ≥ 5 dB), attack within 30 ms
  and release inside 600 ms, limiter relief, bit-exact silence, frame
  count, zero-allocation steady state.

### On-device trial for 5.2 (after apply)

Speech in quiet should feel unchanged. Then the same speech against a loud
fan or in traffic: loud consonants should duck less harshly (the loud band
gives back gain instead of you riding the volume slider). Then the 4.4
loud-passage test at high volume — the limiter should barely engage now
(the pace line shows `CompressorStage` cost per burst; expect roughly the
Equalizer's order of magnitude).

## Patch 22 — Phase 5.2: the zero-allocation test counts only its own thread

Your `dotnet test` came back **218/219** with one red test — and it was the
newest one: `PerBandCompressionTests.Steady_state_allocates_nothing`,
expecting gen-0 to hold still during 2 000 compressor bursts and watching it
climb 32 → 45. The stage was never leaking; the failure was in how the test
looked.

`GC.CollectionCount(0)` is a **process-wide** counter, and xUnit runs test
classes in parallel. While the burst loop ran its 1.6 s on one thread, the
allocation-heavy DSP tests (sine generators, cloned buffers) ran on other
threads — their garbage filled gen-0 **13 collections** deep. The loop could
have been perfectly clean and the counter would still climb. The sandbox
passed the same code: fewer cores, luckier scheduling. A test that passes by
scheduling luck is a flake, and this one failed on exactly that luck.

The fix measures what the claim actually is:

- `GC.GetAllocatedBytesForCurrentThread()` sampled before and after the
  burst loop — **this thread's** bytes, so parallel test classes can no
  longer count each other's garbage. The claim is also byte-exact now,
  instead of collection-count-approximate.
- The burst lives in a `NoInlining` helper called once for warm-up (200
  bursts — tiered compilation and the loop's on-stack replacement settle
  before the measured pass) and once for the measurement itself.
- Verified on a repro of the exact device condition — an allocation-free
  loop with another thread pouring ~MBs of garbage alongside it: the old
  counter climbed **+11…+12 collections** on every run; the new counter read
  **+0 bytes**, every run. Same workload, same pressure, deterministic
  verdict.

No production code changed — `CompressorStage.Process` →
`PerBandCompressor.ProcessSample` → `LinkwitzRiley3Way.Process` is scalar
float math end to end, and now the suite *proves* that on the audio
thread's own ledger instead of borrowing the heap's. Suite stays **219**:
the test got better, not more numerous.

## Patch 23 — Phase 5.3: desktop loopback EQ (system audio as the second input)

The microphone pipeline amplifies the room. The other big thing Echo can
amplify is *what the computer plays* — a video call's dialogue, music, a
talk — through your own EQ, your per-band compression and your volume.
Patch 23 adds that second input on the desktop head: an **Input** card on
Home — **Microphone / System audio** — backed by Windows WASAPI loopback.

- **One selector, two pipelines, same stages.** `AudioInputSelector`
  (Echo.Core) is now the `IAudioEngine` the UI already talks to — the
  ViewModels did not change shape. It owns two `AudioPipeline` instances
  (mic capture, WASAPI loopback) that share the stage singletons and the
  sink, and makes them mutually exclusive: switching while running stops
  the active pipeline first (same guard pattern the latency probe uses),
  clears the stages' **filter memory** — biquad state, envelopes, the
  classifier's scene window, the guard's notches, via the new
  `IResettableStage` — and starts the other one immediately, so the
  amplified sound follows the selector without a manual stop/start. While
  stopped the switch only steers the next Start. Parameters survive the
  switch: the prescription's band gains, the compression threshold and the
  limiter ceiling are deliberate state, not filter memory.
- **No native shim — pure C# COM interop.** The plan expected a native
  WASAPI shim like the PortAudio runtime; the built-in COM hosting of
  modern .NET made it unnecessary: `WasapiLoopbackSource` declares the
  smallest WASAPI surface by hand (`[ComImport]`, vtable order commented)
  and compiles on every platform while activating only on Windows. No MSVC,
  no extra build step on your machine. The capture thread owns all COM
  (CoInitializeEx → device → client → capture client), signals readiness —
  or the failure — back to `Start()`, so a bad device becomes
  `EngineState.Failed` with the real message in the red banner.
- **Format handling.** We request 48 kHz stereo IEEE float with
  `AUTOCONVERTPCM | SRC_DEFAULT_QUALITY`, so the engine converts whatever
  the endpoint really runs; if it refuses the flag we take the mix format
  as-is and log exactly what we got. The first console line of every
  loopback session names it:
  `[echo] loopback: capturing the default output · 48000 Hz, 2 ch float32 → mono 48 kHz`
  (and, if the engine refused 48 kHz, a line that says so with the fix).
- **Downmix at the boundary.** N channels → mono by plain average — stereo
  is exactly (L+R)/2, which cannot clip. The math lives in Echo.Core
  (`Downmix`) next to the WAVEFORMATEX/EXTENSIBLE parser (`PcmFormat`), so
  the suite pins the conversion and the byte layouts sample-exactly while
  only the pointer passing stays desktop-side.
- **Safety carried over.** System audio is gated on a connected headset —
  the loopback signal is already at listening level, so open speakers
  would take the whole boost directly; the VM enforces the gate (disabled
  radio + refused switch), the 2 s poll re-checks it live, and the howl
  warning now only applies to microphone mode: loopback has no open mic in
  the path, so there is no acoustic loop. The EQ, compression, master
  volume and limiter apply identically in both modes — that is the point.
- **Android untouched by behavior.** The Android head registers the same
  selector with a null loopback pipeline: `HasSystemAudio` false, the Home
  card hides itself, `SwitchTo(SystemAudio)` is a safe no-op. Registration
  change only — the phone's chain, behavior and pace lines are byte-for-byte
  what patch 22 shipped.
- **Tests +22 → 241**: downmix math (stereo average, mono identity, 5.1,
  clamping), native format parsing (float tag, EXTENSIBLE-with-subformat
  — what mix formats really are — int16, unknown tags), the selector's
  mutual exclusion with exact stop-before-start ordering, filter-state
  reset with surviving parameters, error forwarding, the head-without-
  loopback no-op, and the VM's card visibility, gating, description and
  warning changes.

### On-device trial for 5.3 (your Windows machine)

The sandbox compiles the WASAPI path everywhere but can only *run* it on
Windows — so this trial is yours:

1. `dotnet run` the Desktop head (or `dotnet build src/Echo.Desktop -c
   Release` and run it). Home should show the Input card.
2. Mic mode: normal listening as before. Then switch to **System audio**
   (headphones on) while running — the sound should cross over without a
   manual stop/start, and the console shows the `loopback: capturing…`
   line.
3. Play a video with quiet dialogue: the Everyday curve should raise it,
   the volume slider rides it, and no echo of the output should leak in
   (loopback latency ≈ one device period).
4. Pull the headphones and check the System-audio radio disables itself;
   switch back to Microphone and confirm the howl warning still appears
   there when running without headphones.
5. The phone build is unchanged in behavior — a quick smoke test that the
   Home card is *absent* on Android and listening works as before is
   enough.

## Patch 24 — Phase 5.3: the Android head fills the keyed factory's second slot

The first on-device build of 5.3 never reached the phone:
`AndroidAudioModule.cs(67,68): error CS1593: Delegate
'Func<IServiceProvider, object?, AudioPipeline>' does not take 1
arguments`. Patch 23 turned the mic pipeline into a keyed registration,
and the keyed overload's factory is `Func<IServiceProvider, object?, T>`
— the second parameter is **the service key**, not noise. The desktop
head wrote its factories as `(sp, _) => …` and compiled; the Android
head kept the old one-parameter lambda and did not.

The fix is one token plus a comment: `sp =>` → `(sp, _) =>`, the same
shape `PortAudioModule` already shipped. The key is discarded exactly
like on the desktop; nothing about the registration's behavior changes,
and the phone's chain, pacing lines and logcat output are byte-for-byte
what patch 22 verified.

Why the sandbox did not catch it: there is no Android SDK here, so the
Android head never compiled in the sandbox — `dotnet test` builds Core
and the tests only, and 241/241 passed on your machine too, minutes
before the Android build failed. The fix was verified the honest way:
the **real** `AndroidAudioModule.cs` compiled against the real
Echo.Core and the real DI abstractions package with only its three
hardware adapters stubbed. The old lambda reproduces your error exactly
(same line, same column, same message); the fixed lambda builds clean.
Desktop and shared-UI heads still build; the suite stays **241/241** —
a compile error is pinned by the compiler itself, not by tests.

## Patch 25 — Phase 5.4: settings persistence & safety limits

The Settings page's old hint promised "persistence, amplification presets
and safety limits arrive in Phase 5" — this closes it, and collects the
knobs 5.1/5.2/5.3 introduced into one place.

- **The full settings surface (`IAppSettings`).** `IViewOptions` grew up and
  was renamed — same `viewoptions.json` file, same per-key defaults, so
  every older file keeps loading unchanged, and the DTO now carries a
  `Version` (2 from here on). New keys: last-used volume percent, master-
  volume ceiling, EQ boost ceiling, compression on/off (default on), ambient
  sensitivity offset, last-used desktop input mode. The store also caches
  the file in memory now — the old one re-read the disk on every property
  get, which the volume slider (a write per drag tick) would have paid
  read-plus-write for. Safety limits are re-clamped defensively on load: a
  hand-edited file can never widen a ceiling (100–1500 %, 0–40 dB, ±12 dB).
- **Volume survives a restart.** Home restores the persisted percent (and
  ceiling) at construction and writes through on every change. No more
  "everything reset to 100 % on every launch".
- **Safety limits card.** The master-volume ceiling (100–1500 %) narrows
  `GainStage.Ceiling` at runtime — and lowering it clamps the *current*
  gain down in the same setter, so live audio obeys before you leave the
  page. The EQ boost ceiling (+0…+40 dB) clamps boosts in
  `ApplyActiveToEngine`, read live: drop the ceiling and touch any profile
  and the boosts drop with it. Cuts are never limited — a ceiling limits
  how loud, never how corrective.
- **Per-band compression on/off.** Default on; off bypasses the stage
  bit-exactly (a straight passthrough, not the below-knee identity). The
  limiter stays last either way.
- **Ambient sensitivity.** A −12…+12 dB offset slides *both* classifier
  thresholds together — the hysteresis gap that prevents flapping never
  changes — so you can make auto-switching eager or conservative without
  touching its stability.
- **Last input mode restores on start.** Desktop only, and gated exactly
  like a manual switch: system audio restores only with a headset connected
  (the persisted mode is kept for the next plugged-in launch otherwise).
- **Recalibrate from audiogram** now lives on the EQ page, right above the
  profile list — the one-tap regenerate that Settings used to bury.
- **The plan's pipeline-housekeeping item needs no code**: the
  `Thread.Sleep(2)` poll and its TODO were already replaced by the semaphore
  wake-up in the patch 13/15 era — the design note below predates that.
- **Tests +27 → 268**: store round-trip/defaults/defensive clamps/version,
  gain ceiling behavior (including the live retro-clamp and saturation),
  compressor bypass bit-exactness, volume restore/persist/ceiling clamps,
  persisted input mode, EQ ceiling clamps-boosts-not-cuts, classifier
  offset both directions + clamp, the one-tap recalibrate, and the
  composition-root startup path now mirrors App's Phase 5.4 restore block.

### On-device trial for 5.4

1. Set the volume to something non-default (say 320 %), switch auto-switch
   on, then force-stop the app (or reboot the phone) and relaunch: Home
   should come back at 320 % — not 100 %.
2. Settings → Safety limits: drag the master-volume ceiling to 600 % —
   the current volume (and the sound) drops immediately; the +10 button
   refuses to go past 600 %; after another restart Home's third slider
   never reaches beyond 600 %.
3. Drag the EQ boost ceiling to +12 dB and open the EQ page: the active
   profile's boosts collapse to +12; band cuts keep their depth.
4. Toggle per-band compression off while listening to speech in noise: the
   sound relaxes to the pre-5.2 EQ-and-volume chain; toggle back on and
   quiet consonants lift again. The choice survives a restart.
5. Ambient sensitivity: +6 should make auto-switch reach "loud" in a
   moderately noisy room noticeably sooner; −6 should need a genuinely
   loud place. Passing noise must still never flap the EQ (the dwell and
   the hysteresis gap are untouched).
6. Desktop: switch to System audio, quit, relaunch with headphones on — it
   should come back in system-audio mode; relaunch with headphones off —
   it should come back on the microphone, with the persisted mode intact.
7. The latency card and the pace lines must be unchanged — this patch
   touches no steady-state audio path except the compressor bypass.

## Patch 26 — device report round: the headset mic, finally

Your report named five things and the logcat named the cause of the first:
`route: wired headphones · built-in mic`. The app was never literally using
*two* mics — there is one `AudioRecord` — but nobody had told it which
device to bind to. Patch 11 decided the route from the **output** list alone
and left capture to Android's default, and Android's default for
`AudioSource.Mic` is only a hint: with plain headphones attached, capture
quietly stayed on the phone's body mic, which is why touching the phone is
audible in the headset.

- **Capture is input-first and pinned now.** The input device list is
  consulted first: a wired (3.5 mm / USB-C) headset whose mic Android
  exposes is pinned to the record via `SetPreferredDevice` before recording
  starts — the cable wins the input, not just the output. Bluetooth SCO
  paths pin the SCO input device once the link is up. Every fallback logs
  its *reason*: `wired headset mic · input device will be pinned`,
  `wired headset output · no headset mic found — phone mic by necessity`
  (the connector's mic contact dead or a CTIA/OMTP mismatch),
  `wired headphones · phone mic (no headset mic on the cable)`,
  `phone mic preferred (settings) · headset mic ignored`. So the next
  logcat always says which mic is capturing and why — the diagnosis your
  report had to guess at.
- **The phone-mic switch you asked for.** Settings → **Microphone** →
  "Prefer the phone's microphone", **default off**. Off: the headset mic is
  the rule and the phone mic fills in only when the headset has none — an
  earpiece or plain headphones, exactly as you specified. On: the phone's
  mic is preferred even with a headset on — the phone-on-the-table mode.
  It applies from the next Start listening (the same contract as a mid-run
  headset plug-in) and persists via the 5.4 settings store
  (`AllowPhoneMic`). AEC now keys on the *output* being the phone speaker
  rather than the route label, so it stays off when the phone mic is
  preferred but a headset is on the ears.
- **The EQ overflow menu is alive again.** Edit / view · Duplicate · Delete
  bound through `$parent[ItemsControl]` — but a `MenuFlyout` hosts its items
  in a popup *outside* the ItemsControl's visual tree, so all three command
  bindings resolved to null and taps did nothing (the row's own buttons
  kept working because they sit inside the tree). Rows now carry an `Owner`
  reference to the page's view model and the menu binds through the
  DataContext, which survives the popup hop. A test locks the contract.
- **Recalibrate's prose hides behind an info icon.** The EQ page opens on
  the title and the button; the "(i)" at the right of the title holds the
  explanation in a flyout, and the post-action note stays under the button.
- **Volume nudges sit beside the label.** −10 % · 100 % · +10 % moved from
  below the sliders up into the header row, next to `Volume N%` under the
  status — the place your report asked for.
- **The whistle data point is recorded and it fits.** 1500 % volume with a
  full-strength boost howls; the same volume with ~35 % boost does not —
  that is the acoustic loop's gain budget, and Phase 5.4's **EQ boost
  ceiling** is the lever that caps exactly that term. Try the boost ceiling
  at +12 dB with the volume high: the 5.2 compressor narrows the gap, the
  ceiling narrows the loop gain, and the guard's notch lines in the logcat
  tell you which frequencies still fight.
- **Tests +2 → 270**: `AllowPhoneMic` default + persistence round trip, and
  every EQ row carrying its owner (the flyout binding contract). Android
  changes compile-checked against the real Mono.Android API surface
  (`SetPreferredDevice`, `GetDevicesTargets.Inputs`, `BuiltinMic`).

### On-device trial for patch 26

1. Wired headset attached, `adb logcat -s echo`, Start: the route line must
   say which mic was chosen and the very next line must name the pinned
   device (`mic pinned to WiredHeadset · …`) or the explicit fallback
   reason. Touch the phone body: with a headset mic present the touch noise
   must be gone; if the cable has no mic, the log says so and the noise is
   the phone mic being the only one there is.
2. Settings → Microphone: toggle "Prefer the phone's microphone" on, Stop,
   Start — the logcat route line becomes `phone mic preferred (settings)`
   and touching the phone is audible again (it is now the chosen mic).
   Toggle back off, restart, the headset mic returns. The toggle survives
   an app restart.
3. EQ page three-dots menu: Edit / view opens the editor; Duplicate opens
   an unsaved "… copy"; Delete shows the inline confirmation (autos keep
   hiding Delete). All three must actually act now.
4. EQ page: the recalibrate card shows title + info icon + button; tapping
   the (i) reveals the explanation; Recalibrate itself still works and
   still prints its note.
5. Home: −10 % · 100 % · +10 % sit in the row with `Volume N%` under the
   status line; the sliders and the stage behavior are unchanged.
6. The whistle check: max volume + the active profile at full boost howls
   (unchanged physics); drag the EQ boost ceiling to +12 dB in Settings and
   the howl margin should widen at the same volume.

## Patch 27 — device report round: the Bluetooth session at real time

The report was two verdicts in one. The wired sessions vindicated patch 26
end to end — `route: wired headphones · phone mic (no headset mic on the
cable)` + `mic pinned to BuiltinMic`, pace 98–101 %, sink underruns 0 — and
then the Bluetooth session named the next bug by itself: `mic pinned to
BluetoothSco · soundcore Q11i` started fine and immediately settled at
**71 % pace** (34.4 k of 48 k frames/s), 2508 ring starves and **3112 sink
underruns** by stop. Choppy audio over Bluetooth is exactly what that looks
like.

- **Why.** The HFP/SCO link carries 8 kHz CVSD or 16 kHz mSBC — never
  48 kHz. Patch 26 pins the SCO input device (correct), but the record was
  still opened at 48 kHz, which asks the phone's HAL to resample 16k→48k in
  real time. Your DRA-LX2's HAL can't: every 10 ms of audio took ~14 ms to
  deliver, so the mic thread fell permanently behind, the pipeline starved,
  the sink drained.
- **The fix moves the resampling onto our side.** The SCO route now opens
  the capture at the link's **native rate** — 16 kHz first, 8 kHz if that
  cannot be constructed — and a ~100 ms **probe** right after
  StartRecording times the actual delivery; a rate that cannot sustain real
  time (the failure the report caught ran at 1.4× real time) is demoted to
  the next native rate *before the pipeline ever reads*. The adapter then
  resamples capture-domain frames to the 48 kHz contract itself with a new
  Core `LinearUpsampler` (exact integer-ratio linear interpolation) — a few
  multiplies per frame on a thread with 10 ms of slack per burst, replacing
  a real-time HAL dependency with code we control and can test. The probe
  logs its verdict, so the next report says in one line which rate won and
  how fast it delivered.
- **The wired and built-in routes are untouched**: full-band 48 kHz
  capture, byte-identical log lines. The probe and reopen machinery only
  runs on the SCO route.
- **One honest trade-off, inherent to Bluetooth.** A SCO mic is an 8/16 kHz
  device — the capture path over Bluetooth carries voice-band audio no
  matter who resamples. That is the same bandwidth every phone call uses,
  and it is what your headset's mic physically sends; the wired headset mic
  path remains full-band. If you ever want full-band capture on the
  Bluetooth headset, the A2DP-direction is a different product decision —
  say the word and it gets scoped.
- **Tests +9 → 279**: the upsampler's ratio contract, ramp exactness,
  constant-signal pass-through, chunk-vs-whole identity (the feed is per
  10 ms read), the priming offset, Reset semantics and the rejected-rate
  guards. The shim harness now compiles the **real** `AndroidAudioSource.cs`
  against stubbed Android.Media surfaces — Android-head edits get a compile
  gate before they reach your machine, not only on it.

### On-device trial for patch 27

1. Wired headset session, Release, `adb logcat -s echo`: identical to the
   report's healthy sessions — no `sco probe` lines, pace 98–101 %,
   underruns 0.
2. Bluetooth headset (soundcore Q11i), Stop → Start: expect
   `sco probe · 16000 Hz: 1600 frames in ~100 ms · nominal 100 ms · ok`
   then `mic started · AudioRecord 16000 Hz mono PCM16 → 48000 Hz (×3) ·
   route BluetoothSco`, and then the real verdict: **pace 98–101 % on every
   5 s line, sink underruns standing still, audio smooth at high volume**.
3. If the probe demotes: `sco probe · 16000 Hz … slow` → reopen at 8 kHz →
   `AudioRecord 8000 Hz mono PCM16 → 48000 Hz (×6)`. Either end state is a
   working session; paste the probe lines and the pace lines either way —
   they decide whether the HAL needed the fallback and whether the SCO
   *output* path (still 48 kHz, sink-side) shows any residual cost in the
   burst profile's `write` field.

## Patch 28 — device report round: the Bluetooth session at real time, round two

Your verdict — "I don't think the bluetooth's mic is working properly, at
(may be early) phase 4 it was working better" — was right, and this time the
logcat convicted patch 27's own probe. The session started healthy
(`mic pinned to BluetoothSco · soundcore Q11i`) and then starved: pace
pinned at 70-73 % on every 5 s line, `ring 0/8192` throughout, 841 ring
starves and **2097 sink underruns** by stop. Choppy Bluetooth audio, again.

- **Probe flaw #1 — it timed the settle, not the link.** Both probes ran
  while the freshly activated eSCO link was still negotiating (16 kHz
  measured ×2.66 nominal, 8 kHz ×7.2 — and the session's settled 73 %
  delivery agreed with *neither*). Patch 27 trusted those numbers.
- **Probe flaw #2 — it kept the last, not the best.** On total probe failure
  the fallback kept the LAST candidate, so 8 kHz — the probe's own WORST
  measurement — won by default and the session starved. The patch's own log
  contradicted its own decision.
- **The decisive coincidence.** The settled delivery (73 %) matched the
  previous report's 48 kHz-over-SCO session (71 %) at a different rate with
  a different resampler owner. Same deficit, different plumbing → the
  deficit follows the **pin**, not the rate: this device's pinned SCO input
  path delivers ~72 % of real time no matter who resamples.

**The fix: the SCO open became a candidate matrix.** Four capture shapes,
each measured properly this time:

1. `16000 Hz pinned` — mSBC native (zero HAL resampling on wideband links);
2. `8000 Hz pinned` — CVSD native;
3. `48000 Hz pinned` — the HAL-resampled pinned record;
4. `48000 Hz UNPINNED` — **the Phase 4 head**: mode + SCO routing alone, no
   device pin, capture through the platform's voice-call chain — exactly the
   shape you remember as "working better".

Every candidate gets a **warm-up drain** (three discarded reads that absorb
the settle backlog) before its timed window, so the measurement reflects the
link's settled cadence. The **first** candidate that sustains real time
(≤ ×1.30 nominal) wins outright; when none passes, the **best-measured** one
is reopened and kept, with the verdict and the escape hatch in the log.
The winner is remembered per process, so the first Bluetooth start of a
session may take a few seconds (link + measurements, budget-capped at 6 s)
and every later start tries the winner first and starts fast.

Two structural guards came with it: `TryOpenRecord`/`CloseRecord` split the
old `OpenRecord`, so a probe failure releases only the record — it can no
longer tear down the SCO routing the next candidate needs or end the
session; and a probe read error now reads as "no audio" (infinite delivery)
instead of patch 27's pass-by-empty-window.

**The pace line now carries the mic's own verdict.** New Core
`MicDeliveryMeter` behind `IMicDeliveryTelemetry`: every pace line gains a
`mic 5874/8000 fps (73%)` part — the link's actual delivered fraction,
measured live, no more deficit math. Desktop sources don't implement the
interface, so their pace lines stay byte-identical.

- **Honest scope.** If even the unpinned Phase 4 candidate under-delivers on
  this link, the next lever is the voice-call capture *source* (the plan's
  standing `VoiceCommunication` experiment) — a Settings toggle, deliberately
  not a default. And if the kept unpinned record ever sounds like the
  *phone's* mic rather than the headset's, say so in the next report — that
  would mean this device routes the voice-chain capture off-SCO, and the
  candidate gets demoted in patch 29.
- **Tests +10 → 289**: the meter's factor arithmetic against an injected
  clock (real time, half rate, window tiling, zero delivery, non-positive
  adds, accumulation, over-delivery), the pace line's mic part present with
  a telemetry source and absent without one. The real `AndroidAudioSource`
  compiles against the shim harness (0 warnings), and one C# iterator
  definite-assignment subtlety (CS0165 across `yield`) was caught by it —
  exactly what that harness is for.

### On-device trial for patch 28

1. Wired headset session, Release, `adb logcat -s echo`: unchanged — no
   `sco probe` lines, pace 98-101 %, underruns 0. The pace line now ends
   with `mic 48000/48000 fps (100%)` on every route.
2. Bluetooth headset (soundcore Q11i), Stop → Start. Expect up to four
   probe lines, e.g.
   `sco probe · 16000 Hz pinned · 2400 frames in ~150 ms · nominal 150 ms · ×1.00 · ok`
   — and then `sco capture · kept …`. Paste every probe line either way:
   the matrix IS the experiment.
3. The verdict lives in the pace lines now: `mic …/… fps (…%)` at 98-100 %
   with `sink underruns` standing still = the Bluetooth session runs at real
   time. If the kept candidate is the unpinned one and the audio picks up
   phone-handling noise, that is the phone mic — tell me and patch 29
   demotes it.
4. Start Bluetooth a second time: the log must open with
   `trying last session's winner first` and reach audio in about the link's
   own setup time, without the full tour.

## Patch 29 — device report round: the cold link settles, the editor explains Q, the README reads in order

This round's report carries two Bluetooth sessions that finally disagree
with each other usefully. **Session one** (13:50, the app's first start):
the matrix measured every candidate at ×4.0+ — 16000 Hz pinned ×4.00,
8000 Hz ×4.08, 48000 Hz pinned ×4.12, and the unpinned Phase-4 shape
×4.12 — and concluded `no candidate sustained real time … audio will gap`.
Then the same session, left running, climbed from `pace 80 % · mic 86 %` to
`pace 100 % · mic 16004/16000 fps` within ten seconds and stayed clean
until Stop. **Session two** (13:54, same headset): `sco probe · 16000 Hz
pinned · ×0.85 · ok` on the first candidate, no tour, and — after one
47 % settling window that still caught the tail of the warm-up — 98–101 %
throughout. Same device, same headset, same code — the only difference was
the link's temperature. The tour had measured the eSCO negotiation, not the
link.

- **The settle re-probe.** On total matrix failure the open no longer
  declares defeat immediately. The best-measured candidate is reopened (as
  before), then the link gets a bounded settle window: up to two pauses of
  1.5 s, one re-measurement of the live record after each — no reopen and
  no new candidates (the tour already proved the record constructible), and
  the delivery meter is not constructed yet, so probe audio cannot pollute
  the pace line. The first re-measurement that sustains real time is kept
  and logged as such — `sco capture · settle re-probe 1/2 · … · ok`, then
  `kept 16000 Hz pinned after settle · delivery ×0.90 — the tour's ×4.00
  was the link still negotiating, not its steady state` — and the winner is
  remembered, so later starts stay fast. Only a best candidate still slow
  after both attempts earns the gap warning, now worded `no candidate
  sustained real time, settled or not`. Worst-case Start cost: about
  +3.6 s, on the total-failure path only — and it replaces the choppy
  first seconds session one actually delivered: continuous audio a moment
  later beats audio now that starves.
- **The winner hint honors its own documentation.** `_lastWorking`'s
  comment has claimed since patch 28 that "a hint that fails its probe is
  cleared and the full matrix runs again" — no code did that. A stale hint
  now hands the tour to the full matrix on failure, exactly as written.
- **Bandwidth, explained.** The Edit-EQ card keeps its Wide→Narrow slider
  and gains the sentence it never had: every band's gain is a bell centered
  on its frequency, Q sets how wide every bell is, wide (Q 1) is the
  blending end an audiogram prescription wants, narrow (Q 4) is the
  surgical end for one spot — and the default Q 2 leaves each bell about
  half its center frequency wide (the engine's own documented claim,
  now visible where the slider is).
- **README, organized.** This file had grown from the top: the title still
  announced patch 15, the apply block pointed at patch 28, and the notes
  ran … 25, 27, 26, 28. The title/intro are now a proper header with a
  contents table, the apply block and the Release build instructions live
  at the top as the only "current" sections, and the notes read strictly
  oldest-first — patch 26 before patch 27, as requested. No historical
  text was lost; patch 15's story is now just the oldest section.
- **Verified the honest way.** The suite stays **289/289** (no Core surface
  changed — the settle logic lives in the Android head, which has no test
  target), and the real `AndroidAudioSource.cs` compiles clean through the
  shim harness against stubbed Android.Media surfaces. A concurrent Stop
  during the settle pause is guarded: the loop bails out instead of
  measuring a released record.

### On-device trial for patch 29

1. Bluetooth headset, Stop → Start after a fresh app launch (the cold
   case): expect the four probe lines, then — if all report slow — one or
   two `settle re-probe` lines and either the `kept … after settle` line
   (and a session running 98–101 % from the first pace line) or the
   `settled or not` warning. Paste either ending; the re-probe lines are
   the experiment.
2. Start Bluetooth a second time in the same app run: `trying last
   session's winner first` and a fast start, unchanged from patch 28.
3. EQ page → Edit a profile: the Bandwidth card now carries the
   explanation under the slider.
4. Nothing else moves: wired sessions, pace lines, underruns, the About
   page — all byte-for-byte patch 28.

## Patch 30 — device report round: the prescription stays under the whistle line, and the band row takes its owner's values

The new report's wired session is the cleanest data the project has had —
95–100 % pace, **zero** underruns, and the howl guard planting notches at
2953–6047 Hz the whole time (with the SCO session still labouring at
~72 %, noted below). That notch list is the whistle's address. The auto
profiles' half-gain prescription boosts the worst-hearing bands hardest,
the worst-hearing bands are exactly the high ones, and so the generated
"Everyday -auto" asks for up to +40 dB in the 3–6 kHz region where a
headset loop howls. The guard keeps up — reactively, one notch at a time.
The round's own measurements already drew the line: at 1500 % master
volume a boost of about 35 % of the scale stays clean while the full
scale howls — call it 14 dB. This patch moves the generated profiles
under that line instead of letting the guard chase them.

- **The prescription respects the EQ boost ceiling at generation time.**
  `RegenerateAutos` now reads the settings' `MaxEqBoostDb` (live, the same
  way the engine clamp already does) and hands it to `Prescription`, so
  the stored "Everyday -auto" / "Party -auto" curves never carry a boost
  the engine would clamp away — what the EQ editor shows is exactly what
  plays. Dips are never touched (a ceiling limits how loud, never how
  corrective), the equalizer's own ±range stays the outer bound, and
  `ApplyActiveToEngine`'s apply-time clamp remains the runtime backstop
  for hand-made profiles.
- **The ceiling's default is finally a limit.** `MaxEqBoostDb` shipped in
  patch 25 defaulting to 40 dB — the equalizer's own ceiling, i.e. no
  ceiling at all, which is precisely why the noises "still followed" the
  generated profiles. The default is now **15 dB**: the measured-clean
  territory at full volume. Installs that never touched the Settings
  slider get it silently (the file only gains the key when the slider
  moves, so a missing key is a never-touched slider — the new default
  reads on the next launch); anyone who set the ceiling deliberately
  keeps their value. Raising it past 15 is now a conscious choice, and
  the Settings card says so: raise only while the headset stays quiet,
  lower volume buys back headroom for higher boosts.
- **The band row takes its owner's values.** The editor's band sliders
  went to `ColumnDefinitions="50,Auto,*,Auto,50"` / `ColumnSpacing="0"` —
  the values hand-tried locally between reports. And the promised answer
  to why the try "did not take effect": it did, but the middle column is
  `*` — the leftover of a total width the card has already fixed — so
  shrinking the label/value columns and closing the gaps only feeds the
  slider a few more pixels of the same row, while the row's outer size
  cannot change at all. Subtle redistribution reads as "no effect". To
  reshape the row for real, reshape the card (the StackPanel's MaxWidth,
  the card Padding) or un-star the slider column. With the values now in
  the patch, a clean `git apply` + rebuild makes the new baseline
  unambiguous — and if the row still does not match afterwards, the build
  itself is stale and worth a separate hunt.
- **Verified.** 291/291 — two new tests (the ceiling caps prescribed
  boosts and never the dips; the autos regenerate under a 14 dB ceiling,
  everyday and party alike) plus the store default updated (missing key
  → 15 dB, hand-written 60 → 40 hard bound unchanged).

### On-device trial for patch 30

1. Apply, `dotnet test` (291), Release build. Settings → Safety limits:
   the EQ boost ceiling slider now opens at 15 dB (was 40) unless you
   moved it yourself.
2. EQ page → Edit "Everyday -auto": the band sliders sit visibly lower
   in the high bands — capped at the ceiling instead of the prescription's
   +28…+38. The sound through the headset should lose the whistle at
   full volume; the howl guard line in logcat should stay quiet (no
   `notch planted` parade at 3–6 kHz).
3. Listen-test wired at 1500 %: quiet means the ceiling works; if you
   want more gain, raise the ceiling 5 dB at a time while it stays clean.
4. The SCO session in this report still ran ~72 % pace with climbing
   sink underruns — the settle re-probe helped the cold case but the
   steady link on this headset still delivers ~11.5k/16k fps. Unchanged
   by this patch; it owns the next device round if it still bites.

## Patch 31 — device report round: the ceiling sliders read out

The patch 30 trial came back as the cleanest wired session yet — 291/291,
98–100 % pace, zero sink underruns end to end, and the guard's business
moved to 141 Hz: planted, released, replanted within seconds each time —
handling noise, not the prescription — while the 3–6 kHz region that
paraded notches in earlier reports got only brief single-frequency visits
(4547 / 6000 / 6047 Hz, each released quickly). The 15 dB default is doing
its job. What the round asked for next is small: Settings → Safety limits
names its numbers only in prose — "The boost ceiling ships at 15 dB" —
while the sliders themselves show no value, so "ceiling at 15" was a
reading of thumb position, not a readout.

- **Every ceiling slider now carries its value next to its label.** The
  EQ boost ceiling shows **+15 dB** at the default — the "+" because the
  ceiling measures boosts above flat, and 0 dB means no band may boost at
  all. The master-volume ceiling shows **600 %** / **1500 %**, and the
  ambient card's Sensitivity shows signed dB: **+6 dB** eager, **-3 dB**
  waiting for genuinely loud rooms, **0 dB** the shipped threshold. The
  readout rides the thumb — one PropertyChanged per slider move, no
  rebinding, the same derived-text pattern as the EQ editor's band
  ValueText.
- **Western digits on every locale.** All three readouts format through
  `CultureInfo.InvariantCulture`: an Arabic-locale device must read
  "1500 %" / "+15 dB", never Arabic-Indic digits — the same contract the
  audiogram labels already hold, now enforced by a test that constructs
  the view model under ar-EG.
- **Readouts only.** No audio-path change, no persisted-file change, no
  new setting: the strings are derived from the values the sliders
  already write, so a downgrade to patch 30 loses nothing but the text.
- **Verified.** 296/296 — five new tests (value+unit for both ceilings,
  live PropertyChanged updates, the signed sensitivity format's +/−/0
  sections, invariant digits under ar-EG). The shared Echo project
  builds clean with the new XAML, and the Android shim harness still
  compiles the real audio module untouched.

### On-device trial for patch 31

1. Apply, `dotnet test` (296), Release build. Settings → Safety limits:
   "EQ boost ceiling" now shows **+15 dB** at the default — drag the
   slider and the number follows the thumb.
2. The master-volume ceiling reads out in percent the same way; with the
   ambient auto-switch on, the Sensitivity slider reads signed dB.
3. Nothing else moves: pace lines, underruns, the guard's notch line —
   all byte-for-byte patch 30. If the wired session stays this quiet,
   the SCO steady link (~11.5k/16k fps from the patch 28/29 rounds) still
   owns the next device round.

## Patch 32 — Phase 5.5: howl auto-duck, the notch bank's belt-and-braces

The patch 31 trial report verified the readouts (296/296, both sessions at
98–101 % pace, zero sink underruns, mic device-side overruns down from 448
to 0) and handed 5.5 its trigger evidence: the guard ran the whole wired
session with **five of six notches** holding, 6000 Hz replanting every few
seconds, and the SCO session reached the same five after its cold-link
settle. The bank sat one howl away from full — exactly the pathological
case the plan's auto-duck item was written for: "howls spread over many
frequencies, six notches exhausted". Six 18 dB cuts cannot buy back loop
gain that is ≥ 1 at a seventh frequency; the gain itself has to move.

- **A −12 dB safety ramp behind the guard.** `HowlAutoDuck` polls once a
  second, off the audio thread (both counters are documented safe to read
  with a one-burst lag). Five crowded ticks — notches ≥ 5 of 6 AND the
  limiter shaving ≥ 0.75 dB; the short-domain chain tops out at ≈ 1.3 dB
  of reduction, so this means the signal is genuinely slamming full scale —
  engage the duck at −3 dB, and while the bank stays crowded it deepens
  3 dB per second to the −12 dB floor. The duck rides a new `GainStage.Duck`
  multiplier (volatile, the same one-burst-stale contract as Gain), so the
  user's volume is untouched state: raising it afterwards restores the duck
  to unity in one write, with no slider desync.
- **Confirmation is slow; recovery is deliberate.** Three seconds of
  sustained crowding before anything moves — a passing truck never ducks
  the volume — and once the crowding clears the duck HOLDS: the plan's
  "let the user raise it again". Any volume control press releases it, and
  if the howl is still alive the duck simply re-engages after its window;
  a stopped engine always releases. The amber Home chip names the duck and
  its undo: "Howl dampened −6 dB — Echo is lowering the volume to break the
  whistle. Raise it back when the sound stays clean."
- **Logcat joins the story.** `howl auto-duck: engaged at -3 dB — notch
  bank crowded (5/6), limiter riding its ceiling`, one line per ramp step,
  `released (volume raised)` / `released (engine stopped)` — the next
  report can attribute a quiet passage to the ramp instead of the notches.
- **Android-only, always on, no state.** The desktop loopback has no
  acoustic loop and no guard, so the desktop head never registers the
  controller and the chip binding stays permanently empty. No settings, no
  persistence: a safety net that owns no preferences cannot be turned off
  by accident.
- **Verified.** 310/310 — fourteen new tests: the duck multiplier on
  GainStage (default unity bit-exact, clamps, scales, mutes, combines into
  one saturating scale) and the controller driven by hand (timer off) with
  a synthetic five-howl bank the guard really plants on: engagement after
  exactly three ticks, the ratchet and its floor, the one-howl negative,
  the no-limiter negative, the hold after the bank clears, both releases,
  and the chip end-to-end through HomeViewModel. The shared UI project and
  the Android shim harness both build clean.

### On-device trial for patch 32

1. Apply, `dotnet test` (310), Release build.
2. Reproduce the crowded bank the way the report did: wired headset,
   1500 %, handle the phone / cup the earpiece until the guard's line
   shows `active notches 5`. Three seconds later the chip should appear
   and the volume should fade — roughly −3 dB per second, stopping at
   −12 dB — while logcat prints the `howl auto-duck` lines.
3. Press 100 % (or any volume control): the chip clears and the gain
   returns to your slider value. If the howl was still alive, expect the
   duck to re-engage after its 3 s window — that is the design, not a bug.
4. Nothing else moves: pace lines, underruns, the guard's notch line, the
   patch 31 readouts — all byte-for-byte patch 31. The SCO steady link
   still owns the next device round if it still bites.

## Patch 33 — the EQ editor learns to copy an ear onto the other

The editor keeps two per-ear curves, and tuning them from scratch meant
typing one ear's nine values again by hand for the other ear. A button now
sits under the ear switch: **"Copy left → right"** (flipping to **"Copy
right → left"** with the switch) carries the viewed ear's nine band gains
onto the other ear in one press, and a confirmation line names what moved.
The direction always reads from the ear you are viewing, so the label is
the contract.

- **It behaves like any other edit.** The copied curve flows through the
  same dirty-check, the same discard prompt on back, and the same
  overwrite-or-copy save flow — nothing new in the persistence path. An
  ear switch or a reload clears the confirmation, so it never describes a
  stale copy.
- **Nothing audible changes at the press.** The pipeline is mono — per
  band, the louder ear's value is what both headphones play — and while
  previewing, the preview plays the viewed ear while the copy writes the
  other one. The point is keeping the two stored curves in sync for the
  prescription and the stereo pipeline planned later, not moving the sound.
- **Auto profiles refuse the button** (hidden with the rest of the editing
  UI): they regenerate from the audiogram and must never be hand-edited.

### On-device trial for patch 33

1. Apply both patches of the round, `dotnet test` (333), Release build.
2. EQ → any user profile: press "Copy left → right", switch to the right
   ear — its values are the left's. The confirmation line appears; switch
   ears and it clears. Copy back the other way the same way.
3. Save (overwrite or copy) and reopen: the copied curve persisted. Back
   out without saving after a copy: the discard prompt appears, the
   original curve survives.
4. An auto profile shows no copy button at all.
5. Nothing else moves: pace lines, underruns, the guard's notch line, the
   auto-duck lines, the patch 31 readouts — all byte-for-byte patch 32.

## Patch 34 — the hearing test's core: measure the audiogram instead of typing it

The app's missing leg was always the measurement: it consumes dB HL
audiograms (per ear), prescribes half-gain from them, regenerates the
Everyday/Party autos on every store write, caps the boosts at the whistle
line — but the thresholds themselves had to be typed by hand from some
outside clinic. This patch builds the measurement machinery. The page is
deliberately NOT in it: the session view model is complete and unit-tested
against a fake player, and patch 35 wires the navigation item, the page
and the real Android tone player.

- **The hunt, one frequency at a time.** `ThresholdSearch` is a simplified
  Hughson–Westlake ascending procedure on the audiogram's own −10…120 dB
  scale: start at 30 dB; a miss climbs 5 dB; the first heard brackets ten
  below; the ascent then confirms two heard responses out of three
  presentations at a level. Deterministic end to end — the tests script
  whole hunts response-by-response, including the exact six-presentation
  normal-hearing trace that lands at 5 dB.
- **Two honest endings.** A wandering hunt is aborted at 24 presentations
  as an *estimate* at the level it reached; nothing heard even at the
  ceiling records 120 dB as *maxed out*. Both flags ride the result into
  the summary ("1 needs a second look") — the audiogram still takes the
  number, clearly labelled.
- **The stimulus contract.** `ITonePlayer` plays one warbled tone at a
  time on the audiometric scale and raises Ended once per play (or
  immediately when aborted). The level→amplitude mapping is deliberately
  the implementation's business: no two earphones produce the same SPL at
  the same digital level, so these thresholds are device-relative — their
  *shape* is what the half-gain prescription consumes, and any uniform
  offset lands on the volume knob. The session VM marshals the player's
  (possibly audio-thread) events through the UI context captured at
  construction, the same pattern AmbientAutoSwitchService established.
- **The save is a merge, not an overwrite.** Only the frequencies this
  session actually measured are written, per ear, so hand-corrected rows
  and skipped frequencies keep their values; the store's Changed event
  then regenerates the autos exactly as an audiogram-page edit always has
  (verified end-to-end in the tests: a full 5 dB sweep produces the 3 dB
  half-gain Everyday auto, boost ceiling applied).
- **Verified.** 333/333 — seventeen new tests: eight on the hunt (the
  bracket, the 2-of-3 confirm, the 1-of-3 climb, the floor, the ceiling,
  the cap-as-estimate, the done-no-op, a scripted fuzz asserting every
  level stays on the −10…120 / 5 dB grid) and nine on the session (the
  30 dB first tone, the lock until Ended, the trace, the interstitial,
  the flagged right ear, skips, the merge, the autos end-to-end, and the
  readouts' Western digits under an ar-EG locale).

### On-device trial for patch 34

Nothing on the device exercises this patch yet — the VM ships complete
but pageless, exactly so patch 35 lands as pure UI + Android AudioTrack
work. The trial for this round is therefore patch 33's checklist above,
plus one build-level check: `dotnet test` prints **333** (the seventeen
new hearing-test tests run on the fake player everywhere, phone included).

## Patch 35 — the hearing test lands on the device: page, button, voice

Patch 34's session VM was complete and pageless by design; this patch gives
it its body and its voice. The audiogram page — the natural home, agreed in
the round's discussion — grows a **"Measure your own audiogram"** card right
under the threshold chart (hidden wherever no tone player exists, i.e. the
desktop head), and the button opens the guided session as a full page, the
same way the EQ page opens its editor. The session renders the VM's four
phases as cards — intro, the per-tone hunt, the between-ears interstitial,
the summary — and walks back home through the navigation journal: Done and
Discard both GoBack to the audiogram page that pushed them, and every
re-entry resets the session first, so a stale summary can never greet you.

- **The page renders, the VM decides.** Phase switching rides four computed
  booleans (ShowIntro/ShowTesting/ShowBetweenEars/ShowSummary) and the
  save state rides HasSaved — the XAML binds bools only, and the answer
  buttons are hidden while a tone is in flight (the VM locks them anyway).
  The level readout, frequency label, ear label and "n of 7" progress are
  the VM's own strings, Western digits everywhere as before.
- **The audiogram page refreshes itself.** A session save flows through the
  store's Changed event: the table reloads the measured thresholds the
  moment you walk back, and the auto EQ profiles regenerate through the
  same event as every hand edit always has. This VM's own stepper writes
  suppress that reload (it already knows the values it wrote), so a tap
  never rebuilds the row under the finger — asserted by test.
- **AndroidTonePlayer: the session's voice.** One private AudioTrack in
  static mode beside the pipeline sink, stereo so the right-ear flag puts
  the tone in the right channel only. The stimulus warbles (±4 % around the
  carrier, 2 Hz) and fades over 15 ms raised cosines — no bare sine to
  "carry", no click to cue by. Levels render 10^((level−120)/20): 120 dB HL
  at full scale, every 5 dB step the same amplitude factor — device-relative
  by design, the shape is what the prescription consumes. PCM **float**,
  deliberately: at 16 bits the bottom of the audiometric range quantizes to
  digital silence (the −90 dB floor lands exactly at the 30 dB start level)
  and every normal-hearing threshold would bias upward. The end is
  wall-clock (duration + a 150 ms tail); Abort pauses and cancels; exactly
  one Ended fires per Play, failures included — a refused track unlocks the
  session instead of stranding it presenting.
- **One registration, two shapes.** The Android head registers the player
  and the session VM together; the desktop head registers neither, the
  container falls back to the optional parameter's default null, and the
  measure card hides itself. Both shapes are proven in the composition-root
  tests — resolve-with-player (CanMeasure true), resolve-without (card
  hidden), and the full measure → discard round trip through the journal.
- **Verified.** 340/340 — seven new tests: the composition pair plus the
  round trip, and on the audiogram VM the hidden card without a player, the
  open-and-discard walk back, the stale-session reset on re-entry, the
  external-save refresh, and the no-rebuild guard on own edits. The shared
  UI project builds clean with the new page; the Android shim gate compiles
  the real module + source + tone player against the stubbed surface.

### On-device trial for patch 35

1. Apply, `dotnet test` (340), Release build.
2. Stop the listening loop on Home. Drawer → Audiogram: the measure card
   sits under the chart. Quiet room, both earphones in, media volume to a
   comfortable middle — set once, then leave it.
3. Tap **Measure your own audiogram** → intro card → Start: the left ear
   walks seven frequencies. Each tone plays ~1.5 s and the I heard it /
   Not heard buttons unlock when it ends; Skip parks a frequency untouched.
4. The interstitial hands over to the right ear; the summary then offers
   Save or Discard. Save returns you to the audiogram page with the
   measured thresholds in the table, a fresh Saved line, and the autos
   regenerated — EQ shows the new curve ("follows the audiogram").
5. Discard path: measure, answer a few, Discard — the audiogram keeps its
   previous values and the next Measure starts clean from the intro.
6. `adb logcat -s echo` shows one `tone track ready` line per presentation;
   engine pace/underrun lines behave exactly as patch 32 when the loop
   runs. Watch item: run the loop DURING a session once and judge the
   masking yourself — the tones mix with the loop output at the system
   level; if it pollutes the hunt, the next patch can quiet the engine
   while a session is live.
