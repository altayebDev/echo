# echo-patch14-phase5-1-patient-prescription.patch

The prescription now reads the patient audiogram alone — and the patient's
numbers finally explain the whistle. The Normal-hearing page, its 24-hour
editing window, and the whole `patient − normal` subtraction are gone: dB HL
already has normal hearing built into its zero point, so a second reference
audiogram could only repeat what the patient's own thresholds already say.

## What your audiogram explained

The howl guard planted its notches at **5953 Hz, 6047 Hz and 516 Hz**. Put
them next to the audiogram you entered:

- **5953/6047 Hz sit in the 6 kHz band — 70/75 dB loss, the worst measured
  band besides 8 kHz.** Half-gain prescribes +37.5 dB there (+38 after
  rounding), the largest electronic gain in the whole chain. A Larsen loop
  grows wherever *electronic gain × acoustic coupling* crosses 1, and the
  tiny earphone drivers couple to the mic best exactly in that 4–8 kHz
  region. The whistle lived where the prescription is loudest — the
  audiometry wasn't just context, it was the map of the howl.
- **516 Hz sits in the 500 Hz band (55 dB loss → +28 dB)**, the next-strongest
  low band. Same mechanism, weaker loop.

So the surviving howl after patch 13 is *expected*: the pump fix made the
loop healthy, and what you still hear is the prescription pushing its maximum
gain into the acoustic loop's resonance bands. The guard is the counter-measure
that works — it was classifying a chopped, 74 %-duty signal before; on a
100 %-pace pipeline it gets a clean signal to notch.

Your two `0` entries also exposed a real bug. 125 Hz and 3 kHz were never
measured, so you left them at 0 — but the old math read a stored 0 as
"measured, perfectly normal hearing": **zero gain at 3 kHz**, a −18 dB hole
between +18 (2k) and +25 (4k), right through the speech-intelligibility
region, and zero at 125 next to +33 at 250. The patch reads 0 as "never
measured" and fills the row from its measured neighbours instead.

## Why the Normal-hearing page retires

You said it yourself: normal hearing is a *range*, −10 to 25 dB HL, around
one line — audiometric zero, 0 dB HL. Every dB HL measurement is referenced
to that line by definition. The old formula computed `loss = patient − normal`
with the Normal curve left at its 0 dB HL seed — i.e. it subtracted zero,
every time, for every user. A reference curve the app never lets move can't
add information; it only added a page, a Settings card, a read-only lock, a
24-hour editing window and their tests. Removing it changes no number for any
user whose Normal page was untouched — which is all of them.

## What the patch does

1. **`Prescription` — one input.** `Everyday(patient)` / `Party(patient)`:
   gain = half of the measured threshold (the half-gain rule stays —
   recruitment means loud sounds already reach a damaged ear nearly normally).
   The doc comment now states the reference-line reasoning.
2. **`Prescription` — 0 dB HL rows count as "never measured".** Filled per ear
   by linear interpolation between the nearest measured neighbours on the band
   grid; an edge band holds its nearest measured threshold; an audiogram with
   nothing measured stays all-zero (a fresh install still prescribes silence).
   Interpolation runs per ear, before the worst-ear maximum.
3. **`Audiogram` / `IAudiogramStore` / `JsonAudiogramStore` — one curve.**
   The `Kind` discriminator is gone; the store reads/writes `patient.json`
   (same file name as before — your measurements survive untouched). A
   leftover `normal.json` from an older build is simply never read again.
4. **`EqProfileService` — startup always regenerates the autos.** The stored
   "Everyday -auto"/"Party -auto" are derived data; the first start of this
   build recomputes them under the new rule (identity and active state
   preserved), so the 125 Hz / 3 kHz fix reaches your EQ without a manual
   Regenerate.
5. **UI removals.** Audiogram page: the "Normal hearing" menu item, the
   locked-editing banner, the gate flyout and the grey dashed reference curve
   (legend now "X = left ear · O = right ear · dB HL"). Settings: the
   "Normal-hearing audiogram" card. `IEditingWindow` +
   `JsonEditingWindowStore` are deleted.
6. **Tests: 188/188 green** (193 before: 11 normal-hearing tests removed, 6
   added — interpolation, edge-hold, the sparse-gap + clamp case, startup
   refresh, and **your actual audiogram pinned as a regression case**).

## Your audiogram's Everyday curve (worst ear)

| Band | 125 | 250 | 500 | 1k | 2k | 3k | 4k | 6k | 8k |
|---|---|---|---|---|---|---|---|---|---|
| before patch 14 | 0 | +33 | +28 | +23 | +18 | **0** | +25 | +38 | +40 |
| after patch 14 | **+33** | +33 | +28 | +23 | +18 | **+22** | +25 | +38 | +40 |

The 6 kHz +38 and 8 kHz +40 are unchanged — and they are where the guard will
keep working. Note what +40 at 8 kHz means physically: 85 dB of loss cannot
honestly be met by a phone+earphone rig, and the ceiling is part of the
howl defence. If a low-frequency howl shows up now that 125 Hz carries +33,
the next lever is a feedback-aware per-band cap — say the word and it becomes
patch 15.

## Apply (repo root, next to the patch file)

```bash
git apply --check echo-patch14-phase5-1-patient-prescription.patch   # silent when OK
git apply echo-patch14-phase5-1-patient-prescription.patch
dotnet test          # expect 188 passed locally too
git add -A
git commit -m "phase 5.1: prescribe from the patient audiogram — the normal-hearing page retires"
git push
```

## What to capture next

One `adb logcat -s echo` wired session, raise gain into the howl. This run
settles **two** patches at once, because patch 13's verdict log is still
missing — the logcat.txt currently in the repo is the patch-12 session
(pace 73 %, overruns 602; there is no `playback started` line in it):

- `playback started · N frames (60 ms) pre-queued` + `pipeline pace: 48000
  frames/s (100%)` on every 5 s line + `headset stopped · underruns: 0`
  (or a handful) → patch 13 verified; anything you still hear is pure
  acoustics at the high-gain bands, and `notch planted @ …` shows exactly
  which ones the guard is fighting.
- `pace` still below 100 % → the pump is still the story; send the log.
