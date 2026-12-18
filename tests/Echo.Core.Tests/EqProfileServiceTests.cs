// tests/Echo.Core.Tests/EqProfileServiceTests.cs
using System;
using System.Collections.Generic;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Audio.Dsp;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// Phase 4.3 orchestration: auto-profile seeding/regeneration on audiogram
/// changes AND at startup (Patch 14: the autos always follow the running
/// build's prescription rule), identity/active preservation, delete semantics,
/// and the profile → EqualizerStage bridge (worst-ear curve + Q, flat 0 when
/// nothing is active).
/// </summary>
public sealed class EqProfileServiceTests
{
    private sealed class FakeAudiogramStore : IAudiogramStore
    {
        public Audiogram Patient { get; set; } = Audiogram.Seed();

        public Audiogram Load() => Patient;

        public void Save(Audiogram audiogram)
        {
            Patient = audiogram;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public event EventHandler? Changed;
    }

    private sealed class FakeEqProfileStore : IEqProfileStore
    {
        public List<EqProfile> Profiles { get; } = [];
        public int SaveCount;

        public event EventHandler? Changed;

        public IReadOnlyList<EqProfile> LoadAll() => Profiles.ToList();

        public void Save(EqProfile profile)
        {
            SaveCount++;
            Profiles.RemoveAll(p => p.Id == profile.Id);
            if (profile.IsActive)
            {
                foreach (EqProfile other in Profiles.Where(p => p.IsActive))
                {
                    other.IsActive = false;
                }
            }

            Profiles.Add(profile);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Delete(Guid id)
        {
            Profiles.RemoveAll(p => p.Id == id);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static Audiogram Make(int[] leftDb, int[] rightDb) => new(
        DateTimeOffset.UtcNow,
        Audiogram.Frequencies
            .Select((hz, i) => new FrequencyThresholds(hz, leftDb[i], rightDb[i]))
            .ToList());

    // The PrescriptionTests worked-example loss, so expected curves are known.
    private static readonly int[] PatientLeftDb = { 20, 35, 30, 40, 50, 55, 60, 65, 70 };
    private static readonly int[] PatientRightDb = { 25, 25, 35, 45, 55, 60, 65, 70, 75 };

    [Fact]
    public void First_regenerate_seeds_both_autos_with_everyday_active()
    {
        var audiograms = new FakeAudiogramStore();
        var profiles = new FakeEqProfileStore();
        var service = new EqProfileService(audiograms, profiles);

        service.RegenerateAutos();

        Assert.Equal(2, profiles.Profiles.Count);
        Assert.All(profiles.Profiles, p => Assert.Equal(EqProfileSource.Auto, p.Source));
        Assert.Equal(EqProfileService.EverydayAutoName, profiles.Profiles.Single(p => p.IsActive).Name);
        Assert.Contains(profiles.Profiles, p => p.Name == EqProfileService.PartyAutoName);
    }

    [Fact]
    public void Auto_curves_match_the_prescription_curves()
    {
        var audiograms = new FakeAudiogramStore
        {
            Patient = Make(PatientLeftDb, PatientRightDb),
        };
        var profiles = new FakeEqProfileStore();
        var service = new EqProfileService(audiograms, profiles);

        service.RegenerateAutos();

        float[] expectedEveryday = Prescription.Everyday(audiograms.Patient);   // Worst ear
        float[] expectedParty = Prescription.Party(audiograms.Patient);

        EqProfile everyday = profiles.Profiles.Single(p => p.Name == EqProfileService.EverydayAutoName);
        EqProfile party = profiles.Profiles.Single(p => p.Name == EqProfileService.PartyAutoName);

        Assert.Equal(expectedEveryday, everyday.LeftBandGainDb.Select(g => (float)g).ToArray());
        Assert.Equal(expectedEveryday, everyday.RightBandGainDb.Select(g => (float)g).ToArray());
        Assert.Equal(expectedParty, party.LeftBandGainDb.Select(g => (float)g).ToArray());
        Assert.Equal(expectedParty, party.RightBandGainDb.Select(g => (float)g).ToArray());
    }

    [Fact]
    public void An_audiogram_save_regenerates_the_autos()
    {
        var audiograms = new FakeAudiogramStore();
        var profiles = new FakeEqProfileStore();
        var service = new EqProfileService(audiograms, profiles);
        service.RegenerateAutos();
        Assert.Equal(2, profiles.Profiles.Count);

        // The audiogram page persists on every accepted stepper tap; the store
        // raises Changed and the autos must follow without any manual step.
        audiograms.Patient = Make(PatientLeftDb, PatientRightDb);
        audiograms.Save(audiograms.Patient);

        Assert.Equal(2, profiles.Profiles.Count);
        EqProfile everyday = profiles.Profiles.Single(p => p.Name == EqProfileService.EverydayAutoName);
        Assert.Equal(Prescription.Everyday(audiograms.Patient),
                     everyday.LeftBandGainDb.Select(g => (float)g).ToArray());
    }

    [Fact]
    public void Regeneration_preserves_identity_and_the_active_user_profile()
    {
        var audiograms = new FakeAudiogramStore();
        var profiles = new FakeEqProfileStore();
        var service = new EqProfileService(audiograms, profiles);
        service.RegenerateAutos();

        EqProfile everyday = profiles.Profiles.Single(p => p.Name == EqProfileService.EverydayAutoName);
        Guid everydayId = everyday.Id;
        Guid partyId = profiles.Profiles.Single(p => p.Name == EqProfileService.PartyAutoName).Id;

        // A user profile takes over the active spot, then the audiogram changes.
        var mine = new EqProfile { Name = "Mine", IsActive = true, Source = EqProfileSource.User };
        profiles.Save(mine);
        Assert.False(profiles.Profiles.Single(p => p.Id == everydayId).IsActive);   // single-active invariant

        audiograms.Patient = Make(PatientLeftDb, PatientRightDb);
        audiograms.Save(audiograms.Patient);

        Assert.Equal(everydayId, profiles.Profiles.Single(p => p.Name == EqProfileService.EverydayAutoName).Id);
        Assert.Equal(partyId, profiles.Profiles.Single(p => p.Name == EqProfileService.PartyAutoName).Id);
        Assert.Equal("Mine", profiles.Profiles.Single(p => p.IsActive).Name);        // the user's choice survives
    }

    [Fact]
    public void Deleted_autos_are_recreated_by_the_next_audiogram_change_or_regenerate()
    {
        var audiograms = new FakeAudiogramStore();
        var profiles = new FakeEqProfileStore();
        var service = new EqProfileService(audiograms, profiles);
        service.RegenerateAutos();

        service.DeleteAutos();
        Assert.Empty(profiles.Profiles);

        service.RegenerateAutos();   // the Settings "Regenerate" button
        Assert.Equal(2, profiles.Profiles.Count);
    }

    [Fact]
    public void Initialize_on_an_empty_store_seeds_and_applies_to_the_engine()
    {
        var audiograms = new FakeAudiogramStore
        {
            Patient = Make(PatientLeftDb, PatientRightDb),
        };
        var profiles = new FakeEqProfileStore();
        var eqStage = new EqualizerStage(48_000);
        var service = new EqProfileService(audiograms, profiles, eqStage);

        service.Initialize();

        Assert.Equal(2, profiles.Profiles.Count);
        EqProfile everyday = profiles.Profiles.Single(p => p.Name == EqProfileService.EverydayAutoName);
        Assert.True(everyday.IsActive);

        // The engine now carries the active profile's worst-ear curve and Q.
        float[] worst = everyday.WorstBandGainDb();
        for (int band = 0; band < worst.Length; band++)
        {
            Assert.Equal(worst[band], eqStage.Equalizer.GetBandGain(band));
        }

        Assert.Equal(Equalizer.DefaultQ, eqStage.Equalizer.Q);
    }

    [Fact]
    public void Initialize_refreshes_stored_autos_to_the_running_prescription_rule()
    {
        // Autos saved by an older build (here: flat stale curves, e.g. written
        // before the prescription rule changed) must be recomputed at startup —
        // they are derived data, never hand-edited.
        var audiograms = new FakeAudiogramStore
        {
            Patient = Make(PatientLeftDb, PatientRightDb),
        };
        var profiles = new FakeEqProfileStore();
        profiles.Save(new EqProfile
        {
            Name = EqProfileService.EverydayAutoName,
            IsActive = true,
            Source = EqProfileSource.Auto,
            LeftBandGainDb = new int[9],
            RightBandGainDb = new int[9],
        });
        var eqStage = new EqualizerStage(48_000);
        var service = new EqProfileService(audiograms, profiles, eqStage);

        service.Initialize();

        EqProfile everyday = profiles.Profiles.Single(p => p.Name == EqProfileService.EverydayAutoName);
        Assert.Equal(Prescription.Everyday(audiograms.Patient),
                     everyday.LeftBandGainDb.Select(g => (float)g).ToArray());
        Assert.Equal(everyday.WorstBandGainDb()[2], eqStage.Equalizer.GetBandGain(2));
    }

    [Fact]
    public void No_active_profile_flattens_the_engine()
    {
        var audiograms = new FakeAudiogramStore();
        var profiles = new FakeEqProfileStore();
        var eqStage = new EqualizerStage(48_000);
        var service = new EqProfileService(audiograms, profiles, eqStage);
        service.RegenerateAutos();

        // Activate the Party auto: the seed audiogram has no loss, so the
        // Party recipe is a pure low dip — band 0 is −4 dB, not zero.
        EqProfile party = profiles.Profiles.Single(p => p.Name == EqProfileService.PartyAutoName);
        party.IsActive = true;
        profiles.Save(party);
        service.ApplyActiveToEngine();
        Assert.Equal(-4f, eqStage.Equalizer.GetBandGain(0));

        foreach (EqProfile auto in profiles.Profiles)
        {
            auto.IsActive = false;
        }

        service.ApplyActiveToEngine();

        for (int band = 0; band < Equalizer.BandCount; band++)
        {
            Assert.Equal(0f, eqStage.Equalizer.GetBandGain(band));
        }
    }

    [Fact]
    public void Applying_a_profile_pushes_q_and_worst_ear_gains()
    {
        var audiograms = new FakeAudiogramStore();
        var profiles = new FakeEqProfileStore();
        var eqStage = new EqualizerStage(48_000);
        var service = new EqProfileService(audiograms, profiles, eqStage);

        var mine = new EqProfile
        {
            Name = "Mine",
            IsActive = true,
            Q = 3.5,
            LeftBandGainDb = [0, 0, 10, 0, 0, 0, 0, 0, 0],
            RightBandGainDb = [0, 0, 0, 0, 0, 0, 0, 0, 20],
        };
        profiles.Save(mine);   // Changed → ApplyActiveToEngine automatically

        Assert.Equal(3.5, eqStage.Equalizer.Q);
        Assert.Equal(10f, eqStage.Equalizer.GetBandGain(2));    // left louder there
        Assert.Equal(20f, eqStage.Equalizer.GetBandGain(8));    // right louder there
        Assert.Equal(0f, eqStage.Equalizer.GetBandGain(1));
    }

    // ---- Phase 5.4: the EQ boost ceiling --------------------------------------

    private sealed class FakeSettings : IAppSettings
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }
        public Guid? EverydaySceneProfileId { get; set; }
        public Guid? PartySceneProfileId { get; set; }
        public float AmbientSensitivityOffsetDb { get; set; }
        public int LastVolumePercent { get; set; } = 100;
        public int MaxVolumePercent { get; set; } = 1500;
        public float MaxEqBoostDb { get; set; } = 40f;
        public bool CompressionEnabled { get; set; } = true;
        public bool HowlGuardEnabled { get; set; } = true;
        public bool HowlAutoDuckEnabled { get; set; } = true;
        public bool LimiterEnabled { get; set; } = true;
        public AudioInputMode LastInputMode { get; set; }
        public bool AllowPhoneMic { get; set; }   // interface member; tests default to off
    }

