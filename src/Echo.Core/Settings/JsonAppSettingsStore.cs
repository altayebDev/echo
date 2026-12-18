// src/Echo.Core/Settings/JsonAppSettingsStore.cs
using System.IO;
using System.Text.Json;
using Echo.Core.Audio.Pipeline;
using Echo.Core.ViewModels;

namespace Echo.Core.Settings;

/// <summary>JSON-file backed IAppSettings: one small file next to the
/// audiogram stores (same directory convention as JsonAudiogramStore, same
/// viewoptions.json filename the app has always used).
///
/// Read failures fall back to the defaults (extended frequencies hidden,
/// auto-switch off, no scene assignments, unity volume, the volume ceiling at
/// its widest and the EQ boost ceiling at its whistle-line default of 15 dB,
/// compression on, microphone input) — a corrupt preferences
/// file must never block the app. The DTO carries only the keys it knows;
/// each missing key falls back to its default independently, so older files
/// keep loading unchanged (the file grew three times: the scene-assignment
/// keys in Patch 16, the Phase 5.4 keys, the phone-mic key in Patch 26).
///
/// The DTO is versioned (Version 3 from Patch 40 on) — future readers can
/// tell which era wrote the file. Every safety limit is re-clamped
/// defensively on load, so a hand-edited file can never widen the limits:
/// volume ceiling 100–3000 %, EQ boost ceiling 0–40 dB, sensitivity
/// offset ±12 dB, last volume 0–3000 %.
///
/// Patch 40's migration, one step inside Read(): the three-stage volume
/// doubled (3 × 500 % → 3 × 1000 %), so the old shipped top (1500 %) is now
/// mid-range. A Version-2 (or older) file whose ceiling sits at exactly
/// 1500 was riding the era's full range, not making a point about 1500 —
/// it follows the new full range (3000). A ceiling BELOW 1500 was a
/// deliberate lowering and is respected. Version-3 files skip the step:
/// once the app writes back as Version 3, a 1500 ceiling is the user's own
/// choice and persists. A missing key always reads as the shipped default
/// (3000).
///
/// The file is read once and cached in memory; a write updates the cache and
/// the file. The old store re-read the file on every property get, which made
/// the volume slider (one write per drag tick) pay a read-plus-write each
/// time — the cache keeps the same persistence semantics at IO cost only on
/// actual changes.</summary>
public sealed class JsonAppSettingsStore : IAppSettings
{
    public const int CurrentVersion = 3;

    /// <summary>The ceiling value that meant "the era's full range" before
    /// Patch 40 doubled the three-stage slider: a Version-2 file holding
    /// exactly this rides up to the new full range on load.</summary>
    public const int Era2FullRangeCeiling = 1500;

    private sealed record FileDto(
        int? Version,
        bool? ShowExtendedFrequencies,
        bool? AmbientAutoSwitchEnabled,
        Guid? EverydaySceneProfileId,
        Guid? PartySceneProfileId,
        float? AmbientSensitivityOffsetDb,
        int? LastVolumePercent,
        int? MaxVolumePercent,
        float? MaxEqBoostDb,
        bool? CompressionEnabled,
        int? LastInputMode,
        bool? AllowPhoneMic,
        bool? HowlGuardEnabled,
        bool? HowlAutoDuckEnabled,
        bool? LimiterEnabled);

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _path;
    private FileDto _cache;

