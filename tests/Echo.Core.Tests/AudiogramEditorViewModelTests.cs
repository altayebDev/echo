using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Navigation;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Echo.Core.Audio.Pipeline;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// The audiogram EDITOR page (Patch 36): one profile at a time — the chart,
/// the stepper table, the name. The editing rules the single-graph page
/// established carry over (persist-on-tap, clamped rows, hidden bands still
/// persist, no reload churn under the finger), plus the library additions:
/// edits never touch the Main flag, and a non-Main graph overlays the Main
/// one as the comparison.
/// </summary>
public sealed class AudiogramEditorViewModelTests
{
    private sealed class FakeViewOptions : IAppSettings
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }   // interface member; tests default to false
        public Guid? EverydaySceneProfileId { get; set; }   // interface member; tests default to null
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

    /// <summary>A library with one measured Main graph plus one side graph to
    /// edit; returns everything a test needs, temp dir included.</summary>
    private static (AudiogramEditorViewModel Vm, JsonAudiogramStore Store, AudiogramProfile Main,
        AudiogramProfile Side, NavigationService Nav, string Dir) Build(bool showExtended = false)
    {
        string dir = Path.Combine(Path.GetTempPath(), "echo-aud-edit-" + Guid.NewGuid().ToString("N"));
        var store = new JsonAudiogramStore(dir);
        var settings = new SettingsViewModel(new FakeViewOptions { ShowExtendedFrequencies = showExtended });
        var nav = new NavigationService();

        // The Main graph: measured values on the left ear, zeros on the right.
        store.Save(new Audiogram(DateTimeOffset.UtcNow,
            Audiogram.Frequencies.Select(hz => new FrequencyThresholds(hz, 30, 0)).ToList()));

        // A side graph the tests edit.
        var side = new AudiogramProfile
        {
            Name = "Measured 17 Dec, 14:05",
            Rows = Audiogram.Frequencies.Select(hz => new FrequencyThresholds(hz, 10, 20)).ToList(),
        };
        store.SaveProfile(side);

        var vm = new AudiogramEditorViewModel(store, settings, nav);
        return (vm, store, store.LoadAll().Single(p => p.IsActive), side, nav, dir);
    }

    [Fact]
    public void Load_populates_the_name_and_the_profile_rows()
    {
        var (vm, _, _, side, _, dir) = Build();
        try
        {
            vm.Load(side);

            Assert.Equal("Measured 17 Dec, 14:05", vm.Name);
            Assert.Equal(Audiogram.Frequencies.Length, vm.Rows.Count);
            Assert.Equal(Audiogram.VisibleFrequencies(false).Count, vm.VisibleRows.Count);
            Assert.Equal(10, vm.Rows.Single(r => r.Hz == 250).LeftDb);
            Assert.Equal(20, vm.Rows.Single(r => r.Hz == 250).RightDb);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_stepper_edit_persists_immediately_and_never_touches_the_Main_flag()
    {
        var (vm, store, main, side, _, dir) = Build();
        try
        {
            vm.Load(side);

            int baseline = side.Rows[0].LeftDb;             // captured BEFORE the edit —
            vm.Rows[0].IncrementLeftCommand.Execute(null);  // the editor mutates `side` itself

            AudiogramProfile stored = store.LoadAll().Single(p => p.Id == side.Id);
            Assert.Equal(baseline + Audiogram.StepDb, stored.Rows[0].LeftDb);
            Assert.False(stored.IsActive);          // an edit is not a promotion
            Assert.Equal(main.Id, store.LoadAll().Single(p => p.IsActive).Id);   // the Main graph survived the edit
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Stepper_edits_never_leave_the_db_range()
    {
        var (vm, _, _, side, _, dir) = Build();
        try
        {
            vm.Load(side);

            for (int i = 0; i < 40; i++) vm.Rows[6].IncrementRightCommand.Execute(null);
            Assert.Equal(Audiogram.MaxDb, vm.Rows[6].RightDb);

            for (int i = 0; i < 40; i++) vm.Rows[6].DecrementLeftCommand.Execute(null);
            Assert.Equal(Audiogram.MinDb, vm.Rows[6].LeftDb);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Extended_frequencies_are_hidden_by_default_but_present_in_the_model()
    {
        var (vm, _, _, side, _, dir) = Build();
        try
        {
            vm.Load(side);

            Assert.False(vm.ShowExtended);
            Assert.Equal(Audiogram.Frequencies.Length, vm.Rows.Count);          // all 9 rows exist
            Assert.Equal(Audiogram.VisibleFrequencies(false).Count, vm.VisibleRows.Count);
            Assert.DoesNotContain(vm.VisibleRows, r => Audiogram.IsExtended(r.Hz));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Toggling_extended_frequencies_shows_all_nine_rows()
    {
        var (vm, _, _, side, _, dir) = Build();
        try
        {
            vm.Load(side);

            vm.ToggleShowExtendedCommand.Execute(null);

            Assert.True(vm.ShowExtended);
            Assert.Equal(Audiogram.Frequencies.Length, vm.VisibleRows.Count);
            Assert.Equal(125, vm.VisibleRows[0].Hz);
            Assert.Equal(3000, vm.VisibleRows[5].Hz);

            vm.ToggleShowExtendedCommand.Execute(null);

            Assert.False(vm.ShowExtended);
            Assert.Equal(Audiogram.VisibleFrequencies(false).Count, vm.VisibleRows.Count);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Visible_rows_reuse_the_same_row_models_so_hidden_edits_still_persist()
    {
        var (vm, store, _, side, _, dir) = Build();
        try
        {
            vm.Load(side);

            int baseline = side.Rows.Single(r => r.Hz == 125).LeftDb;   // captured BEFORE any edit

            vm.ToggleShowExtendedCommand.Execute(null);
            vm.VisibleRows[0].IncrementLeftCommand.Execute(null);   // 125 Hz row, now visible
            vm.ToggleShowExtendedCommand.Execute(null);             // hide again
            vm.VisibleRows[0].IncrementLeftCommand.Execute(null);   // now the 250 Hz row

            AudiogramProfile stored = store.LoadAll().Single(p => p.Id == side.Id);
            Assert.Equal(baseline + Audiogram.StepDb,
                stored.Rows.Single(r => r.Hz == 125).LeftDb);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Own_edits_do_not_rebuild_the_row_under_the_finger()
    {
        var (vm, _, _, side, _, dir) = Build();
        try
        {
            vm.Load(side);

            AudiogramRowViewModel row = vm.Rows[0];
            row.IncrementLeftCommand.Execute(null);         // persists → Changed → guarded

            Assert.Same(row, vm.Rows[0]);                   // no reload churn on the tapped row
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Renaming_persists_immediately_and_an_empty_box_falls_back()
    {
        var (vm, store, _, side, _, dir) = Build();
        try
        {
            vm.Load(side);

            vm.Name = "Before the concert";

            Assert.Equal("Before the concert", store.LoadAll().Single(p => p.Id == side.Id).Name);

            vm.Name = "   ";

            Assert.Equal("Audiogram", store.LoadAll().Single(p => p.Id == side.Id).Name);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- the comparison overlay ----------------------------------------------

    [Fact]
    public void Editing_a_side_graph_overlays_the_Main_rows()
    {
        var (vm, _, main, side, _, dir) = Build();
        try
        {
            vm.Load(side);

            Assert.NotNull(vm.CompareRows);
            Assert.True(vm.ShowCompare);
            Assert.Equal(main.Rows.Select(r => (r.Hz, r.LeftDb, r.RightDb)),
                vm.CompareRows!.Select(r => (r.Hz, r.LeftDb, r.RightDb)));
            Assert.Contains(main.Name, vm.CompareNote);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Editing_the_Main_graph_shows_no_comparison()
    {
        var (vm, _, main, _, _, dir) = Build();
        try
        {
            vm.Load(main);

            Assert.Null(vm.CompareRows);
            Assert.False(vm.ShowCompare);
            Assert.Equal("", vm.CompareNote);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- external writes -------------------------------------------------------

    [Fact]
    public void An_external_save_refreshes_the_rows()
    {
        var (vm, store, _, side, _, dir) = Build();
        try
        {
            vm.Load(side);

            // Exactly what a Main handover or another writer does: write through
            // the store, let the Changed event reach the editor.
            var updated = new AudiogramProfile
            {
                Id = side.Id,
                Name = side.Name,
                Rows = Audiogram.Frequencies.Select(hz => new FrequencyThresholds(hz, 55, 65)).ToList(),
                CreatedAtUtc = side.CreatedAtUtc,
            };
            store.SaveProfile(updated);

            Assert.Equal(55, vm.Rows.Single(r => r.Hz == 250).LeftDb);
            Assert.Equal(65, vm.Rows.Single(r => r.Hz == 250).RightDb);
            Assert.Equal(55, store.LoadAll().Single(p => p.Id == side.Id).Rows.Single(r => r.Hz == 250).LeftDb);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_profile_deleted_under_the_editor_walks_back()
    {
        var (vm, store, _, side, nav, dir) = Build();
        try
        {
            // The real flow: the list page pushes the editor, so the journal
            // has somewhere to walk back TO.
            var list = new AudiogramViewModel(store, vm, navigation: nav);
            nav.NavigateTo(list);
            nav.NavigateTo(vm);
            Assert.Same(vm, nav.Current);

            store.Delete(side.Id);

            Assert.Same(list, nav.Current);                 // GoBack fired, not a stale page
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
