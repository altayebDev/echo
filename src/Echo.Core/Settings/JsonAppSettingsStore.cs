// src/Echo.Core/Settings/JsonAppSettingsStore.cs
using System.IO;
using System.Text.Json;
using Echo.Core.Audio.Pipeline;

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
/// The DTO is versioned (Version 2 from Phase 5.4 on) — future readers can
/// tell which era wrote the file. Every safety limit is re-clamped
/// defensively on load, so a hand-edited file can never widen the limits:
/// volume ceiling 100–1500 %, EQ boost ceiling 0–40 dB, sensitivity
/// offset ±12 dB, last volume 0–1500 %.
///
/// The file is read once and cached in memory; a write updates the cache and
/// the file. The old store re-read the file on every property get, which made
/// the volume slider (one write per drag tick) pay a read-plus-write each
/// time — the cache keeps the same persistence semantics at IO cost only on
/// actual changes.</summary>
public sealed class JsonAppSettingsStore : IAppSettings
{
    public const int CurrentVersion = 2;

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
            return JsonSerializer.Deserialize<FileDto>(File.ReadAllText(_path)) ?? Empty;
        }
        catch
        {
            return Empty;
        }
    }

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
        get => Math.Clamp(_cache.LastVolumePercent ?? 100, 0, 1500);
        set => Write(dto => dto with { LastVolumePercent = Math.Clamp(value, 0, 1500) });
    }

    public int MaxVolumePercent
    {
        // Defensive on load: the ceiling can only narrow, never widen past the
        // three-stage slider's 1500 %, and can never mute the app (min 100 %).
        get => Math.Clamp(_cache.MaxVolumePercent ?? 1500, 100, 1500);
        set => Write(dto => dto with { MaxVolumePercent = Math.Clamp(value, 100, 1500) });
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
