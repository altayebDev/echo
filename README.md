# echo-patch13-phase5-1-audio-path-silence.patch

Fixes the starvation that survived patch 12 — the same "static, noisy whistle
repeating every ~0.5–1 s". Your new logcat caught the culprit red-handed: the
fix in patch 12 was correct, but the **diagnostics added alongside it throttled
the audio path**.

## What your logcat proved

From `logcat.txt` (one wired session, 22.9 s, all stop metrics present):

- **The process loop ran at ~74 % of realtime** — `pipeline stopped · frames
  816000` over 22.886 s = 35 641 frames/s against the 48 000 the device
  consumes. Playback needed ~1 098 500 frames; the pipeline delivered 816 000.
  The missing **282 500 frames (5.9 s of silence, 25.7 % of the session)** are
  exactly the dropouts you heard.
- **`ring overruns 602`** — capture kept producing at 48 000 f/s (mic is on its
  own clock) while the loop consumed only 74 % of that, so the ring filled and
  the newest mic frames were dropped: 602 events ≈ 283 000 lost frames. That
  matches the playback deficit to within 1 % — the mic signal was being
  deleted, which is the "static" texture, and the surviving chunks replayed
  with gaps, which is the "echo" that repeats the last whistle.
- **`ring starves 0`** — the process loop never once found the ring empty. It
  was never waiting for data; it was paying per-Write overhead.
- **The headroom controller swallowed the loop.** The pipeline logged exactly
  ONE `sink underrun detected` line (t≈0.5 s) for 525 sink underruns, and only
  one pace line — at Stop. Both lines live in the *main* loop; the 525
  `underrun delta` lines come from inside the sink. That means from t≈1 s to
  the end of the session, the entire loop ran inside the controller's unbounded
  top-up `while` — the headroom mechanism itself became the bottleneck.
- **The throttle itself: per-Write telemetry.** Every `Write` polled
  `AudioTrack.UnderrunCount` (a server-side query) and logged a logcat line
  whenever the count moved. On this device that costs ~4 ms per call; 480
  frames of audio are 10 ms. 10 + 4 ms per write = ~35.6 k frames/s — the
  measured pace, to within 1 %. And it is self-sustaining: fewer frames
  written → buffer drier → more underruns → more polling/logging → slower
  loop. The buffer never refills because the loop can never run faster than
  the deficit it creates.
- **The seed: `Play()` fired on an empty buffer.** `underrun delta +1 (total
  1) at t=4 ms` — the track started playing before its first write landed, so
  the very first mixer cycle underran, and every underrun widens the
  written-vs-played deficit the controller tries (and fails) to repay.

The howl guard worked — it planted notches at 5953 Hz, 6047 Hz and 516 Hz —
but it was classifying a chopped, 74 %-duty signal.

## What the patch does

1. **`AndroidAudioSink` — the audio path now does nothing but `Write`.** The
   per-Write `UnderrunCount` poll and the per-change log line are gone.
   Underrun counts are read strictly on demand (the 5 s pace line, the
   stop-time summary). With a dry buffer a write returns instantly, so the
   loop can finally outrun realtime and refill the device buffer.
2. **`AndroidAudioSink` — prime-then-play.** `Write` lands audio first and
   calls `Play()` only once the device buffer holds the pre-roll target
   (~60 ms). The mixer starts on a fed buffer; the t=4 ms seed underrun and
   the deficit it creates cannot happen. One new line confirms it:
   `[echo] playback started · 2880 frames (60 ms) pre-queued`.
3. **`AudioPipeline` — the headroom top-up is bounded** to the prime target
   per pass. A deficit the estimate can never repay (it clamps at zero) can no
   longer take the main loop hostage: the pace line keeps printing every 5 s
   and Stop stays responsive even in the worst state.
4. **`AudioPipeline` — steady-state audio path is log-free.** The per-underrun
   `sink underrun detected · refilling…` line is gone; underrun totals surface
   where they belong — in the pace line and the stop metrics.
5. **`AndroidAudioModule` — the latency probe gets its own sink** with
   `playAfterFrames: 0` (play on the very first burst): the probe uses blocking
   `Write` as its measurement clock and needs the mixer running immediately.
   The pipeline sink keeps the 60 ms prime.
6. **Tests**: the dry-sink controller test now asserts the audio path stays
   log-free while the stop metrics still tell the story; a new regression test
   (`SlowTelemetrySink`) reproduces the lockstep shape — an always-dry
   telemetry sink plus a ring kept full — and fails if the controller
   monopolizes the loop (pace lines must keep coming). Suite: **193/193
   green**; Android type-check green.

## Apply (repo root, next to the patch file)

```bash
git apply --check echo-patch13-phase5-1-audio-path-silence.patch   # silent when OK
git apply echo-patch13-phase5-1-audio-path-silence.patch
dotnet test          # expect 193 passed locally too
git add -A
git commit -m "phase 5.1: silence the audio path — per-write telemetry was the throttle"
git push
```

## What to capture next

Same `adb logcat -s echo` during one listening session (wired, raise gain
into the howl). This patch makes the verdict read itself:

- `[echo] pipeline pace: 48000 frames/s (100%)` on every 5 s line + `headset
  stopped · underruns: 0` (or a handful) → the pump is healthy and the
  starvation is gone. Any whistle you still hear is now a *pure acoustics*
  problem, and the guard's `notch planted @ …` lines show exactly which
  frequencies it is fighting — that becomes a small guard-tuning patch.
- `pace: < 48000` on the 5 s lines → the loop still cannot keep up; the stop
  line's `ring overruns` tells whether capture or processing eats the budget —
  send the log and I attack that side.
- `pace: 100%` + `sink underruns` still climbing at Stop → the device buffer
  is being drained faster than fed despite a full-rate loop — a pacing/phase
  issue, not throughput; the `playback started · N frames pre-queued` line
  tells me how much headroom it started with.
