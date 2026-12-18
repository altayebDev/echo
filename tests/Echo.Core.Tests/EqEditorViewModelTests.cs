// tests/Echo.Core.Tests/EqEditorViewModelTests.cs
using System;
using System.IO;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Audio;
using Echo.Core.Audio.Dsp;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Navigation;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// The EQ editor rules: load mirrors the profile, the ear sub-pages edit
/// separate arrays, autos are read-only, saving a new profile commits
/// directly, saving an existing user profile asks overwrite-or-copy, the
/// preview obeys the running-engine/headset guard, and leaving the editor —
/// by save, discard or navigation — hands the sound back to the active
/// profile.
/// </summary>
public sealed class EqEditorViewModelTests
{
    private static readonly int[] StandardBandHz = { 250, 500, 1000, 2000, 4000, 6000, 8000 };

    private sealed class FakeEngine : IAudioEngine
    {
        public EngineState State { get; set; } = EngineState.Stopped;
        public PipelineMetrics Metrics => new(0, 0, 0);
        public Exception? LastError => null;
#pragma warning disable CS0067 // required by IAudioEngine; the fake never raises it
        public event EventHandler? StateChanged;
#pragma warning restore CS0067
        public void Start() { }
        public void Stop() { }
    }

    private sealed class FakeHeadset : IHeadsetMonitor
    {
        public bool Connected { get; set; } = true;
        public bool IsHeadsetConnected => Connected;
    }

