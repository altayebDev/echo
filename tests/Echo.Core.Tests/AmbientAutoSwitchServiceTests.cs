// tests/Echo.Core.Tests/AmbientAutoSwitchServiceTests.cs
using System;
using System.Collections.Generic;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Navigation;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// Phase 5.1 decision half, end-to-end over fakes: classifier audio in →
/// profile activation out. Covers the two scene mappings, the opt-in flag,
/// self-healing of deleted autos, the manual-override rule, the editor
/// preview guard, and the Home/Settings surfaces that mirror the state.
/// </summary>
public sealed class AmbientAutoSwitchServiceTests
{
    private sealed class FakeAudiogramStore : IAudiogramStore
    {
        public Audiogram Patient { get; set; } = Audiogram.Seed(AudiogramKind.Patient);
        public Audiogram Normal { get; set; } = Audiogram.Seed(AudiogramKind.Normal);

        public Audiogram Load(AudiogramKind kind) => kind == AudiogramKind.Patient ? Patient : Normal;

        public void Save(Audiogram audiogram)
        {
            if (audiogram.Kind == AudiogramKind.Patient) Patient = audiogram;
            else Normal = audiogram;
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

    private sealed class FakeViewOptions : IViewOptions
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }
    }

    private sealed class FakeEditingWindow : IEditingWindow
    {
        public bool CanEditNormal => false;
        public DateTimeOffset? UntilUtc => null;
        public void EnableFor(TimeSpan duration) { }
        public void Disable() { }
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
        public EqEditorViewModel? Editor { get; }

        /// <summary><paramref name="editorFactory"/> lets a test build the EQ
        /// editor (needing the harness's own service/store) before the auto
        /// switch service exists — the preview-guard scenario. Exactly one
        /// service is created either way, so only one decider reacts.</summary>
        public Harness(Func<EqProfileService, FakeEqProfileStore, EqEditorViewModel?>? editorFactory = null)
        {
            EqService = new EqProfileService(Audiograms, Profiles);
            EqService.Initialize();   // seeds Everyday/Party autos, Everyday active
            Classifier = new AmbientClassifierStage(48_000,
                chunkMs: AmbientClassifierStage.ChunkMs, dwellMs: 300,
                enterLoudDb: AmbientClassifierStage.EnterLoudDb,
                exitLoudDb: AmbientClassifierStage.ExitLoudDb);

            Editor = editorFactory?.Invoke(EqService, Profiles);
            Service = new AmbientAutoSwitchService(Profiles, Options, EqService, Classifier, Editor);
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

    // ---- the editor preview guard ------------------------------------------------

    [Fact]
    public void A_pending_scene_switch_applies_when_the_preview_releases()
    {
        var h = new Harness((eqService, profiles) =>
        {
            var settings = new SettingsViewModel(new FakeEditingWindow(), new FakeViewOptions());
            return new EqEditorViewModel(profiles, new NavigationService(), eqService, settings);
        });
        h.Options.AmbientAutoSwitchEnabled = true;   // IsEnabled reads through at decision time

        h.Editor!.IsPreviewing = true;   // the editor holds the engine
        Feed(h.Classifier, -10, 1.7);    // loud scene arrives mid-preview
        Assert.Equal(EqProfileService.EverydayAutoName, h.Active?.Name);   // not stomped

        h.Editor.IsPreviewing = false;   // hands the sound back
        Assert.Equal(EqProfileService.PartyAutoName, h.Active?.Name);      // parked switch applies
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
        var settings = new SettingsViewModel(new FakeEditingWindow(), h.Options, ambient: h.Service);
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
