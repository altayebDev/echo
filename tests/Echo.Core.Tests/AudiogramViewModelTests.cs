using System;
using System.Collections.Generic;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Audiometry.HearingTest;
using Echo.Core.Navigation;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;
using Echo.Core.Audio.Pipeline;

namespace Echo.Core.Tests;

/// <summary>The editing rules: every row is editable, edits persist
/// immediately, and hidden (extended-frequency) rows keep receiving edits.</summary>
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

    private static (AudiogramViewModel Vm, FakeStore Store) Build()
    {
        var store = new FakeStore();
        var settings = new SettingsViewModel(new FakeViewOptions());
        var vm = new AudiogramViewModel(store, settings);
        return (vm, store);
    }

    /// <summary>The Android shape: a session VM rides on a tone player, and the
    /// audiogram page gets both it and the navigation it walks home through.</summary>
    private static (AudiogramViewModel Vm, FakeStore Store, NavigationService Nav, HearingTestViewModel Session, FakeTonePlayer Player) BuildWithSession()
    {
        var store = new FakeStore();
        var settings = new SettingsViewModel(new FakeViewOptions());
        var nav = new NavigationService();
        var player = new FakeTonePlayer();
        var session = new HearingTestViewModel(player, store, settings, nav);
        var vm = new AudiogramViewModel(store, settings, session, nav);
        return (vm, store, nav, session, player);
    }

    [Fact]
    public void Starts_on_the_patient_audiogram_with_seed_rows()
    {
        var (vm, _) = Build();

        Assert.Equal(Audiogram.Frequencies.Length, vm.Rows.Count);
        Assert.Equal(Audiogram.Frequencies, vm.Rows.Select(r => r.Hz));
    }

    [Fact]
    public void Patient_edit_applies_and_persists_immediately()
    {
        var (vm, store) = Build();

        vm.Rows[0].IncrementLeftCommand.Execute(null);

        Assert.Equal(Audiogram.Seed().Rows[0].LeftDb + Audiogram.StepDb, vm.Rows[0].LeftDb);
        Assert.Equal(1, store.SaveCount);
        Assert.Equal(vm.Rows[0].LeftDb, store.Patient.Rows[0].LeftDb);
    }

    [Fact]
    public void Patient_edit_never_leaves_the_db_range()
    {
        var (vm, _) = Build();

        for (int i = 0; i < 40; i++) vm.Rows[6].IncrementRightCommand.Execute(null);
        Assert.Equal(Audiogram.MaxDb, vm.Rows[6].RightDb);

        for (int i = 0; i < 40; i++) vm.Rows[6].DecrementLeftCommand.Execute(null);
        Assert.Equal(Audiogram.MinDb, vm.Rows[6].LeftDb);
    }

    [Fact]
    public void Extended_frequencies_are_hidden_by_default_but_present_in_the_model()
    {
        var (vm, _) = Build();

        Assert.False(vm.ShowExtended);
        Assert.Equal(Audiogram.Frequencies.Length, vm.Rows.Count);          // all 9 rows exist
        Assert.Equal(Audiogram.VisibleFrequencies(false).Count, vm.VisibleRows.Count);
        Assert.DoesNotContain(vm.VisibleRows, r => Audiogram.IsExtended(r.Hz));
    }

    [Fact]
    public void Toggling_extended_frequencies_shows_all_nine_rows()
    {
        var (vm, _) = Build();

        vm.ToggleShowExtendedCommand.Execute(null);

        Assert.True(vm.ShowExtended);
        Assert.Equal(Audiogram.Frequencies.Length, vm.VisibleRows.Count);
        Assert.Equal(125, vm.VisibleRows[0].Hz);
        Assert.Equal(3000, vm.VisibleRows[5].Hz);

        vm.ToggleShowExtendedCommand.Execute(null);

        Assert.False(vm.ShowExtended);
        Assert.Equal(Audiogram.VisibleFrequencies(false).Count, vm.VisibleRows.Count);
    }

    [Fact]
    public void Visible_rows_reuse_the_same_row_models_so_hidden_edits_still_persist()
    {
        var (vm, store) = Build();

        vm.ToggleShowExtendedCommand.Execute(null);
        vm.VisibleRows[0].IncrementLeftCommand.Execute(null);   // 125 Hz row, now visible
        vm.ToggleShowExtendedCommand.Execute(null);             // hide again
        vm.VisibleRows[0].IncrementLeftCommand.Execute(null);   // now the 250 Hz row

        Assert.Equal(2, store.SaveCount);
        Assert.Equal(Audiogram.Seed().Rows[0].LeftDb + Audiogram.StepDb,
            store.Patient.Rows[0].LeftDb);
    }

    [Fact]
    public void Without_a_tone_player_the_measure_card_hides()
    {
        // The desktop shape: the constructor runs, the page loads — only the
        // measurement leg is absent.
        var (vm, _) = Build();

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

    [Fact]
    public void A_save_from_the_session_refreshes_the_rows()
    {
        var (vm, store, _, _, _) = BuildWithSession();

        store.Patient = new Audiogram(DateTimeOffset.UtcNow,
            Audiogram.Frequencies.Select(hz => new FrequencyThresholds(hz, 15, 25)).ToList());
        store.RaiseChanged();                           // exactly what the session's Save raises

        Assert.Equal(15, vm.Rows.Single(r => r.Hz == Audiogram.Frequencies[0]).LeftDb);
        Assert.Equal(25, vm.Rows.Single(r => r.Hz == Audiogram.Frequencies[0]).RightDb);
    }

    [Fact]
    public void Own_edits_do_not_rebuild_the_row_under_the_finger()
    {
        var (vm, _) = Build();

        AudiogramRowViewModel row = vm.Rows[0];
        row.IncrementLeftCommand.Execute(null);         // persists → Changed → guarded

        Assert.Same(row, vm.Rows[0]);                   // no reload churn on the tapped row
    }
}
