# Echo — patch notes

This README doubles as the delivery log. Every patch gets a section here,
**oldest first**, so the notes read in the order the work actually happened —
patch 26 now sits before patch 27, and the newest patch is at the bottom.
Apply every patch of the latest round, in order (this round ships
patch 40 alone — the volume doubles to 3000 % on three 1000 % stages;
patch 39 went in on your side as `916d2e3`, and the rescue block below is
history from the patch-36 round, already committed as `74a33d6`).

| Patch | One line |
| --- | --- |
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
| 36 | the audiogram becomes a library — several graphs, one Main, a comparison overlay, and the tone player's on-device fix |
| 37 | the tone player's write mode becomes Android.Media.WriteMode — verified against the real Mono.Android, which now also backs the sandbox gate |
| 38 | the signal chain takes orders — limiter, compression, howl guard and auto-duck each get a Settings switch; the ear-of-bars becomes the launcher icon and the splash |
| 39 | the EQ editor listens with both ears — a link checkbox mirrors every band edit onto the far ear, and the copy button steps aside while the link holds |
| 40 | the volume doubles — three stages of 1000 % each, 3000 % = 30.0× end to end; the era-2 ceiling parked at the old top follows up |

## Rescue commit first (patch 36's new files were never committed — again)

Same trap as the patch-35 round, six files wide this time: `git commit`
without `git add` records only files git already tracks, so every NEW file
patch 36 brought — the profile model, the editor VM, the editor page pair,
and the two test files — stayed untracked in your working tree. Your machine
compiled them happily (they were on disk, which is why your build log lists
them); a fresh clone cannot even build Echo.Core (`CS0246: AudiogramProfile
could not be found`). 

---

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

---

## Patch 36 — the audiogram becomes a library: several graphs, one Main

This patch has two jobs: it fixes the on-device compile error your report
captured, and it reshapes the audiogram into what you actually asked for — a
library of graphs like the EQ profile list, where a new measurement joins the
old ones instead of overwriting them, and "Recalibrate from audiogram" reads
exactly the graph you picked as the Main one.

### What your terminal report showed

The Release build died with `AndroidTonePlayer.cs(96,39): error CS1503:
cannot convert from 'float[]' to 'byte[]'`. Two causes, both mine:

- **The write overload.** Mono.Android's `AudioTrack.Write` gives the
  three-argument form to `byte[]` and `short[]` only; the `float[]` path takes
  the four-argument `Write(..., WriteMode.Blocking)`. The sandbox shim had
  invented a three-argument float overload, so the compile gate waved the call
  through and the phone build refused it. Both sides are fixed now: the player
  calls the real overload, and the shim mirrors the real binding (wrong calls
  fail in the gate again, not on your machine).
- **The missing files.** Patch 35's three NEW files were never committed —
  `git commit` without `git add` records only tracked files, so the tone
  player and the session page sat untracked in your working tree. The build
  compiled them (they were on disk), the CS1503 then killed the whole
  Echo.Android compile, no APK left the machine, and the app you opened was
  the old build — hence no measure card on the audiogram page. The rescue
  block at the top of this README commits them once; patch 36 then applies on
  top as ordinary modifications.

### The library

- **`AudiogramProfile`** — a graph with identity: name, rows, created/edited
  timestamps, and the `IsActive` flag the UI renders as **Main**. Exactly one
  profile carries it (store-enforced on every save).
- **`IAudiogramStore` grows the library** while keeping its old face: `Load()`
  and `Save()` still mean "the Main graph's rows", so the prescription,
  `EqProfileService`'s auto regeneration, and the recalibrate button needed no
  changes at all — they simply follow whichever graph is Main. The new members
  (`LoadAll`, `SaveProfile`, `Activate`, `Delete`) are default-implemented as
  inert so every existing test fake compiles untouched.
- **`JsonAudiogramStore` now stores `audiograms.json`** (one file, all
  profiles). On first read it imports the old `patient.json` as a profile
  named **Main** and leaves that file on disk untouched — nothing is deleted,
  and a pre-36 app version would still find its data. The Patch 14 robustness
  rules carry over per profile: missing/corrupt file falls back to the seed
  graph, bad rows are re-seeded row-wise, and a library that somehow lost its
  Main flag gets the most recently edited profile promoted.