    private static EqProfile BoostProfile() => new()
    {
        Name = "Boosty",
        IsActive = true,
        Source = EqProfileSource.User,
        LeftBandGainDb = [30, -10, 0, 0, 0, 0, 0, 0, 0],
        RightBandGainDb = [30, -10, 0, 0, 0, 0, 0, 0, 0],
    };

    [Fact]
    public void The_boost_ceiling_clamps_boosts_but_never_cuts()
    {
        var audiograms = new FakeAudiogramStore();
        var profiles = new FakeEqProfileStore();
        var eqStage = new EqualizerStage(48_000);
        var settings = new FakeSettings { MaxEqBoostDb = 12f };
        var service = new EqProfileService(audiograms, profiles, eqStage, settings);
        profiles.Save(BoostProfile());

        service.ApplyActiveToEngine();

        Assert.Equal(12f, eqStage.Equalizer.GetBandGain(0));   // +30 asked, +12 delivered
        Assert.Equal(-10f, eqStage.Equalizer.GetBandGain(1));  // the dip is untouched
        Assert.Equal(0f, eqStage.Equalizer.GetBandGain(2));    // flat stays flat
    }

    [Fact]
    public void Without_settings_the_profile_reaches_the_engine_verbatim()
    {
        var audiograms = new FakeAudiogramStore();
        var profiles = new FakeEqProfileStore();
        var eqStage = new EqualizerStage(48_000);
        var service = new EqProfileService(audiograms, profiles, eqStage);
        profiles.Save(BoostProfile());

        service.ApplyActiveToEngine();

        Assert.Equal(30f, eqStage.Equalizer.GetBandGain(0));   // tests / headless keep full range
    }

