// src/Echo.Core/Audiometry/EqProfileService.cs
using Echo.Core.Audio;
using Echo.Core.Audio.Dsp;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;

namespace Echo.Core.Audiometry;

/// <summary>
/// The single place that owns the auto EQ profiles and the bridge between
/// profiles and the live engine. Phase 4.3 responsibilities:
///
/// 1. Seed — a fresh install gets two generated profiles:
///      "Everyday -auto" (active) = the plain half-gain prescription,
///      capped at the settings' EQ boost ceiling (Patch 30 — the device
///      report measured where the whistle starts; the stored autos must
///      stay under that line, so what the editor shows is what plays).
///      "Party -auto"             = Everyday ×0.6 with the −4 dB low dip.
///    Auto profiles regenerate whenever the audiogram changes and can be
///    recreated from Settings; they are derived data, never hand-edited.
///
/// 2. Regenerate — recompute both auto curves from the current patient
///    audiogram (worst ear, per the mono pipeline). Existing autos are
///    updated in place so their identity and active state survive; missing
///    ones are recreated (that is also how Settings "Regenerate" undoes a
///    delete). Startup always regenerates: derived data must track the
///    prescription rule of the running build, not the one that wrote the
///    stored curves (Patch 14 changed that rule).
///
/// 3. Apply — push the active profile's Q and worst-ear band gains into the
///    pipeline's EqualizerStage. Runs at startup, after every profile-store
///    change, and whenever the editor hands the sound back (preview off /
///    discard / save). No active profile = flat 0 dB: silence of correction,
///    never a stale curve.
/// </summary>
public sealed class EqProfileService : IDisposable
{
    public const string EverydayAutoName = "Everyday -auto";
    public const string PartyAutoName = "Party -auto";

    private readonly IAudiogramStore _audiograms;
    private readonly IEqProfileStore _profiles;
    private readonly EqualizerStage? _eqStage;
    private readonly IAppSettings? _settings;
    private readonly SynchronizationContext? _uiContext;

    public EqProfileService(
        IAudiogramStore audiograms,
        IEqProfileStore profiles,
        EqualizerStage? eqStage = null,
        IAppSettings? settings = null,
        SynchronizationContext? uiContext = null)
    {
        _audiograms = audiograms;
        _profiles = profiles;
        _eqStage = eqStage;
        _settings = settings;
        _uiContext = uiContext;

        // Any accepted audiogram edit regenerates the auto profiles (the
        // audiogram page persists on every stepper tap).
        _audiograms.Changed += OnAudiogramsChanged;

        // Every profile mutation (activate, edit, duplicate, delete, regen)
        // must be audible: re-apply the active profile to the engine. The
        // method only writes coefficients, never the store — no re-entrancy.
        _profiles.Changed += OnProfilesChanged;
    }

    public void Dispose()
    {
        _audiograms.Changed -= OnAudiogramsChanged;
        _profiles.Changed -= OnProfilesChanged;
    }

    private void OnProfilesChanged(object? sender, EventArgs e) => ApplyActiveToEngine();

    private void OnAudiogramsChanged(object? sender, EventArgs e)
    {
        // The stores are written from the UI thread; marshal anyway so a
        // future non-UI writer cannot corrupt view-model state.
        if (SynchronizationContext.Current == _uiContext || _uiContext is null)
        {
            RegenerateAutos();
        }
        else
        {
            _uiContext.Post(_ => RegenerateAutos(), null);
        }
    }

    /// <summary>Runs once at composition-root start: seeds/refreshes the autos
    /// (always — they are derived data and must follow the running build's
    /// prescription rule) and puts the active profile on the engine.</summary>
    public void Initialize()
    {
        RegenerateAutos();
        ApplyActiveToEngine();
    }