- **Deleting the Main graph promotes the most recently edited remaining one** —
  the prescription always has a real graph to read. The list refuses to delete
  the last remaining graph outright.

### The pages

- **The audiogram page is the list.** Heading, (+) button, one card per graph
  — name, Main chip, "saved 17 Dec, 14:05 · n of 9 bands measured" — with the
  EQ list's interaction rules: tap to edit, per-row overflow menu (edit /
  duplicate / delete), an inline delete confirmation, and a visible
  **Set as Main** button. The measure card now leads the page.
- **The editor page is the old single-graph page**, one profile at a time:
  name box, chart, the 9-row stepper table. Every accepted edit persists
  immediately, exactly as before; edits never touch the Main flag.
- **The comparison overlay.** Editing a graph that is not Main draws the Main
  graph as thin dashed gray curves with a small dashed "main" legend entry and
  a one-line note naming it — the two graphs you wanted to compare, on one
  chart. Editing the Main graph shows no overlay (nothing to compare against).
- **The hearing test saves as a new profile.** The session's measured rows
  merge over the *current Main graph's* rows (skipped frequencies keep the
  previous graph's values, per ear), the result lands as a profile named
  "Measured 17 Dec, 14:05", and it takes the Main spot — the previous graph
  survives byte-for-byte for comparison, and the autos regenerate from the new
  Main through the Changed event as always.
- **"Recalibrate from audiogram"** now names its input: it reads the Main
  audiogram (the store's `Load()` — unchanged code, clearer words on the EQ
  page and in its explainer flyout).

### AndroidTonePlayer, fixed

`Write(pcm, 0, pcm.Length, AudioTrack.WriteMode.Blocking)` — same PCM float
static-track design (warble, 15 ms fades, wall-clock end, one Ended per Play),
now with a signature the binding actually has. The class also implements
`IDisposable` so CA1001's complaint about the in-flight `CancellationTokenSource`
has an honest answer instead of a new warning in your build output.

### Verified

- **365/365** — twenty-five new tests: the store library (seed, single-Main
  invariant, activate, delete-with-promotion, legacy import, corrupt-file and
  lost-Main-flag repair), the editor VM (persist-on-tap, clamps, hidden-band
  edits, the no-rebuild guard, the comparison overlay, rename, the
  deleted-profile walk-back), the list VM (seed profile, create, activate,
  duplicate, the last-graph delete guard, the measure card and its session
  round trip), and two hearing-test save tests asserting the new-profile
  handover and that a no-measurement save changes nothing.
- The shared UI project compiles with the new page and template; the Android
  shim gate compiles the real tone player against the corrected surface.

## Patch 37 — the binding, verified: Android.Media.WriteMode and a gate that cannot invent it

### What your terminal report showed

The Release build died on a single line:
`AndroidTonePlayer.cs(122,70): error CS0117: 'AudioTrack' does not contain a
definition for 'WriteMode'`. Everything else was green — Echo.Core clean, the
Avalonia app clean, **365/365 tests** — so patch 36's fixes were right; one
binding name was not.

### Why the name was wrong

Java's `AudioTrack` nests a `WriteMode` annotation; the Mono.Android binding
flattens nested `@IntDef` annotations into top-level enums, and this one
became `Android.Media.WriteMode`. There is no `AudioTrack.WriteMode` — and no
`AudioTrackWriteMode` alias either — so the qualifying prefix patch 36 wrote
was itself the bug. No guessing this time: the fix was checked against the
binding itself, Microsoft.Android.Ref.36's Mono.Android reference assembly,
member by member — the `Write` overloads (the float path really is the
four-argument form), `SetTransferMode(AudioTrackMode)`, and every enum value
the player touches (`PcmFloat`, `Stereo`, `Media`, `Music`, `Blocking`,
`Static`) all verified present, with `WriteMode` a top-level type. The player
now calls `Write(pcm, 0, pcm.Length, WriteMode.Blocking)`.

### The gate now uses the real binding

