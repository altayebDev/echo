echo — Patches 3 + 4 (band-visibility fix, normal-hearing values, Phase 4.3 EQ profiles)

Base: your origin/main @ 2fb57b7 ("applied extended frequencies and Phase 4.2 prescription").
Everything below was built and verified against that commit:

    git apply --check passed for both patches, in order, on a pristine clone of GitHub main.
    After Patch 3 + Patch 4: 132/132 tests pass (86 before), shared UI project builds,
    Desktop head builds, Android head changes type-checked against the API-36 ref assemblies.

How to apply
bash

git checkout main
git pull                       # make sure you are on 2fb57b7
git apply --check echo-patch3-audiometry-fixes.patch
git apply echo-patch3-audiometry-fixes.patch
git add -A && git commit -m "audiometry fixes: band-visibility caption + audiometric-zero seeds"
git apply --check echo-patch4-phase4-3-eq-profiles.patch
git apply echo-patch4-phase4-3-eq-profiles.patch
git add -A && git commit -m "echo-phase4-3-eq-profiles"
git push

Then rebuild and run the app on your device (dotnet test first if you like — expect 132 green).
echo-source-after-patch4/ is the full patched tree if you prefer copying over patching.
Patch 3 — audiometry fixes (small, safe, commit first)

    "Show 125 Hz & 3 kHz" menu bug fixed. The three-dots item on the audiogram page
    bound IsChecked, but its header text was a hard-coded string and a plain Avalonia
    MenuItem renders no check glyph unless IsCheckable is set — so the state was invisible.
    The caption is now bound and flips "Show 125 Hz & 3 kHz" ↔ "Hide 125 Hz & 3 kHz",
    in sync with the Settings toggle (both share the same SettingsViewModel.ShowExtended).
    Normal-hearing page now ships real audiometry values: 0 dB HL on every band.
    dB HL is already referenced to average normal hearing (audiometric zero). The −10…+15
    range I quoted before is the tolerance band around that zero line, not the reference
    itself — so the reference curve is a flat 0 at 125 / 250 / 500 / 1k / 2k / 3k / 4k /
    6k / 8k, both ears. The patient seed is also 0, which keeps the standing invariant:
    a fresh install prescribes 0 dB per band until you measure. (Your device already has
    stored audiograms, so seeds only affect fresh installs — if your stored Normal page
    still shows the old placeholder numbers, unlock it in Settings for 24 h and set the
    values to 0.)

Patch 4 — Phase 4.3: EQ profiles (the big one)

Everything agreed in the design round, per your approvals (page "EQ", entities "EQ profiles",
Everyday/Party recipes, speakerphone strategy for calls, 125 Hz/3 kHz hidden by default):

    EqProfile model — Id, Name, IsActive, Q, 9-band gain arrays per ear, Auto/User
    lineage, timestamps. Mono pipeline plays WorstBandGainDb() (per-band max of the two
    ears, clamped to engine limits).
    IEqProfileStore + JsonEqProfileStore — eq-profiles.json next to the audiogram
    files; upsert, delete, single-active invariant enforced on every save, Changed event.
    EqProfileService — seeds "Everyday -auto" (half-gain, active on first run) and
    "Party -auto" (×0.6 + −4 dB dip at ≤500 Hz) from the audiograms; regenerates both
    automatically on every accepted audiogram edit; identity and the active flag survive
    regeneration; Settings gets Regenerate and Delete auto profiles buttons
    (deleted autos come back on the next audiogram change or via Regenerate — they are
    derived data, and the UI says so).
    Pipeline wiring — EqualizerStage now sits in the pipeline before GainStage on
    both Android and Desktop; the active profile's Q + worst-ear gains are applied at
    startup and after every store change; no active profile = flat 0 dB.
    EQ page (bottom bar, replaces the Profile placeholder, tune icon) — profile cards
    with name, Active chip, Auto chip, per-row menu: Set active / Edit / Duplicate / Delete
    (autos have no Delete; deletion asks for confirmation inline), (+) button for a new
    profile. List reorders: autos first (Everyday, Party), then users by latest edit.
    EQ editor — top row: back arrow · name box · checkmark save; Left / Right ear
    sub-pages (bottom bar hidden); bandwidth slider Q 1–4 (wide ↔ narrow, default 2);
    9 band sliders −30…+40 dB in 1 dB steps (125 Hz/3 kHz rows follow the extended-frequency
    preference and keep their values either way). Autos open read-only with a note;
    duplicate to tune your own version. Saving an existing user profile asks inline:
    Overwrite / Save as copy; new profiles save directly; a copy never steals the
    active spot. Leaving with unsaved edits asks to discard first.
    Live preview — toggle in the editor; requires amplification running (Home) and
    headphones attached (new IHeadsetMonitor; Android checks wired/USB/BT-A2DP/SCO via
    AudioManager.GetDevices, Desktop reports connected and relies on the hint). Preview
    plays the curve of the ear sub-page you are on; switching ears re-applies; leaving the
    editor — save, discard, or even the drawer — hands the sound back to the active profile.
    Battery hint shown (live processing costs battery).
    Audiogram → EQ loop is closed: edit a threshold → audiogram store saves → autos
    regenerate → engine re-applies the active curve automatically.

New tests: store round-trip/single-active/corrupt-file, service seeding/regeneration/
delete/engine application, EQ page rules, editor rules (ear separation, save flows,
preview guards, restore-on-leave), audiometric-zero seeds. 42 new tests in Patch 4
(4 more in Patch 3) — 132 total, all green.

Not in this patch (by design): soft limiter + latency measurement (Phase 4.4),
ambient-level auto-switching and per-band compression (Phase 5 candidates),
call/speakerphone-specific handling (Phase 5; Android platform forbids third-party
processing of telephony audio — see the desktop-calls answer in chat).
File map (Patch 4)

Core: Audiometry/EqProfile.cs, Audiometry/IEqProfileStore.cs, Audiometry/JsonEqProfileStore.cs,
Audiometry/EqProfileService.cs, Audio/IHeadsetMonitor.cs, IAudiogramStore/JsonAudiogramStore
(+Changed), Audio/Dsp/Equalizer.cs (+SetQ/Q), ViewModels: EqProfilesViewModel,
EqEditorViewModel, SettingsViewModel (+regenerate/delete autos), ShellViewModel
(bottom bar = Home/EQ). UI: Views/EqPage.axaml(.cs), Views/EqEditorPage.axaml(.cs),
ShellView/App registrations, ProfilePage/ProfileViewModel removed. Heads: storage +
audio modules register the new store/stage/monitor on Android and Desktop.
Tests: EqProfileTests, EqProfileServiceTests, EqProfilesViewModelTests,
EqEditorViewModelTests, plus updates to ShellViewModelTests, CompositionRootTests,
AudiogramViewModelTests.