    [Fact]
    public void The_ceiling_is_read_live_so_lowering_it_reapplies_on_the_next_push()
    {
        var audiograms = new FakeAudiogramStore();
        var profiles = new FakeEqProfileStore();
        var eqStage = new EqualizerStage(48_000);
        var settings = new FakeSettings();
        var service = new EqProfileService(audiograms, profiles, eqStage, settings);
        profiles.Save(BoostProfile());

        service.ApplyActiveToEngine();
        Assert.Equal(30f, eqStage.Equalizer.GetBandGain(0));   // default ceiling: full boost

        settings.MaxEqBoostDb = 12f;
        service.ApplyActiveToEngine();   // Settings' slider re-applies right away
        Assert.Equal(12f, eqStage.Equalizer.GetBandGain(0));
    }

    [Fact]
    public void The_autos_regenerate_under_the_boost_ceiling()
    {
        // Patch 30: generation-time clamping. The stored autos must never
        // carry a boost the engine would clamp away — what the editor shows
        // is what plays. The worked-example worst curve reaches +38 dB; under
        // a 14 dB ceiling every boost lands there, dips ride through, and the
        // ceiling is read live the same way the engine clamp reads it.
        var audiograms = new FakeAudiogramStore
        {
            Patient = Make(PatientLeftDb, PatientRightDb),
        };
        var profiles = new FakeEqProfileStore();
        var settings = new FakeSettings { MaxEqBoostDb = 14f };
        var service = new EqProfileService(audiograms, profiles, settings: settings);

        service.RegenerateAutos();

        EqProfile everyday = profiles.Profiles.Single(p => p.Name == EqProfileService.EverydayAutoName);
        Assert.Equal(new[] { 13, 14, 14, 14, 14, 14, 14, 14, 14 }, everyday.LeftBandGainDb);
        Assert.Equal(new[] { 13, 14, 14, 14, 14, 14, 14, 14, 14 }, everyday.RightBandGainDb);
        Assert.Equal(new[] { 4, 7, 7, 14, 14, 14, 14, 14, 14 },
                     profiles.Profiles.Single(p => p.Name == EqProfileService.PartyAutoName).LeftBandGainDb);
    }
}