The sandbox compile gate had hand-written stubs for the Android.Media
surface — and the stub is where both device errors were born: patch 35's
invented three-argument float `Write`, and the invented nested `WriteMode`.
The gate now compiles the real Android source files against the REAL
Mono.Android reference assembly (vendored into the gate), so an invented
binding name fails in the sandbox instead of on your phone. The exact check
that waved this bug through is the check that now kills it.

### The six files your clone is missing

The `git commit`-without-`git add` trap that ate patch 35's files ate patch
36's too: `AudiogramProfile.cs`, `AudiogramEditorViewModel.cs`,
`AudiogramEditorPage.axaml(.cs)`, `AudiogramEditorViewModelTests.cs` and
`AudiogramLibraryTests.cs` sit in your working tree but in no commit — your
build compiled them from disk, while any fresh clone breaks with CS0246
before it ever reaches the tone player. The rescue block at the top commits
them once; patch 37 itself then applies as ordinary modifications.

### Verified

- **365/365** — the same count your device run produced, which doubles as
  proof the missing files recovered here byte-for-byte from the original
  patch 36 (same compile list, and the same AVLN5001 warning at
  AudiogramEditorPage line 61 in the same spot your log shows).
- The shared UI project builds with the recovered editor page.
- The gate compiles the real tone player, capture source and audio module
  against the real Mono.Android: **0 errors**.

## Patch 38 — the chain takes orders, and the ear of bars becomes the face

Two requests in one round: make the 1500 % loudness honest, and give the app
its own face.

### Why the 1500 % felt rationed

Nothing was broken — four processors between the microphone and the headset
each shave gain by design, and at full master volume their combined bite is
exactly what you heard:

- **Per-band compression (5.2's WDRC)** — 2:1 above −30 dBFS: loud input
  gives loudness back before the master boost ever sees it.
- **The howl guard's notches (5.1)** — up to six −18 dB cuts at ringing
  frequencies; your logs caught 94 Hz and 3188 Hz planted.
- **The howl auto-duck (5.5)** — when five of six notches hold while the
  limiter rides its ceiling, the master volume itself ramps down 3 dB a
  second to a −12 dB floor and HOLDS there until a volume press. If the
  volume ever seemed to "waste" the 1500 %, this was the likeliest hand —
  it reads as mysterious gain loss because nothing on screen names it
  unless you notice the Home chip.
- **The peak limiter (4.4)** — holds peaks at −0.9 dBFS; sustained loud
  passages sit against that ceiling at 1500 %.

Every one now has a switch. Settings grew a **Signal chain** card (the
compression card's successor) with four toggles — peak limiter, per-band
compression, howl guard notches, howl auto-duck — each shipping ON (the
sound you know), each flipping its live stage the moment it moves (no Stop
needed, the same contract the compression toggle has had since 5.4), each
persisted to `viewoptions.json` for the next launch. Turn all four off and
the chain is plain EQ × volume. The card says so too, and says what you
give up: the limiter is the last guard between a boosted signal and hard
clipping, and with the guard off a live speaker-into-mic whistle has
nothing to stop it. Heads without a stage hide their row — the desktop
head has no howl guard and no auto-duck (headphones do not howl).

Implementation notes, in the repo's usual style: the guard's disable clears
the notch bank on the AUDIO thread's first disabled burst (no cross-thread
state juggling; the diagnostics read zero immediately); the limiter bypass
is bit-exact and resets its envelope the same way; the auto-duck's off
position releases any held duck on its next poll and clears the Home chip
with the usual log line (`howl auto-duck: released (howl auto-duck
disabled)`). The three new settings keys default to true from the same
`?? true` pattern `CompressionEnabled` established, so a pre-38 file loads
with every switch on. Startup restore joins the 5.4 leftovers in
App.axaml.cs via GetService — the desktop head legitimately lacks two of
the three singletons.

### The ear of bars

The icon is no longer the Avalonia template's blue glyph. The new mark is
candidate A's concept, taken at its word: **the ear IS the equalizer** —
no drawn ear at all. Fifty-four vertical rounded-cap bars walk the helix
hook (up the left side, over the apex, down the right, curling under into
a fat lobe), a smaller chain draws the concha curl inside, two bars trail
off to the left as the incoming sound, and the canal stays open at the
lower-left — the negative space carries the reading. Palette unchanged
from the candidate you picked: warm tan ground `#EEC29C`, deep teal bars.

Where it lands:

- **Launcher**: a real adaptive icon — `mipmap-anydpi-v26/icon.xml`
  composes the tan ground (`@color/icon_background`) with a vector
  foreground (`drawable/icon_foreground.xml`, the bars as round-cap stroke
  paths), so whatever mask your launcher picks crops colour, never motif.
  Density PNGs (mdpi…xxxhdpi) remain only for the pre-26 fallback, and the
  manifest plus MainActivity point at `@mipmap/icon`.
- **Splash (your device, API < 31)**: `drawable/splash_screen.xml` centres
  the rounded tile (`drawable/splash_logo.png`) on the warm tan — the tile
  ground and the splash ground are the SAME colour, so the bars float.
  Night gets the dark-teal tile on charcoal (`drawable-night/`,
  `values-night`).
- **Splash (API 31+)**: `values-v31` now points at
  `drawable[-night]-v31/splash_icon.xml` — the same bars as a static
  vector. Android 12 animates the splash icon in by itself; the template's
  Avalonia-logo animated vector is retired rather than hand-rolled, one
  malformed target away from crashing the launch theme.
- **Desktop/shared**: `src/Echo/Assets/Icon.png` and the multi-size
  `avalonia-logo.ico` wear the new tile. The root `Echo.Android/Icon.png`
  and its csproj include are gone.

`git add -A` before committing — this patch adds twenty-plus new files
(two PNG tiles, five mipmap PNGs, four vector XMLs, the adaptive icon) and
deletes three (the root icon, the two animated vectors); the
commit-without-add trap has bitten this repo twice already.

### Verified

- **375/375** — ten new tests: the guard's off position (plants nothing,
  passes bit-exactly; a disable empties a running bank), the limiter's
  bypass (full-scale input survives untouched), the duck's off position
  (never engages; a held duck releases on the next poll with the log line
  and the chip clear), the store's defaults and round-trip, and the
  Settings card wiring (flip persists + reaches the live stage; the ctor
  mirrors without touching stages; stage-less heads hide the rows but keep
  persisting).