    public JsonAppSettingsStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "viewoptions.json");
        _cache = Read();
    }

    private FileDto Read()
    {
        try
        {
            FileDto dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(_path)) ?? Empty;
            return MigrateEra2Ceiling(dto);
        }
        catch
        {
            return Empty;
        }
    }

    /// <summary>Patch 40's one-time step: a pre-3 file parked at the era's
    /// shipped top (1500 %) follows the doubled full range. Idempotent per
    /// file era — a Version-3 file (written by this build from the first
    /// property change onward) returns untouched, so a user who deliberately
    /// lowers the ceiling back to 1500 keeps it across restarts.</summary>
    private static FileDto MigrateEra2Ceiling(FileDto dto) =>
        dto.Version is null or < CurrentVersion
        && dto.MaxVolumePercent == Era2FullRangeCeiling
            ? dto with { MaxVolumePercent = HomeViewModel.MaxVolumePercent }
            : dto;

    private static FileDto Empty => new(null, null, null, null, null, null, null, null, null, null, null, null, null, null, null);

    private void Write(Func<FileDto, FileDto> update)
    {
        _cache = update(_cache) with { Version = CurrentVersion };
        File.WriteAllText(_path, JsonSerializer.Serialize(_cache, Options));
    }

    public bool ShowExtendedFrequencies
    {
        get => _cache.ShowExtendedFrequencies ?? false;
        set => Write(dto => dto with { ShowExtendedFrequencies = value });
    }

    public bool AmbientAutoSwitchEnabled
    {
        get => _cache.AmbientAutoSwitchEnabled ?? false;
        set => Write(dto => dto with { AmbientAutoSwitchEnabled = value });
    }

    public Guid? EverydaySceneProfileId
    {
        get => _cache.EverydaySceneProfileId;
        set => Write(dto => dto with { EverydaySceneProfileId = value });
    }

    public Guid? PartySceneProfileId
    {
        get => _cache.PartySceneProfileId;
        set => Write(dto => dto with { PartySceneProfileId = value });
    }

    public float AmbientSensitivityOffsetDb
    {
        // Defensive on load: ±12 dB, whatever the file claims.
        get => Math.Clamp(_cache.AmbientSensitivityOffsetDb ?? 0f, -12f, 12f);
        set => Write(dto => dto with { AmbientSensitivityOffsetDb = Math.Clamp(value, -12f, 12f) });
    }

    public int LastVolumePercent
    {
        get => Math.Clamp(_cache.LastVolumePercent ?? 100, 0, 3000);
        set => Write(dto => dto with { LastVolumePercent = Math.Clamp(value, 0, 3000) });
    }

    public int MaxVolumePercent
    {
        // Defensive on load: the ceiling can only narrow, never widen past
        // the three-stage slider's 3000 % (Patch 40's doubled range), and can
        // never mute the app (min 100 %). A missing key is the shipped
        // default: the full range. The era-2 ride-up happens in Read().
        get => Math.Clamp(_cache.MaxVolumePercent ?? 3000, 100, 3000);
        set => Write(dto => dto with { MaxVolumePercent = Math.Clamp(value, 100, 3000) });
    }

    public float MaxEqBoostDb
    {
        // Default 15 dB, not the equalizer's own 40: the device report round
        // measured where the whistle starts — at 1500 % master volume a boost
        // of about a third of the scale stayed clean, the full scale howled.
        // A missing key means the user never touched the Settings slider, so
        // they get the measured-safe ceiling instead of "unlimited"; raising
        // it stays a deliberate act (Patch 30).
        get => Math.Clamp(_cache.MaxEqBoostDb ?? 15f, 0f, 40f);
        set => Write(dto => dto with { MaxEqBoostDb = Math.Clamp(value, 0f, 40f) });
    }

    public bool CompressionEnabled
    {
        get => _cache.CompressionEnabled ?? true;
        set => Write(dto => dto with { CompressionEnabled = value });
    }

    // Patch 38: the signal-chain switches. All default on — the shipped
    // sound until the user hands a piece of it back. Missing keys in an
    // older file fall out of the same `?? true` pattern CompressionEnabled
    // established, so nothing re-reads as off after an upgrade.

    public bool HowlGuardEnabled
    {
        get => _cache.HowlGuardEnabled ?? true;
        set => Write(dto => dto with { HowlGuardEnabled = value });
    }

    public bool HowlAutoDuckEnabled
    {
        get => _cache.HowlAutoDuckEnabled ?? true;
        set => Write(dto => dto with { HowlAutoDuckEnabled = value });
    }

    public bool LimiterEnabled
    {
        get => _cache.LimiterEnabled ?? true;
        set => Write(dto => dto with { LimiterEnabled = value });
    }

    public AudioInputMode LastInputMode
    {
        // Defensive on load: anything that is not the loopback mode's number
        // reads as the microphone (an unknown future enum value must not
        // resurrect a dead mode).
        get => _cache.LastInputMode == (int)AudioInputMode.SystemAudio
            ? AudioInputMode.SystemAudio : AudioInputMode.Microphone;
        set => Write(dto => dto with { LastInputMode = (int)value });
    }

    public bool AllowPhoneMic
    {
        // Default off: the headset's mic is the rule, the phone mic fills in
        // only when the headset has none (Patch 26 — the device report heard
        // phone-handling noise in the headset and asked for a switch).
        get => _cache.AllowPhoneMic ?? false;
        set => Write(dto => dto with { AllowPhoneMic = value });
    }
}
