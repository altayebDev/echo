// src/Echo.Core/Settings/IAppSettings.cs
using Echo.Core.Audio.Pipeline;

namespace Echo.Core.Settings;

/// <summary>User preferences that must survive an app restart — the full
/// Phase 5.4 settings surface, grown out of the two-field view options of
/// Phase 4.3/5.1 (same viewoptions.json file, per-key defaults, so every
/// older file keeps loading). Grouped by card:
///
/// <list type="bullet">
/// <item>Display: the audiogram's extended-frequency visibility
/// (125 Hz / 3 kHz).</item>
/// <item>Ambient auto-switch: the flag, the two scene profile assignments
/// (null = the generated "-auto" pair) and the sensitivity offset that
/// shifts the classifier's loud/quiet thresholds.</item>
/// <item>Comfort: the last-used master volume percent, restored on start —
/// the old 100 % default reset everyone's volume on every launch.</item>
/// <item>Safety limits: the master-volume ceiling (wired into
/// <see cref="GainStage.Ceiling"/> at runtime) and the EQ boost ceiling
/// (clamped in EqProfileService.ApplyActiveToEngine). Both re-clamped
/// defensively on load, so a hand-edited file can never widen the limits.</item>
/// <item>Processing: per-band compression on/off (default on — 5.2's WDRC
/// is part of the sound unless the user turns it off). Patch 38 grows this
/// group into the full signal-chain surface: the howl guard's notches, the
/// howl auto-duck ramp and the safety limiter each get their own on/off —
/// every processor that can hand loudness back to the user is now a switch,
/// all defaulting to the shipped sound.</item>
/// <item>Input: the last-used desktop input mode, restored on start
/// (Android has no loopback; the value is written but never applied).</item>
/// <item>Microphone routing (Patch 26, Android): whether the phone's
/// built-in microphone may be preferred over a connected headset's mic
/// (default off — the headset mic is the rule, the phone mic fills in only
/// when the headset has none). Desktop has one capture device; the value
/// is written but never read there.</item>
/// </list></summary>
public interface IAppSettings
{
    bool ShowExtendedFrequencies { get; set; }

    /// <summary>Phase 5.1: follow the listening scene and switch between the
    /// scene's quiet/loud EQ profiles. Activation of an unassigned user
    /// profile clears this — a sound the user chose by hand is never
    /// overridden; activating one of the two assigned scene profiles is
    /// exactly what the switch itself would do and keeps it running.</summary>
    bool AmbientAutoSwitchEnabled { get; set; }

    /// <summary>The profile auto-switch activates in quiet scenes (the
    /// "everyday" sound). Null = the generated "Everyday -auto". Persisted.</summary>
    Guid? EverydaySceneProfileId { get; set; }

    /// <summary>The profile auto-switch activates in loud scenes (the
    /// "party" sound). Null = the generated "Party -auto". Persisted.</summary>
    Guid? PartySceneProfileId { get; set; }

    /// <summary>Phase 5.4: how eagerly the classifier calls a room loud — a
    /// whole-dB offset subtracted from the loud-enter and loud-exit
    /// thresholds (the hysteresis gap between them never changes). Positive
    /// = more sensitive (a quieter room already counts as loud), negative =
    /// more conservative. Clamped to ±12 dB; 0 = the shipped thresholds.</summary>
    float AmbientSensitivityOffsetDb { get; set; }

    /// <summary>Phase 5.4: the master volume the user last set (percent;
    /// 100 = unity). Restored on start instead of resetting every launch to
    /// 100 %. Clamped to 0…3000 on load.</summary>
    int LastVolumePercent { get; set; }

    /// <summary>Phase 5.4 safety limit: the loudest master volume the UI and
    /// the engine allow, in percent (100–3000; default 3000 = the three-stage
    /// slider's full range, Patch 40's doubling of the old 1500). Lowering it
    /// clamps the live gain immediately via
    /// <see cref="GainStage.Ceiling"/> and shrinks the volume slider's reach
    /// on the next launch.</summary>
    int MaxVolumePercent { get; set; }

    /// <summary>Phase 5.4 safety limit: the loudest EQ boost the active
    /// profile may ask for, in dB (0–40). Default 15 — the device report
    /// round measured the whistle line (at that era's full 1500 % master
    /// volume a boost of about a third of the scale stayed clean, the full
    /// scale howled; at 3000 % the clean boost is smaller still), and
    /// Patch 30 holds the generated profiles under it at generation time
    /// too. Clamped in EqProfileService.ApplyActiveToEngine — negative
    /// band gains (dips) are never touched.</summary>
    float MaxEqBoostDb { get; set; }

    /// <summary>Phase 5.4: per-band compression (Phase 5.2's WDRC) on/off.
    /// Default on — turning it off returns the chain to the pre-5.2 sound
    /// (EQ → master gain), bypassing the stage bit-exactly.</summary>
    bool CompressionEnabled { get; set; }

    /// <summary>Patch 38: the howl guard's adaptive notches on/off. Default
    /// on — the guard is Phase 5.1's protection against the speaker→room→mic
    /// loop this app cannot avoid (amplified passthrough). Off removes the
    /// notches bit-exactly; with a live speaker-into-mic setup the whistle
    /// then only the auto-duck's ramp can stop, if that is on too.</summary>
    bool HowlGuardEnabled { get; set; }

    /// <summary>Patch 38: the howl auto-duck (Patch 32's −3 dB/s master-gain
    /// ramp to a −12 dB floor) on/off. Default on. Off disarms the controller:
    /// no crowding condition ever moves the volume. This is the setting to
    /// flip when the volume "mysteriously" drifted down — the duck holds its
    /// depth until a volume press, which reads as wasted loudness.</summary>
    bool HowlAutoDuckEnabled { get; set; }

    /// <summary>Patch 38: the safety limiter (Phase 4.4's peak ceiling at
    /// −0.9 dBFS) on/off. Default on. Off returns the last stage to raw
    /// passthrough: full loudness at 3000 %, and hard clipping instead of the
    /// ceiling whenever the boost outruns the headset. Heads without the
    /// stage ignore the value (it is written but never applied).</summary>
    bool LimiterEnabled { get; set; }

    /// <summary>Phase 5.4: the input the desktop last listened to. Restored
    /// on start — gated on a connected headset, like every manual switch to
    /// system audio. Android always stays on the microphone.</summary>
    AudioInputMode LastInputMode { get; set; }

    /// <summary>Patch 26 (device report round): prefer the phone's built-in
    /// microphone even when a headset with a mic is connected — the "phone
    /// on the table, headset on the ears" mode. Default false: the headset's
    /// mic is used whenever one exists (wired, USB or Bluetooth), and the
    /// phone mic only fills in when the connected headset has none (an
    /// earpiece or plain headphones). Android-only; the Android capture head
    /// reads it on every Start, so the toggle takes effect on the next
    /// Start listening — consistent with how a mid-run headset plug-in
    /// already behaves. Desktop never consults it.</summary>
    bool AllowPhoneMic { get; set; }
}
