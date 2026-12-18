using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Audiometry.HearingTest;
using Echo.Core.Navigation;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;
using Echo.Core.Audio.Pipeline;

namespace Echo.Core.Tests;

/// <summary>
/// The audiogram LIST page (Patch 36): every stored graph as a card, the Main
/// marker, create / activate / duplicate / delete, and the measure card that
/// opens the guided session. The library itself is exercised through the real
/// JSON store — the same policy as the EQ list tests — while the measure-card
/// tests keep the hand-rolled fake (the page drives no library writes).
/// </summary>
public sealed class AudiogramViewModelTests
{
    private sealed class FakeStore : IAudiogramStore
    {
        public Audiogram Patient { get; set; } = Audiogram.Seed();
        public int SaveCount;

        public Audiogram Load() => Patient;

        public void Save(Audiogram audiogram)
        {
            SaveCount++;
            Patient = audiogram;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Simulates a save from OUTSIDE this VM — exactly what the
        /// guided hearing test's Save raises through the store.</summary>
        public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

#pragma warning disable CS0067 // required by IAudiogramStore; raised explicitly above
        public event EventHandler? Changed;
#pragma warning restore CS0067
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

    private sealed class FakeTonePlayer : ITonePlayer
    {
        public bool IsPlaying { get; private set; }
        public event EventHandler? Ended;

        public void Play(TestToneRequest request) => IsPlaying = true;

        public void Abort()
        {
            if (!IsPlaying) return;
            IsPlaying = false;
            Ended?.Invoke(this, EventArgs.Empty);
        }

        public void Finish()
        {
            if (!IsPlaying) return;
            IsPlaying = false;
            Ended?.Invoke(this, EventArgs.Empty);
        }
    }

    private static SettingsViewModel Settings() => new(new FakeViewOptions());

    /// <summary>The real-store shape: the list walks the actual library, so
    /// create/activate/duplicate/delete assert what the device will do.</summary>
    private static (AudiogramViewModel Vm, JsonAudiogramStore Store, AudiogramEditorViewModel Editor,
        NavigationService Nav, string Dir) Build()
    {
        string dir = Path.Combine(Path.GetTempPath(), "echo-aud-list-" + Guid.NewGuid().ToString("N"));
        var store = new JsonAudiogramStore(dir);
        var settings = Settings();
        var nav = new NavigationService();
        var editor = new AudiogramEditorViewModel(store, settings, nav);
        var vm = new AudiogramViewModel(store, editor, navigation: nav);
        return (vm, store, editor, nav, dir);
    }

    /// <summary>The Android shape: a session VM rides on a tone player, and the
    /// audiogram page gets both it and the navigation it walks home through.
    /// No real store here — the FakeStore's single-graph contract is all the
    /// measure card needs.</summary>
    private static (AudiogramViewModel Vm, FakeStore Store, NavigationService Nav,
        HearingTestViewModel Session, FakeTonePlayer Player) BuildWithSession()
    {
        var store = new FakeStore();
        var settings = Settings();
        var nav = new NavigationService();
        var player = new FakeTonePlayer();
        var session = new HearingTestViewModel(player, store, settings, nav);
        var editor = new AudiogramEditorViewModel(store, settings, nav);
        var vm = new AudiogramViewModel(store, editor, session, nav);
        return (vm, store, nav, session, player);
    }

    // ---- the list itself ----------------------------------------------------

    [Fact]
    public void A_fresh_library_shows_one_active_Main_profile()
    {
        var (vm, _, _, _, dir) = Build();
        try
        {
            AudiogramProfileItemViewModel row = Assert.Single(vm.Profiles);
            Assert.True(row.IsActive);
            Assert.Equal(AudiogramProfile.MainName, row.Name);
            Assert.Equal("0 of 9 bands measured", row.Subtitle[(row.Subtitle.IndexOf('·') + 2)..]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_subtitle_counts_measured_bands_and_the_saved_date()
    {
        string dir = Path.Combine(Path.GetTempPath(), "echo-aud-list-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JsonAudiogramStore(dir);
            store.Save(new Audiogram(DateTimeOffset.UtcNow,
                Audiogram.Frequencies.Select((hz, i) => new FrequencyThresholds(hz, i == 0 ? 20 : 0, 0)).ToList()));

            var settings = Settings();
            var editor = new AudiogramEditorViewModel(store, settings);
            var vm = new AudiogramViewModel(store, editor);

            AudiogramProfileItemViewModel row = Assert.Single(vm.Profiles);
            Assert.Contains("1 of 9 bands measured", row.Subtitle);
            Assert.StartsWith("saved ", row.Subtitle);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CreateNew_adds_a_blank_inactive_profile_and_opens_the_editor()
    {
        var (vm, store, editor, nav, dir) = Build();
        try
        {
            vm.CreateNewCommand.Execute(null);

            Assert.Same(editor, nav.Current);                       // the editor page is on screen
            IReadOnlyList<AudiogramProfile> all = store.LoadAll();
            Assert.Equal(2, all.Count);

            AudiogramProfile created = all.Single(p => !p.IsActive);
            Assert.Equal("Audiogram 2", created.Name);
            Assert.Equal(Audiogram.Seed().Rows, created.Rows);      // honest "never measured"

            Assert.Equal(created.Name, editor.Name);                // the editor shows it
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Activate_hands_the_Main_spot_over()
    {
        var (vm, store, _, _, dir) = Build();
        try
        {
            vm.CreateNewCommand.Execute(null);
            AudiogramProfileItemViewModel created = vm.Profiles.Single(p => !p.IsActive);

            vm.ActivateCommand.Execute(created);

            AudiogramProfile main = Assert.Single(store.LoadAll(), p => p.IsActive);
            Assert.Equal(created.Profile.Id, main.Id);
            Assert.True(vm.Profiles.Single(p => p.Profile.Id == created.Profile.Id).IsActive);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Duplicate_copies_the_rows_under_a_fresh_name_and_never_steals_Main()
    {
        var (vm, store, _, _, dir) = Build();
        try
        {
            store.Save(new Audiogram(DateTimeOffset.UtcNow,
                Audiogram.Frequencies.Select(hz => new FrequencyThresholds(hz, 35, 45)).ToList()));
            vm.CreateNewCommand.Execute(null);                      // the library now holds two
            AudiogramProfileItemViewModel main = vm.Profiles.Single(p => p.IsActive);

            vm.DuplicateCommand.Execute(main);

            IReadOnlyList<AudiogramProfile> all = store.LoadAll();
            Assert.Equal(3, all.Count);
            AudiogramProfile copy = all.Single(p => p.Name == "Main copy");
            Assert.False(copy.IsActive);
            Assert.Equal(35, copy.Rows.Single(r => r.Hz == 1000).LeftDb);
            Assert.Equal(45, copy.Rows.Single(r => r.Hz == 8000).RightDb);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_last_remaining_graph_cannot_be_deleted()
    {
        var (vm, _, _, _, dir) = Build();
        try
        {
            vm.RequestDeleteCommand.Execute(vm.Profiles[0]);

            Assert.Null(vm.DeleteCandidate);                        // no confirm card, ever
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Deleting_the_Main_graph_promotes_the_most_recent_remaining_one()
    {
        var (vm, store, _, _, dir) = Build();
        try
        {
            vm.CreateNewCommand.Execute(null);
            AudiogramProfileItemViewModel main = vm.Profiles.Single(p => p.IsActive);
            vm.RequestDeleteCommand.Execute(main);
            vm.ConfirmDeleteCommand.Execute(null);

            IReadOnlyList<AudiogramProfile> all = store.LoadAll();
            AudiogramProfile remaining = Assert.Single(all);
            Assert.True(remaining.IsActive);                        // the prescription keeps a graph
            Assert.Equal("Audiogram 2", remaining.Name);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- the measure card ----------------------------------------------------

    [Fact]
    public void Without_a_tone_player_the_measure_card_hides()
    {
        // The desktop shape: the constructor runs, the page loads — only the
        // measurement leg is absent.
        var store = new FakeStore();
        var vm = new AudiogramViewModel(store, new AudiogramEditorViewModel(store, Settings()));

        Assert.False(vm.CanMeasure);
    }

    [Fact]
    public void Measure_opens_the_session_and_discard_walks_back()
    {
        var (vm, _, nav, session, _) = BuildWithSession();

        Assert.True(vm.CanMeasure);
        nav.NavigateTo(vm);                             // the measure button lives on this page
        vm.MeasureCommand.Execute(null);
        Assert.Same(session, nav.Current);

        session.StartCommand.Execute(null);             // a tone in flight, mid-hunt
        session.DiscardCommand.Execute(null);           // abort + reset + back

        Assert.Same(vm, nav.Current);                   // GoBack popped the page that pushed the session
        Assert.Equal(HearingTestPhase.Intro, session.Phase);
        Assert.False(session.IsPresenting);
        Assert.Empty(session.Results);
    }

    [Fact]
    public void Measure_restarts_a_stale_session_clean()
    {
        var (vm, _, nav, session, player) = BuildWithSession();

        session.StartCommand.Execute(null);
        foreach (bool heard in new[] { true, true, true, false, true, true })
        {
            player.Finish();                                // end the in-flight tone…
            (heard ? session.HeardCommand : session.NotHeardCommand).Execute(null);
        }

        Assert.Single(session.Results);                     // a real stale result exists

        vm.MeasureCommand.Execute(null);                    // re-entry resets before navigating

        Assert.Same(session, nav.Current);
        Assert.Equal(HearingTestPhase.Intro, session.Phase);
        Assert.Empty(session.Results);
    }
}