    /// <summary>Recomputes the auto profiles from the current patient audiogram.
    /// Preserves each auto's identity and active flag; recreates deleted ones.
    /// Patch 30: the settings' EQ boost ceiling rides along (read live, the
    /// same way <see cref="ApplyActiveToEngine"/> reads it) — the stored autos
    /// never carry a boost the engine would clamp away.</summary>
    public void RegenerateAutos()
    {
        Audiogram patient = _audiograms.Load();

        // Prescription.Everyday/Party default to PrescriptionEar.Worst — the
        // mono pipeline's never-under-amplify curve. The ceiling caps boosts
        // only: dips (Party's low dip, corrective cuts) are never touched.
        float boostCeiling = Math.Min(
            _settings?.MaxEqBoostDb ?? Equalizer.MaxBandGainDb,
            Equalizer.MaxBandGainDb);
        int[] everyday = WholeDb(Prescription.Everyday(patient, boostCeilingDb: boostCeiling));
        int[] party = WholeDb(Prescription.Party(patient, boostCeilingDb: boostCeiling));

        IReadOnlyList<EqProfile> all = _profiles.LoadAll();
        List<EqProfile> autos = all.Where(p => p.IsAuto).ToList();
        bool anyActive = all.Any(p => p.IsActive);

        UpsertAuto(autos, EverydayAutoName, everyday, makeActive: !anyActive);
        UpsertAuto(autos, PartyAutoName, party, makeActive: false);
    }

    /// <summary>Deletes both auto profiles (Settings). They come back the next
    /// time the audiogram changes, at the next start, or via Regenerate —
    /// derived data always can.</summary>
    public void DeleteAutos()
    {
        foreach (EqProfile auto in _profiles.LoadAll().Where(p => p.IsAuto))
        {
            _profiles.Delete(auto.Id);
        }
    }

    /// <summary>Pushes the active profile into the pipeline EQ (Q + worst-ear
    /// gains). A no-op on heads without an EqualizerStage (unit tests). Called
    /// after every profile-store change and whenever the editor releases the
    /// sound back. Phase 5.4 safety ceiling: boosts clamp at the settings'
    /// MaxEqBoostDb (read live, so lowering the ceiling in Settings and then
    /// touching any profile re-applies it immediately); the equalizer's own
    /// +40 dB bound stays the outer limit, and negative band gains (dips) are
    /// never touched — a ceiling limits how loud, never how corrective.</summary>
    public void ApplyActiveToEngine()
    {
        if (_eqStage is null) return;

        EqProfile? active = _profiles.LoadAll().FirstOrDefault(p => p.IsActive);
        float[] gains = active?.WorstBandGainDb() ?? new float[Equalizer.BandCount];

        float boostCeiling = Math.Min(
            _settings?.MaxEqBoostDb ?? Equalizer.MaxBandGainDb,
            Equalizer.MaxBandGainDb);

        Equalizer eq = _eqStage.Equalizer;
        eq.SetQ(active?.Q ?? Equalizer.DefaultQ);
        for (int band = 0; band < gains.Length; band++)
        {
            eq.SetBandGain(band, Math.Clamp(gains[band], Equalizer.MinBandGainDb, boostCeiling));
        }
    }

    private void UpsertAuto(List<EqProfile> autos, string name, int[] gains, bool makeActive)
    {
        EqProfile? existing = autos.FirstOrDefault(p => p.Name == name);
        if (existing is not null)
        {
            var updated = new EqProfile
            {
                Id = existing.Id,
                Name = existing.Name,
                IsActive = existing.IsActive || makeActive,
                Q = Equalizer.DefaultQ,
                LeftBandGainDb = gains,
                RightBandGainDb = gains,
                Source = EqProfileSource.Auto,
                CreatedAtUtc = existing.CreatedAtUtc,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            };
            _profiles.Save(updated);
            return;
        }

        _profiles.Save(new EqProfile
        {
            Name = name,
            IsActive = makeActive,
            Q = Equalizer.DefaultQ,
            LeftBandGainDb = gains,
            RightBandGainDb = gains,
            Source = EqProfileSource.Auto,
        });
    }

    /// <summary>Prescription curves are already whole-dB floats (rounded and
    /// clamped inside Prescription), so int storage is lossless.</summary>
    private static int[] WholeDb(float[] curve) => curve.Select(g => (int)g).ToArray();
}
