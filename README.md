# echo-patch15-phase5-1-burst-profile-and-release-aot.patch

Patches 12 and 13 each removed real per-Write work — and your new logcat
shows the pace moved from 74 % to 78 %. Four percent. When two structural
fixes buy four points, the deficit was never in the audio path's *work*; it
is in the *runtime executing that work*. This patch stops guessing about
that: it instruments the loop so the next logcat attributes the deficit
exactly, and it makes Release builds compile the whole DSP chain to native
code — which is the fix.

## What your logcat proved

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

## Why patches 12–13 could not fix this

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

## What the patch does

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

## What you should see and hear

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

## Apply (repo root, next to the patch file)

```bash
git apply --check echo-patch22-phase5-2-allocation-test-thread-scoped.patch   # silent when OK
git apply echo-patch22-phase5-2-allocation-test-thread-scoped.patch
dotnet test          # expect 219 passed locally too
git add -A
git commit -m "phase 5.2: the zero-allocation test counts only its own thread — parallel suites stop counting each other's garbage"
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

## What to capture next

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

## On-device trial for 5.2 (after apply)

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
