using System;
using System.Collections.Generic;
using System.Linq;
using Echo.Core.Audiometry;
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

    private static (AudiogramViewModel Vm, FakeStore Store) Build()
    {
        var store = new FakeStore();
        var settings = new SettingsViewModel(new FakeViewOptions());
        var vm = new AudiogramViewModel(store, settings);
        return (vm, store);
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
}