- The gate compiles the real Android sources against the real Mono.Android
  with **0 errors** — and the gate's own Info-only `Log` fake is retired:
  it shadowed the real binding and cost the gate the sources' `Log.Warn`
  calls (patch 38's field logging tripped over it first; now every log
  call binds to the real `Android.Util.Log`).
- All nine touched resource XMLs parse clean, the three vectors carry the
  same 54 bars inside the API 31 splash safe zone, and the eight bitmaps
  are at their expected sizes. aapt2 on your build machine has the final
  word — the resource errors, if any, will name the file.

---

## Patch 39 — the EQ editor listens with both ears: linked band edits, one checkbox

The follow-up to the copy button's round: copy-then-edit is two presses per
curve when you actually want the two ears to move together. The row that
holds the copy button grows a **"Link both ears"** checkbox, and while it is
checked every band edit — slider drag or the − / + steppers — writes the
same band on BOTH ears' arrays at once: change 250 Hz on the left ear and
the right ear's 250 Hz takes that very value the moment you move it. No
copy presses, ever, while the link is on.

The copy button steps aside while the link holds — disabled, because with
every edit already landing on both ears there is nothing left to copy (your
request a, and then some: the one button serves both directions, so
"copy right → left" and "copy left → right" are both out while linked).
Uncheck the box and the button returns. The recipe for starting linked
editing from a curve you already tuned: press copy first, then check the
box — the link itself moves nothing when it turns on, so enabling it never
rearranges the curves behind your back; it only speaks through your next
edit.

House rules, same as ever: linking is a per-session aid, not a stored
preference — every Load starts unlinked; a linked edit feeds the
dirty-check, discard prompt and overwrite-or-copy save flow like any hand
edit; and the live preview needs no second write, since both arrays agree
and an ear switch re-applies whichever curve it shows. One toolkit finding
worth recording: `RelayCommand.Execute` in CommunityToolkit.Mvvm 8.4.2 does
not consult `CanExecute` — the gate works because the UI polls it, so the
command body repeats the guard, the same shape the read-only refusal has
always had. No new files this round: three tracked sources and this README
move in the patch, so the commit-without-add trap has nothing to bite.

