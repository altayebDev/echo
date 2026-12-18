// tests/Echo.Core.Tests/AmbientAutoSwitchServiceTests.cs
using System;
using System.Collections.Generic;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// Phase 5.1 decision half, end-to-end over fakes: classifier audio in →
/// profile activation out. Covers the two scene mappings, the opt-in flag,
/// self-healing of deleted autos, the manual-override rule, the preview
/// guard (via the dependency-free gate the editor writes), and the
/// Home/Settings surfaces that mirror the state.
/// </summary>
public sealed class AmbientAutoSwitchServiceTests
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

        public event EventHandler? Changed;

        public IReadOnlyList<EqProfile> LoadAll() => Profiles.ToList();

        public void Save(EqProfile profile)
        {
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

    private sealed class FakeViewOptions : IAppSettings
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }
        public Guid? EverydaySceneProfileId { get; set; }   // interface member; tests default to null
        public Guid? PartySceneProfileId { get; set; }
        // Phase 5.4 members — plain settable properties; defaults match the store.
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

    private sealed class FakeEngine : IAudioEngine
    {
        private EngineState _state = EngineState.Stopped;
        public EngineState State => _state;
        public PipelineMetrics Metrics => new(0, 0, 0);
        public Exception? LastError => null;
        public event EventHandler? StateChanged;

        public void Start()
        {
            _state = EngineState.Running;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Stop()
        {
            _state = EngineState.Stopped;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Feeds real audio to the classifier exactly like the pipeline
    /// would (480-frame bursts): <paramref name="seconds"/> of sine at the
    /// given dBFS level.</summary>
    private static void Feed(AmbientClassifierStage classifier, double levelDb, double seconds)
    {
        const int sampleRate = 48_000;
        const int burst = 480;
        int totalFrames = (int)(sampleRate * seconds);
        var buffer = new short[burst];

        double amplitude = Math.Pow(10, levelDb / 20.0) * Math.Sqrt(2);
        for (int offset = 0; offset + burst <= totalFrames; offset += burst)
        {
            for (int i = 0; i < burst; i++)
            {
                double t = (offset + i) / (double)sampleRate;
                buffer[i] = (short)Math.Round(amplitude * 32768 * Math.Sin(2 * Math.PI * 440 * t));
            }

            classifier.Process(buffer, burst);
        }
    }

    private sealed class Harness
    {
        public FakeAudiogramStore Audiograms { get; } = new();
        public FakeEqProfileStore Profiles { get; } = new();
        public FakeViewOptions Options { get; } = new();
        public EqProfileService EqService { get; }
        public AmbientClassifierStage Classifier { get; }
        public AmbientAutoSwitchService Service { get; }
        public EqPreviewGate Gate { get; } = new();

        public Harness()
        {
            EqService = new EqProfileService(Audiograms, Profiles);
            EqService.Initialize();   // seeds Everyday/Party autos, Everyday active
            Classifier = new AmbientClassifierStage(48_000,
                chunkMs: AmbientClassifierStage.ChunkMs, dwellMs: 300,
                enterLoudDb: AmbientClassifierStage.EnterLoudDb,
                exitLoudDb: AmbientClassifierStage.ExitLoudDb);

            Service = new AmbientAutoSwitchService(Profiles, Options, EqService, Classifier, Gate);
            Service.Initialize();
        }

        public EqProfile? Active => Profiles.Profiles.FirstOrDefault(p => p.IsActive);
    }

    // ---- scene → profile mapping --------------------------------------------

    [Fact]
    public void A_loud_scene_activates_the_party_auto()
    {
        var h = new Harness { Options = { AmbientAutoSwitchEnabled = true } };
        // (options set before Initialize is fine — IsEnabled reads through)

        Feed(h.Classifier, -10, 1.7);   // loud, past warm-up + dwell

        Assert.Equal(EqProfileService.PartyAutoName, h.Active?.Name);
    }

    [Fact]
    public void A_quiet_scene_activates_the_everyday_auto()
    {
        var h = new Harness { Options = { AmbientAutoSwitchEnabled = true } };

        Feed(h.Classifier, -10, 1.7);   // → Loud → Party
        Feed(h.Classifier, -50, 1.7);   // → Quiet → Everyday

        Assert.Equal(EqProfileService.EverydayAutoName, h.Active?.Name);
    }

    [Fact]
    public void A_disabled_service_never_switches()
    {
        var h = new Harness();          // flag stays false (the default)

        Feed(h.Classifier, -10, 1.7);

        Assert.False(h.Service.IsEnabled);
        Assert.Equal(EqProfileService.EverydayAutoName, h.Active?.Name);   // seed state untouched
    }

    [Fact]
    public void The_enabled_flag_persists_through_the_view_options()
    {
        var h = new Harness();

        h.Service.IsEnabled = true;
        Assert.True(h.Options.AmbientAutoSwitchEnabled);

        h.Service.IsEnabled = false;
        Assert.False(h.Options.AmbientAutoSwitchEnabled);
    }

    // ---- self-healing ---------------------------------------------------------

    [Fact]
    public void A_deleted_party_auto_is_recreated_then_activated()
    {
        var h = new Harness { Options = { AmbientAutoSwitchEnabled = true } };

        Guid partyId = h.Profiles.Profiles.Single(p => p.Name == EqProfileService.PartyAutoName).Id;
        h.Profiles.Delete(partyId);

        Feed(h.Classifier, -10, 1.7);

        EqProfile? party = h.Profiles.Profiles.FirstOrDefault(p => p.Name == EqProfileService.PartyAutoName);
        Assert.NotNull(party);               // regenerated — derived data always can
        Assert.True(party.IsActive);
    }

    // ---- the manual-override rule ----------------------------------------------

    [Fact]
    public void Activating_a_user_profile_disables_auto_switching_for_good()
    {
        var h = new Harness { Options = { AmbientAutoSwitchEnabled = true } };

        h.Profiles.Save(new EqProfile { Name = "Mine", IsActive = true, Source = EqProfileSource.User });
        Assert.False(h.Service.IsEnabled);                        // rule 1: manual wins
        Assert.False(h.Options.AmbientAutoSwitchEnabled);         // persisted

        Feed(h.Classifier, -10, 1.7);                             // loud scene afterwards

        Assert.Equal("Mine", h.Active?.Name);                     // the app never overrides
    }

    [Fact]
    public void Hand_activating_an_auto_profile_keeps_auto_switching_on()
    {
        var h = new Harness { Options = { AmbientAutoSwitchEnabled = true } };

        // Hand-pick the Party auto (the EQ page's "set active" on an auto row).
        EqProfile party = h.Profiles.Profiles.Single(p => p.Name == EqProfileService.PartyAutoName);
        party.IsActive = true;
        h.Profiles.Save(party);

        Assert.True(h.Service.IsEnabled);   // autos are the app's own sound choices

        Feed(h.Classifier, -10, 1.7);       // scene Quiet→Loud: the mapping still runs
        Assert.Equal(EqProfileService.PartyAutoName, h.Active?.Name);

        Feed(h.Classifier, -50, 1.7);       // scene Loud→Quiet: switching keeps working
        Assert.Equal(EqProfileService.EverydayAutoName, h.Active?.Name);
        Assert.True(h.Service.IsEnabled);
    }

    // ---- the preview guard -------------------------------------------------------

    [Fact]
    public void A_pending_scene_switch_applies_when_the_preview_releases()
    {
        var h = new Harness();
        h.Options.AmbientAutoSwitchEnabled = true;   // IsEnabled reads through at decision time

        h.Gate.IsPreviewing = true;      // the editor holds the engine
        Feed(h.Classifier, -10, 1.7);    // loud scene arrives mid-preview
        Assert.Equal(EqProfileService.EverydayAutoName, h.Active?.Name);   // not stomped

        h.Gate.IsPreviewing = false;     // hands the sound back
        Assert.Equal(EqProfileService.PartyAutoName, h.Active?.Name);      // parked switch applies
    }

    // ---- scene assignments (Patch 16) ----------------------------------------

    [Fact]
    public void An_assigned_user_profile_is_the_quiet_target_and_stays_enabled()
    {
        var h = new Harness { Options = { AmbientAutoSwitchEnabled = true } };
        var calm = new EqProfile { Name = "Calm", Source = EqProfileSource.User };
        h.Profiles.Save(calm);
        h.Service.QuietProfileId = calm.Id;      // Settings: "Quiet scene → Calm"

        calm.IsActive = true;
        h.Profiles.Save(calm);                   // manual activation of the assigned target

        Assert.True(h.Service.IsEnabled);        // it IS the quiet scene's sound — no override

        Feed(h.Classifier, -10, 1.7);            // loud → the Party auto still applies
        Assert.Equal(EqProfileService.PartyAutoName, h.Active?.Name);

        Feed(h.Classifier, -50, 1.7);            // quiet → back to the user's Calm
        Assert.Equal("Calm", h.Active?.Name);
    }

    [Fact]
    public void An_assigned_loud_user_profile_is_the_loud_target()
    {
        var h = new Harness { Options = { AmbientAutoSwitchEnabled = true } };
        var stage = new EqProfile { Name = "Stage", Source = EqProfileSource.User };
        h.Profiles.Save(stage);
        h.Service.LoudProfileId = stage.Id;

        Feed(h.Classifier, -10, 1.7);            // loud scene → the user's Stage profile

        Assert.Equal("Stage", h.Active?.Name);
        Assert.True(h.Service.IsEnabled);
    }

    [Fact]
    public void A_dangling_assignment_falls_back_to_the_named_auto()
    {
        var h = new Harness { Options = { AmbientAutoSwitchEnabled = true } };
        var temp = new EqProfile { Name = "Temp", Source = EqProfileSource.User };
        h.Profiles.Save(temp);
        h.Service.QuietProfileId = temp.Id;
        h.Profiles.Delete(temp.Id);              // the assigned profile is gone

        Feed(h.Classifier, -10, 1.7);            // loud → Party
        Feed(h.Classifier, -50, 1.7);            // quiet → Everyday -auto (the fallback)

        Assert.Equal(EqProfileService.EverydayAutoName, h.Active?.Name);
    }

    [Fact]
    public void The_scene_assignments_persist_through_the_view_options()
    {
        var h = new Harness();
        Guid id = Guid.NewGuid();

        h.Service.QuietProfileId = id;
        Assert.Equal(id, h.Options.EverydaySceneProfileId);   // survives a restart

        h.Service.QuietProfileId = null;
        Assert.Null(h.Options.EverydaySceneProfileId);

        h.Service.LoudProfileId = id;
        Assert.Equal(id, h.Options.PartySceneProfileId);
    }

    [Fact]
    public void Activating_an_unassigned_user_profile_still_disables_auto_switching()
    {
        var h = new Harness { Options = { AmbientAutoSwitchEnabled = true } };

        // "Mine" is not the quiet or the loud target — a deliberate hand
        // choice the app must never override.
        h.Profiles.Save(new EqProfile { Name = "Mine", IsActive = true, Source = EqProfileSource.User });

        Assert.False(h.Service.IsEnabled);
        Assert.False(h.Options.AmbientAutoSwitchEnabled);     // persisted
    }

    // ---- the UI mirrors ------------------------------------------------------------

    [Fact]
    public void The_home_chip_tracks_scene_and_profile_while_running()
    {
        var h = new Harness { Options = { AmbientAutoSwitchEnabled = true } };
        var engine = new FakeEngine();
        var home = new HomeViewModel(engine, gainStage: null, ambient: h.Service);

        engine.Start();
        Assert.Contains("quiet", home.AmbientStatus);
        Assert.Contains(EqProfileService.EverydayAutoName, home.AmbientStatus);

        Feed(h.Classifier, -10, 1.7);    // scene flips → chip follows
        Assert.Contains("loud", home.AmbientStatus);
        Assert.Contains(EqProfileService.PartyAutoName, home.AmbientStatus);

        engine.Stop();
        Assert.Equal("", home.AmbientStatus);   // hidden while stopped
    }

    [Fact]
    public void The_home_chip_hides_when_auto_switching_is_off()
    {
        var h = new Harness();           // disabled
        var engine = new FakeEngine();
        var home = new HomeViewModel(engine, gainStage: null, ambient: h.Service);

        engine.Start();
        Assert.Equal("", home.AmbientStatus);

        h.Service.IsEnabled = true;      // turning it on lights the chip up
        Assert.Contains("quiet", home.AmbientStatus);
    }

    [Fact]
    public void The_settings_toggle_flips_and_persists()
    {
        var h = new Harness();
        var settings = new SettingsViewModel(h.Options, ambient: h.Service);
        Assert.False(settings.AmbientAutoSwitch);

        settings.ToggleAmbientAutoCommand.Execute(null);

        Assert.True(settings.AmbientAutoSwitch);
        Assert.True(h.Options.AmbientAutoSwitchEnabled);   // survives a restart
        Assert.Contains("Quiet environment", settings.AmbientNote);

        settings.ToggleAmbientAutoCommand.Execute(null);
        Assert.False(settings.AmbientAutoSwitch);
        Assert.Contains("Off", settings.AmbientNote);
    }
}