    private sealed class FakeViewOptions : IAppSettings
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }   // interface member; tests default to false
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

    /// <summary>One temp directory shared by the audiogram store, the profile
    /// store and the service — the real wiring shape, only the files are fake.</summary>
    private sealed class Fixture
    {
        public NavigationService Nav { get; } = new();
        public FakeEngine Engine { get; } = new();
        public FakeHeadset Headset { get; } = new();
        public EqualizerStage EqStage { get; } = new(48_000);
        public JsonAudiogramStore Audiograms { get; }
        public JsonEqProfileStore Profiles { get; }
        public EqProfileService Service { get; }
        public EqEditorViewModel Editor { get; }
        public EqPreviewGate Gate { get; } = new();

        public Fixture(bool showExtended = false)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"echo-eq-editor-{Guid.NewGuid():N}");
            Audiograms = new JsonAudiogramStore(dir);
            Profiles = new JsonEqProfileStore(dir);
            Service = new EqProfileService(Audiograms, Profiles, EqStage);
            var settings = new SettingsViewModel(new FakeViewOptions
            {
                ShowExtendedFrequencies = showExtended,
            });
            Editor = new EqEditorViewModel(Profiles, Nav, Service, settings,
                Engine, EqStage, Headset, Gate);
        }

        /// <summary>Seeds a landing page so GoBack has somewhere to return to.</summary>
        public void SeedLandingPage() => Nav.NavigateTo(new HomeViewModel(Engine));
    }

    private static EqProfile SampleUser() => new()
    {
        Name = "Daily",
        IsActive = true,                    // it is the profile the engine plays
        Source = EqProfileSource.User,
        Q = 2.0,
        LeftBandGainDb = [1, 2, 3, 4, 5, 6, 7, 8, 9],
        RightBandGainDb = [9, 8, 7, 6, 5, 4, 3, 2, 1],
    };

    [Fact]
    public void Load_mirrors_the_profile_and_shows_the_standard_bands()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);

        Assert.Equal("Daily", fx.Editor.Name);
        Assert.Equal(2.0, fx.Editor.Q);
        Assert.False(fx.Editor.IsReadOnly);
        Assert.False(fx.Editor.IsRightEar);            // left sub-page first
        Assert.Equal(7, fx.Editor.Bands.Count);        // 125 Hz / 3 kHz hidden
        Assert.Equal(StandardBandHz, fx.Editor.Bands.Select(b => b.Hz));
        Assert.Equal(2.0, fx.Editor.Bands.Single(b => b.Band == 1).GainDb);   // left 250 Hz = 2
    }

    [Fact]
    public void Preview_hold_and_release_are_mirrored_into_the_gate()
    {
        var fx = new Fixture();
        fx.Engine.State = EngineState.Running;    // the preview guard needs live audio
        fx.Editor.Load(SampleUser(), isNew: false);

        Assert.False(fx.Gate.IsPreviewing);

        fx.Editor.TogglePreviewCommand.Execute(null);   // start previewing
        Assert.True(fx.Editor.IsPreviewing);
        Assert.True(fx.Gate.IsPreviewing);        // the ambient service sees the hold

        fx.Editor.TogglePreviewCommand.Execute(null);   // release
        Assert.False(fx.Editor.IsPreviewing);
        Assert.False(fx.Gate.IsPreviewing);       // parked scene switches may apply again
    }

    [Fact]
    public void Show_extended_preference_reveals_all_nine_bands()
    {
        var fx = new Fixture(showExtended: true);
        fx.Editor.Load(SampleUser(), isNew: false);

        Assert.Equal(9, fx.Editor.Bands.Count);
        Assert.Equal(125, fx.Editor.Bands[0].Hz);
        Assert.Contains(fx.Editor.Bands, b => b.Hz == 3000);
    }

    [Fact]
    public void Ear_switch_reads_the_other_ear_and_writes_only_that_ear()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);

        EqBandViewModel band = fx.Editor.Bands.Single(b => b.Band == 1);   // 250 Hz
        Assert.Equal(2.0, band.GainDb);        // left value

        fx.Editor.SwitchRightCommand.Execute(null);
        Assert.Equal(8.0, band.GainDb);        // now mirrors the right array

        band.GainDb = 15;                      // edit writes ONLY the right ear
        Assert.Equal(15, fx.Editor.Bands.Single(b => b.Band == 1).GainDb);  // right 250 Hz edited
        Assert.Equal(7, fx.Editor.Bands.Single(b => b.Band == 2).GainDb);   // right 500 Hz untouched
        fx.Editor.SwitchLeftCommand.Execute(null);
        Assert.Equal(2.0, fx.Editor.Bands.Single(b => b.Band == 1).GainDb); // left 250 Hz untouched
        Assert.Equal(3, fx.Editor.Bands.Single(b => b.Band == 2).GainDb);   // left 500 Hz untouched
    }

    [Fact]
    public void Autos_open_read_only_and_cannot_save()
    {
        var fx = new Fixture();
        var auto = new EqProfile
        {
            Name = EqProfileService.EverydayAutoName,
            Source = EqProfileSource.Auto,
            LeftBandGainDb = [1, 2, 3, 4, 5, 6, 7, 8, 9],
            RightBandGainDb = [1, 2, 3, 4, 5, 6, 7, 8, 9],
        };

        fx.Editor.Load(auto, isNew: false);

        Assert.True(fx.Editor.IsReadOnly);
        Assert.False(fx.Editor.IsUserEditable);
        Assert.NotEmpty(fx.Editor.ReadOnlyNote);

        // Save executes but is a no-op on autos: no prompt, no store write.
        fx.Editor.SaveCommand.Execute(null);
        Assert.False(fx.Editor.SavePromptVisible);
        Assert.Empty(fx.Profiles.LoadAll());
        Assert.False(fx.Editor.IsDirty);       // nothing editable → never "dirty"
    }

    [Fact]
    public void A_new_profile_saves_directly_and_lands_in_the_store()
    {
        var fx = new Fixture();
        fx.SeedLandingPage();
        fx.Editor.Load(new EqProfile { Name = "" }, isNew: true);
        fx.Editor.Name = "Stage";
        fx.Editor.Bands.Single(b => b.Band == 1).GainDb = 7;

        fx.Editor.SaveCommand.Execute(null);

        EqProfile stored = Assert.Single(fx.Profiles.LoadAll());
        Assert.Equal("Stage", stored.Name);
        Assert.Equal(EqProfileSource.User, stored.Source);
        Assert.Equal(7, stored.LeftBandGainDb[1]);
        Assert.False(stored.IsActive);         // a new profile never steals the active spot
        Assert.True(fx.Nav.Current is HomeViewModel);   // save navigates back
    }

    [Fact]
    public void Existing_user_profile_save_asks_overwrite_or_copy()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);
        fx.Editor.Bands.Single(b => b.Band == 1).GainDb = 12;   // dirty the left 250 Hz

        fx.Editor.SaveCommand.Execute(null);

        Assert.True(fx.Editor.SavePromptVisible);               // the inline question
        Assert.Equal("Daily copy", fx.Editor.SaveCopyName);
    }

    [Fact]
    public void Save_as_copy_stores_a_new_user_profile_and_keeps_the_original()
    {
        var fx = new Fixture();
        fx.SeedLandingPage();
        EqProfile original = SampleUser();
        fx.Profiles.Save(original);

        fx.Editor.Load(original, isNew: false);
        fx.Editor.Bands.Single(b => b.Band == 1).GainDb = 12;
        fx.Editor.SaveCommand.Execute(null);
        fx.Editor.SaveAsCopyCommand.Execute(null);

        Assert.Equal(2, fx.Profiles.LoadAll().Count);
        EqProfile copy = fx.Profiles.LoadAll().Single(p => p.Id != original.Id);
        Assert.Equal("Daily copy", copy.Name);
        Assert.False(copy.IsActive);
        Assert.Equal(12, copy.LeftBandGainDb[1]);
        Assert.Equal(2, fx.Profiles.LoadAll().Single(p => p.Id == original.Id).LeftBandGainDb[1]);
        Assert.True(fx.Nav.Current is HomeViewModel);           // save navigates back
    }

    [Fact]
    public void Overwrite_updates_the_existing_profile_in_place()
    {
        var fx = new Fixture();
        fx.SeedLandingPage();
        EqProfile original = SampleUser();
        fx.Profiles.Save(original);

        fx.Editor.Load(original, isNew: false);
        fx.Editor.Bands.Single(b => b.Band == 1).GainDb = 12;
        fx.Editor.SaveCommand.Execute(null);
        fx.Editor.OverwriteCommand.Execute(null);

        EqProfile stored = Assert.Single(fx.Profiles.LoadAll());
        Assert.Equal(original.Id, stored.Id);
        Assert.Equal(12, stored.LeftBandGainDb[1]);
        Assert.True(fx.Nav.Current is HomeViewModel);
    }

    [Fact]
    public void A_nameless_new_profile_is_rejected_with_a_message()
    {
        var fx = new Fixture();
        fx.Editor.Load(new EqProfile { Name = "" }, isNew: true);

        fx.Editor.SaveCommand.Execute(null);

        Assert.Equal("Give the profile a name first.", fx.Editor.SaveMessage);
        Assert.False(fx.Editor.SavePromptVisible);
    }

    [Fact]
    public void A_new_profile_can_save_directly_as_the_active_profile()
    {
        var fx = new Fixture();
        fx.SeedLandingPage();
        fx.Profiles.Save(SampleUser());               // "Daily" is currently active

        fx.Editor.Load(new EqProfile { Name = "" }, isNew: true);
        Assert.False(fx.Editor.ActivateOnSave);       // new profiles start off
        fx.Editor.Name = "0db changes";
        fx.Editor.ActivateOnSave = true;              // the Patch 16 toggle
        fx.Editor.SaveCommand.Execute(null);

        EqProfile stored = fx.Profiles.LoadAll().Single(p => p.Name == "0db changes");
        Assert.True(stored.IsActive);                 // the pipeline plays it now
        Assert.False(fx.Profiles.LoadAll().Single(p => p.Name == "Daily").IsActive);   // stepped down
        Assert.True(fx.Nav.Current is HomeViewModel);
    }

    [Fact]
    public void Saving_an_inactive_profile_without_the_toggle_leaves_the_active_spot()
    {
        var fx = new Fixture();
        fx.SeedLandingPage();
        fx.Profiles.Save(SampleUser());               // active
        fx.Profiles.Save(new EqProfile { Name = "Other", Source = EqProfileSource.User });

        fx.Editor.Load(fx.Profiles.LoadAll().Single(p => p.Name == "Other"), isNew: false);
        Assert.False(fx.Editor.ActivateOnSave);       // mirrors the stored state
        fx.Editor.Bands.Single(b => b.Band == 1).GainDb = 5;
        fx.Editor.SaveCommand.Execute(null);
        fx.Editor.OverwriteCommand.Execute(null);

        Assert.False(fx.Profiles.LoadAll().Single(p => p.Name == "Other").IsActive);
        Assert.True(fx.Profiles.LoadAll().Single(p => p.Name == "Daily").IsActive);    // untouched
    }

    [Fact]
    public void Steppers_move_one_whole_db_and_clamp_at_the_engine_limits()
    {
        int written = 0;
        var band = new EqBandViewModel(1, 250, isExtended: false, () => written, v => written = (int)v);

        band.StepUpCommand.Execute(null);
        Assert.Equal(1, band.GainDb);
        Assert.Equal(1, written);                     // the edit reached the editor's array

        band.StepDownCommand.Execute(null);
        band.StepDownCommand.Execute(null);
        Assert.Equal(-1, band.GainDb);
        Assert.Equal(-1, written);

        var top = new EqBandViewModel(2, 500, false,
            () => Equalizer.MaxBandGainDb, _ => { });
        top.StepUpCommand.Execute(null);
        Assert.Equal(Equalizer.MaxBandGainDb, top.GainDb);   // clamped at +40

        var bottom = new EqBandViewModel(3, 1000, false,
            () => Equalizer.MinBandGainDb, _ => { });
        bottom.StepDownCommand.Execute(null);
        Assert.Equal(Equalizer.MinBandGainDb, bottom.GainDb);   // clamped at −30
    }

    [Fact]
    public void Preview_requires_a_running_engine_then_follows_the_edited_ear()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);

        fx.Editor.TogglePreviewCommand.Execute(null);
        Assert.False(fx.Editor.IsPreviewing);
        Assert.NotEmpty(fx.Editor.PreviewBlockedMessage!);      // engine stopped → blocked

        fx.Engine.State = EngineState.Running;
        fx.Editor.TogglePreviewCommand.Execute(null);
        Assert.True(fx.Editor.IsPreviewing);
        Assert.Null(fx.Editor.PreviewBlockedMessage);

        // Editing the left ear drives the engine live.
        fx.Editor.Bands.Single(b => b.Band == 1).GainDb = 12;
        Assert.Equal(12f, fx.EqStage.Equalizer.GetBandGain(1));

        // Switching ears re-applies the whole right curve.
        fx.Editor.SwitchRightCommand.Execute(null);
        Assert.Equal(8f, fx.EqStage.Equalizer.GetBandGain(1));  // right 250 Hz
    }

    [Fact]
    public void Preview_is_blocked_without_headphones()
    {
        var fx = new Fixture();
        fx.Engine.State = EngineState.Running;
        fx.Headset.Connected = false;
        fx.Editor.Load(SampleUser(), isNew: false);

        fx.Editor.TogglePreviewCommand.Execute(null);

        Assert.False(fx.Editor.IsPreviewing);
        Assert.Contains("headphones", fx.Editor.PreviewBlockedMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0f, fx.EqStage.Equalizer.GetBandGain(1));  // engine untouched
    }

    [Fact]
    public void Navigating_away_releases_the_preview_back_to_the_active_profile()
    {
        var fx = new Fixture();
        fx.SeedLandingPage();
        fx.Profiles.Save(SampleUser());     // the active profile the engine must return to
        fx.Engine.State = EngineState.Running;

        fx.Editor.Load(fx.Profiles.LoadAll().Single(), isNew: false);
        fx.Editor.TogglePreviewCommand.Execute(null);
        fx.Editor.Bands.Single(b => b.Band == 1).GainDb = 20;   // previewing a hot edit…
        Assert.Equal(20f, fx.EqStage.Equalizer.GetBandGain(1));

        fx.Nav.NavigateTo(new HomeViewModel(fx.Engine));        // …user escapes via the drawer

        Assert.False(fx.Editor.IsPreviewing);
        Assert.Equal(8f, fx.EqStage.Equalizer.GetBandGain(1));  // active profile's WORST-ear curve restored (right 250 Hz = 8)
    }

    [Fact]
    public void Discard_via_back_keeps_the_store_and_leaves_the_page()
    {
        var fx = new Fixture();
        fx.SeedLandingPage();
        fx.Profiles.Save(SampleUser());

        fx.Editor.Load(fx.Profiles.LoadAll().Single(), isNew: false);
        fx.Editor.Bands.Single(b => b.Band == 1).GainDb = 20;
        Assert.True(fx.Editor.IsDirty);

        fx.Editor.GoBackCommand.Execute(null);
        Assert.True(fx.Editor.DiscardPromptVisible);            // the inline question first

        fx.Editor.ConfirmDiscardCommand.Execute(null);
        EqProfile stored = Assert.Single(fx.Profiles.LoadAll());
        Assert.Equal(2, stored.LeftBandGainDb[1]);              // nothing saved
        Assert.True(fx.Nav.Current is HomeViewModel);           // navigation completed
    }

    [Fact]
    public void Q_preview_applies_to_the_engine_live()
    {
        var fx = new Fixture();
        fx.Engine.State = EngineState.Running;
        fx.Editor.Load(SampleUser(), isNew: false);
        fx.Editor.TogglePreviewCommand.Execute(null);

        fx.Editor.Q = 3.5;

        Assert.Equal(3.5, fx.EqStage.Equalizer.Q);
    }

    // ---- Patch 33: copy ear to ear ----------------------------------------

    [Fact]
    public void Copy_carries_the_viewed_ear_onto_the_other()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);   // left viewed; right = [9..1]

        fx.Editor.CopyToOtherEarCommand.Execute(null);

        // The right array now holds the left ear's curve — verify through the rows.
        fx.Editor.SwitchRightCommand.Execute(null);
        Assert.Equal(2, fx.Editor.Bands.Single(b => b.Band == 1).GainDb);   // right 250 Hz = left's 2
        Assert.Equal(5, fx.Editor.Bands.Single(b => b.Band == 4).GainDb);   // right 2 kHz = left's 5
        Assert.True(fx.Editor.IsDirty);               // the copy is an edit like any other
    }

    [Fact]
    public void Copy_direction_follows_the_viewed_ear()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);
        fx.Editor.SwitchRightCommand.Execute(null);   // right viewed = [9..1]

        fx.Editor.CopyToOtherEarCommand.Execute(null);

        // The left array now holds the right ear's curve — verify through the rows.
        fx.Editor.SwitchLeftCommand.Execute(null);
        Assert.Equal(8, fx.Editor.Bands.Single(b => b.Band == 1).GainDb);   // left 250 Hz = right's 8
        Assert.Equal(7, fx.Editor.Bands.Single(b => b.Band == 2).GainDb);   // left 500 Hz = right's 7
    }

    [Fact]
    public void The_copy_button_names_its_direction_and_flips_with_the_switch()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);

        Assert.Equal("Copy left → right", fx.Editor.CopyEarButtonText);
        fx.Editor.SwitchRightCommand.Execute(null);
        Assert.Equal("Copy right → left", fx.Editor.CopyEarButtonText);
    }

    [Fact]
    public void Copy_is_refused_on_read_only_autos()
    {
        var fx = new Fixture();
        var auto = new EqProfile
        {
            Name = EqProfileService.EverydayAutoName,
            Source = EqProfileSource.Auto,
            LeftBandGainDb = [1, 2, 3, 4, 5, 6, 7, 8, 9],
            RightBandGainDb = [9, 8, 7, 6, 5, 4, 3, 2, 1],
        };
        fx.Editor.Load(auto, isNew: false);

        fx.Editor.CopyToOtherEarCommand.Execute(null);

        Assert.False(fx.Editor.IsDirty);              // nothing moved
        Assert.Null(fx.Editor.CopyNote);              // and nothing was claimed
    }

    [Fact]
    public void The_copy_note_names_what_moved_and_clears_on_ear_switch_or_reload()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);

        fx.Editor.CopyToOtherEarCommand.Execute(null);
        Assert.Equal("Left ear's band gains copied onto the right ear.", fx.Editor.CopyNote);

        fx.Editor.SwitchRightCommand.Execute(null);   // the note described the ear just left
        Assert.Null(fx.Editor.CopyNote);

        fx.Editor.CopyToOtherEarCommand.Execute(null);
        Assert.Equal("Right ear's band gains copied onto the left ear.", fx.Editor.CopyNote);

        fx.Editor.Load(SampleUser(), isNew: false);   // a reload clears it too
        Assert.Null(fx.Editor.CopyNote);
    }

    [Fact]
    public void Copy_leaves_the_previewed_sound_untouched()
    {
        var fx = new Fixture();
        fx.Engine.State = EngineState.Running;
        fx.Editor.Load(SampleUser(), isNew: false);
        fx.Editor.TogglePreviewCommand.Execute(null); // previewing the LEFT ear
        Assert.Equal(2f, fx.EqStage.Equalizer.GetBandGain(1));

        fx.Editor.CopyToOtherEarCommand.Execute(null); // writes the right array…

        Assert.Equal(2f, fx.EqStage.Equalizer.GetBandGain(1));   // …the previewed left curve is untouched

        fx.Editor.SwitchRightCommand.Execute(null);   // switching ears re-applies the copied curve
        Assert.Equal(2f, fx.EqStage.Equalizer.GetBandGain(1));   // right 250 Hz now = left's 2
    }

    // ---- Patch 39: linked ears ---------------------------------------------

    [Fact]
    public void Link_starts_off_and_resets_on_reload()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);
        Assert.False(fx.Editor.LinkEars);             // a fresh session is unlinked

        fx.Editor.LinkEars = true;
        fx.Editor.Load(SampleUser(), isNew: false);   // the next session starts clean
        Assert.False(fx.Editor.LinkEars);
    }

    [Fact]
    public void A_linked_edit_lands_on_both_ears()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);   // left = [1..9], right = [9..1]
        fx.Editor.LinkEars = true;

        fx.Editor.Bands.Single(b => b.Band == 1).GainDb = 12;   // left 250 Hz drag

        // The same band on the far ear took the value; its neighbours did not.
        fx.Editor.SwitchRightCommand.Execute(null);
        Assert.Equal(12, fx.Editor.Bands.Single(b => b.Band == 1).GainDb);
        Assert.Equal(7, fx.Editor.Bands.Single(b => b.Band == 2).GainDb);   // right 500 Hz untouched (right[2] = 7)
        Assert.True(fx.Editor.IsDirty);               // a linked edit dirties like any other
    }

    [Fact]
    public void A_linked_edit_follows_the_viewed_ear()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);
        fx.Editor.LinkEars = true;
        fx.Editor.SwitchRightCommand.Execute(null);   // viewing right = [9..1]

        fx.Editor.Bands.Single(b => b.Band == 4).GainDb = 0;   // right 2 kHz drag

        fx.Editor.SwitchLeftCommand.Execute(null);
        Assert.Equal(0, fx.Editor.Bands.Single(b => b.Band == 4).GainDb);   // left 2 kHz followed
    }

    [Fact]
    public void The_steppers_obey_the_link_too()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);   // left 1 kHz (band 2) = 3
        fx.Editor.LinkEars = true;

        var row = fx.Editor.Bands.Single(b => b.Band == 2);
        row.StepUpCommand.Execute(null);   // one dB up on the left array…

        fx.Editor.SwitchRightCommand.Execute(null);
        Assert.Equal(4, fx.Editor.Bands.Single(b => b.Band == 2).GainDb);   // …and the right follows
    }

    [Fact]
    public void The_copy_button_steps_aside_while_linked()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);

        Assert.True(fx.Editor.CopyToOtherEarCommand.CanExecute(null));
        fx.Editor.LinkEars = true;
        Assert.False(fx.Editor.CopyToOtherEarCommand.CanExecute(null));   // nothing left to copy
        fx.Editor.LinkEars = false;
        Assert.True(fx.Editor.CopyToOtherEarCommand.CanExecute(null));   // back when unlinked
    }

    [Fact]
    public void A_copy_press_while_linked_changes_nothing()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);
        fx.Editor.LinkEars = true;

        fx.Editor.CopyToOtherEarCommand.Execute(null);   // CanExecute is false: the command refuses

        Assert.Null(fx.Editor.CopyNote);              // nothing was claimed…
        Assert.False(fx.Editor.IsDirty);              // …and nothing moved
    }

    [Fact]
    public void An_unlinked_edit_still_stays_on_one_ear()
    {
        var fx = new Fixture();
        fx.Editor.Load(SampleUser(), isNew: false);   // the link is off by default

        fx.Editor.Bands.Single(b => b.Band == 1).GainDb = 12;   // left 250 Hz drag

        fx.Editor.SwitchRightCommand.Execute(null);
        Assert.Equal(8, fx.Editor.Bands.Single(b => b.Band == 1).GainDb);   // right 250 Hz keeps its own value (right[1] = 8)
    }

    [Fact]
    public void A_linked_edit_reaches_the_live_preview()
    {
        var fx = new Fixture();
        fx.Engine.State = EngineState.Running;
        fx.Editor.Load(SampleUser(), isNew: false);
        fx.Editor.TogglePreviewCommand.Execute(null);   // previewing the LEFT ear
        fx.Editor.LinkEars = true;

        fx.Editor.Bands.Single(b => b.Band == 3).GainDb = 10;   // left 1 kHz drag

        Assert.Equal(10f, fx.EqStage.Equalizer.GetBandGain(3));   // the preview hears it at once
    }
}