### Verified

- **383/375+8** — the eight new tests: the link starts off and resets on
  reload; a linked edit lands on both ears while the neighbouring bands
  keep theirs (left → right AND right → left); the − / + steppers obey the
  link too; the copy button's CanExecute flips with the checkbox and back;
  a copy press while linked is refused by the body guard; the unlinked
  path still edits one ear alone; and a linked edit reaches the live
  preview the moment the slider moves.
- The Avalonia build is clean — the lone AVLN5001 watermark warning is the
  patch-36-era one, unchanged — and the sandbox shim gate compiles the
  real Android sources against the real Mono.Android with 0 errors.

---

## Patch 40 — the volume doubles: three stages of 1000 %, 3000 % end to end

The ask: volume up to 3000 %, each slider 1000 %. The three-stage volume
took both halves at once: each stage's span went 500 % → 1000 % (the
sliders now cover 0–1000, 1000–2000, 2000–3000), and the second stage's
top end became its own const (`Stage2TopPercent`) so the three ranges are
named values instead of literals.

The engine followed, because it had to: `GainStage.MaxGain` was the
hard-coded 15.0× bound the slider doc always claimed to match, and leaving
it behind would have made a 3000 % request silently clamp back to 15× at
the audio thread. It is 30.0× now (+29.5 dB) — and the claim became a test
(`The_hard_bound_matches_the_three_stage_slider` pins
`MaxVolumePercent / 100f == GainStage.MaxGain`, so neither side can move
alone again). Riding 30× stays safe the way riding 15× was: the soft
limiter sits AFTER the gain stage and sees the boosted signal, so full-scale
input lands on its −0.9 dBFS ceiling, never on a wrap; and the `Process`
saturate-don't-wrap clamp is the last line regardless.

The Settings ceiling grew with the range and ships at the full 3000 %, which
raised the real question: your `viewoptions.json` already stores
`MaxVolumePercent: 1500` — the era's shipped top, indistinguishable from a
deliberate choice. The store's DTO version went 2 → 3 with a one-step
migration on load: a pre-3 file parked at exactly 1500 was riding the old
full range, so it follows the new one (3000); a ceiling BELOW 1500 was a
deliberate lowering and is respected as-is; a Version-3 file — this build
stamps the new era on its first write — keeps a later 1500 untouched, so
lowering the ceiling back after the upgrade persists. The defensive
re-clamps widened to match: ceiling 100–3000 %, last volume 0–3000 %, and a
hand-edited file still cannot widen anything.

One build fix worth recording: the stage sliders' hardcoded 500/1000 bounds
became `x:Static` bindings into the VM consts — and Avalonia refused
(AVLN3000: `RangeBase.Minimum/Maximum` are Double, and the XAML compiler
will not coerce a static Int32 reference the way it coerces a literal).
The VM now carries double mirrors (`Stage1SliderMax`…`VolumeCeilingSliderMax`)
derived from the int consts, so the views read the single source of truth
and the drift bug class is closed for good. Home's caption, the Settings
cards (safety limits, signal chain, auto-duck) and the About page now all
say 3000 %; the − / + steppers still walk the same 10 % tick grid.

### Verified

- **388/383+5** — five new tests: the hard bound matches the three-stage
  slider; an era-2 ceiling at exactly 1500 rides up to 3000 while its last
  volume stays a value, not a landmark; an era-2 ceiling below the old top
  (a deliberate 800) stays put; an era-3 file keeps a deliberate 1500 with
  no re-migration; and the migrated file re-stamps itself as Version 3 on
  the next write. The stage-reveal, proxy-sync, gain-reach and
  ceiling-clamp tests were rewritten for the 1000 % spans, and every test
  fake's default ceiling now mirrors the shipped 3000.
- The Avalonia build is clean (0 errors; the warnings are the pre-existing
  CA1710/CA1711/CA1512 analyzer set and the patch-36-era AVLN5001
  watermark), and the sandbox shim gate compiles the real Android sources
  against the real Mono.Android with 0 errors.
