// tests/Echo.Core.Tests/SettingsScenePickerTests.cs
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
/// Patch 16: the Settings page's scene pickers (SettingsScenePickerTests). Every profile is listed,
/// the generated "-auto" pair is selected by default, choosing a user
/// profile as the quiet/loud scene persists the assignment, and the pickers
/// rebuild whenever the profile store changes.
/// </summary>
public sealed class SettingsScenePickerTests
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
        public Guid? EverydaySceneProfileId { get; set; }
        public Guid? PartySceneProfileId { get; set; }
        // Phase 5.4 members — plain settable properties; defaults match the store.
        public float AmbientSensitivityOffsetDb { get; set; }
        public int LastVolumePercent { get; set; } = 100;
        public int MaxVolumePercent { get; set; } = 3000;
        public float MaxEqBoostDb { get; set; } = 40f;
        public bool CompressionEnabled { get; set; } = true;
        public bool HowlGuardEnabled { get; set; } = true;
        public bool HowlAutoDuckEnabled { get; set; } = true;
        public bool LimiterEnabled { get; set; } = true;
        public AudioInputMode LastInputMode { get; set; }
        public bool AllowPhoneMic { get; set; }   // interface member; tests default to off
    }

    private sealed class Harness
    {
        public FakeAudiogramStore Audiograms { get; } = new();
        public FakeEqProfileStore Profiles { get; } = new();
        public FakeViewOptions Options { get; } = new();
        public EqProfileService EqService { get; }
        public AmbientAutoSwitchService Ambient { get; }
        public SettingsViewModel Settings { get; }

        public Harness()
        {
            EqService = new EqProfileService(Audiograms, Profiles);
            EqService.Initialize();   // seeds Everyday/Party autos
            Ambient = new AmbientAutoSwitchService(Profiles, Options, EqService);
            Ambient.Initialize();
            Settings = new SettingsViewModel(Options, eqService: EqService,
                ambient: Ambient, profileStore: Profiles);
        }
    }

    [Fact]
    public void Scene_pickers_list_every_profile_and_default_to_the_generated_autos()
    {
        var h = new Harness();

        Assert.True(h.Settings.HasScenePickers);
        Assert.Equal(2, h.Settings.SceneProfiles!.Count);
        Assert.Equal(EqProfileService.EverydayAutoName, h.Settings.SelectedQuietProfile?.Name);
        Assert.Equal(EqProfileService.PartyAutoName, h.Settings.SelectedLoudProfile?.Name);
    }

    [Fact]
    public void Choosing_a_user_profile_as_the_quiet_scene_persists_it()
    {
        var h = new Harness();
        var calm = new EqProfile { Name = "Calm", Source = EqProfileSource.User };
        h.Profiles.Save(calm);

        EqProfileItemViewModel? row = h.Settings.SceneProfiles!.First(p => p.Name == "Calm");
        h.Settings.SelectedQuietProfile = row;

        Assert.Equal(calm.Id, h.Options.EverydaySceneProfileId);    // persisted…
        Assert.Equal(calm.Id, h.Ambient.ResolveTarget(AmbientScene.Quiet)?.Id);   // …and the service follows
        Assert.Equal(EqProfileService.PartyAutoName, h.Settings.SelectedLoudProfile?.Name);   // loud untouched
    }

    [Fact]
    public void Choosing_the_loud_scene_persists_it_and_flips_back_cleanly()
    {
        var h = new Harness();
        var stage = new EqProfile { Name = "Stage", Source = EqProfileSource.User };
        h.Profiles.Save(stage);

        EqProfileItemViewModel? row = h.Settings.SceneProfiles!.First(p => p.Name == "Stage");
        h.Settings.SelectedLoudProfile = row;
        Assert.Equal(stage.Id, h.Options.PartySceneProfileId);

        // Back to the generated auto: the assignment clears (null = "-auto").
        EqProfileItemViewModel? partyRow = h.Settings.SceneProfiles!.First(p => p.Name == EqProfileService.PartyAutoName);
        h.Settings.SelectedLoudProfile = partyRow;
        Assert.Null(h.Options.PartySceneProfileId);
        Assert.Equal(EqProfileService.PartyAutoName, h.Ambient.ResolveTarget(AmbientScene.Loud)?.Name);
    }

    [Fact]
    public void The_pickers_rebuild_when_the_store_changes()
    {
        var h = new Harness();
        h.Profiles.Save(new EqProfile { Name = "Party tuned", Source = EqProfileSource.User });

        Assert.Equal(3, h.Settings.SceneProfiles!.Count);
        Assert.Contains(h.Settings.SceneProfiles, p => p.Name == "Party tuned");
        // selections survive the rebuild, still pointing at the generated autos
        Assert.Equal(EqProfileService.EverydayAutoName, h.Settings.SelectedQuietProfile?.Name);
    }

    [Fact]
    public void Without_the_ambient_service_the_pickers_stay_hidden()
    {
        var settings = new SettingsViewModel(new FakeViewOptions(),
            profileStore: new FakeEqProfileStore());
        Assert.False(settings.HasScenePickers);
        Assert.Empty(settings.SceneProfiles!);   // nothing selected without the service
    }
}
