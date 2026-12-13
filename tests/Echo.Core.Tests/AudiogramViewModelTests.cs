using System;
using System.Collections.Generic;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Navigation;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>The editing rules: patient rows are always editable, normal rows
/// are gated behind the 24-hour window, and edits persist immediately.</summary>
public sealed class AudiogramViewModelTests
{
    private sealed class FakeStore : IAudiogramStore
    {
        public Audiogram Patient { get; set; } = Audiogram.Seed(AudiogramKind.Patient);
        public Audiogram Normal { get; set; } = Audiogram.Seed(AudiogramKind.Normal);
        public int SaveCount;

        public Audiogram Load(AudiogramKind kind) => kind == AudiogramKind.Patient ? Patient : Normal;

        public void Save(Audiogram audiogram)
        {
            SaveCount++;
            if (audiogram.Kind == AudiogramKind.Patient) Patient = audiogram;
            else Normal = audiogram;
            Changed?.Invoke(this, EventArgs.Empty);
        }

#pragma warning disable CS0067 // required by IAudiogramStore; raised explicitly above
        public event EventHandler? Changed;
#pragma warning restore CS0067
    }

    private sealed class FakeEditingWindow : IEditingWindow
    {
        public bool Open;
        public bool CanEditNormal => Open;
        public DateTimeOffset? UntilUtc => Open ? DateTimeOffset.UtcNow + TimeSpan.FromHours(24) : null;
        public void EnableFor(TimeSpan duration) => Open = true;
        public void Disable() => Open = false;
    }

    private sealed class FakeViewOptions : IViewOptions
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }   // interface member; tests default to false
    }

    private static (AudiogramViewModel Vm, FakeStore Store, FakeEditingWindow Window, NavigationService Nav) Build()
    {
        var store = new FakeStore();
        var window = new FakeEditingWindow();
        var settings = new SettingsViewModel(window, new FakeViewOptions());
        var nav = new NavigationService();
        var vm = new AudiogramViewModel(store, window, nav, settings);
        return (vm, store, window, nav);
    }

    [Fact]
    public void Starts_on_patient_audiogram_with_seed_rows()
    {
        var (vm, _, _, _) = Build();

        Assert.True(vm.IsPatient);
        Assert.Equal(Audiogram.Frequencies.Length, vm.Rows.Count);
        Assert.Equal(Audiogram.Frequencies, vm.Rows.Select(r => r.Hz));
    }

    [Fact]
    public void Patient_edit_applies_and_persists_immediately()
    {
        var (vm, store, _, _) = Build();

        vm.Rows[0].IncrementLeftCommand.Execute(null);

        Assert.Equal(Audiogram.Seed(AudiogramKind.Patient).Rows[0].LeftDb + Audiogram.StepDb, vm.Rows[0].LeftDb);
        Assert.Equal(1, store.SaveCount);
        Assert.Equal(vm.Rows[0].LeftDb, store.Patient.Rows[0].LeftDb);
    }

    [Fact]
    public void Patient_edit_never_leaves_the_db_range()
    {
        var (vm, _, _, _) = Build();

        for (int i = 0; i < 40; i++) vm.Rows[6].IncrementRightCommand.Execute(null);
        Assert.Equal(Audiogram.MaxDb, vm.Rows[6].RightDb);

        for (int i = 0; i < 40; i++) vm.Rows[6].DecrementLeftCommand.Execute(null);
        Assert.Equal(Audiogram.MinDb, vm.Rows[6].LeftDb);
    }

    [Fact]
    public void Normal_edit_while_locked_is_blocked_and_raises_event()
    {
        var (vm, store, _, _) = Build();
        int blocked = 0;
        vm.EditBlocked += (_, _) => blocked++;

        vm.ShowNormalCommand.Execute(null);
        int before = vm.Rows[0].LeftDb;
        vm.Rows[0].IncrementLeftCommand.Execute(null);

        Assert.Equal(1, blocked);
        Assert.Equal(before, vm.Rows[0].LeftDb);
        Assert.NotNull(vm.BlockedMessage);
        Assert.Equal(0, store.SaveCount);
    }

    [Fact]
    public void Normal_edit_while_unlocked_applies_and_persists()
    {
        var (vm, store, window, _) = Build();

        vm.ShowNormalCommand.Execute(null);
        window.Open = true;
        vm.Rows[2].IncrementRightCommand.Execute(null);

        Assert.Null(vm.BlockedMessage);
        Assert.Equal(Audiogram.Seed(AudiogramKind.Normal).Rows[2].RightDb + Audiogram.StepDb, vm.Rows[2].RightDb);
        Assert.Equal(1, store.SaveCount);
        Assert.Equal(vm.Rows[2].RightDb, store.Normal.Rows[2].RightDb);
    }

    [Fact]
    public void Switching_kind_reloads_the_stored_values()
    {
        var (vm, _, _, _) = Build();

        vm.Rows[0].IncrementLeftCommand.Execute(null);      // patient: 10 -> 15, saved
        vm.ShowNormalCommand.Execute(null);
        Assert.True(vm.IsNormal);
        Assert.Null(vm.Reference);                          // no dashed self-reference on normal view
        vm.ShowPatientCommand.Execute(null);

        Assert.True(vm.IsPatient);
        Assert.Equal(Audiogram.Seed(AudiogramKind.Patient).Rows[0].LeftDb + Audiogram.StepDb, vm.Rows[0].LeftDb);
        Assert.NotNull(vm.Reference);                       // dashed normal-hearing reference is back
    }

    [Fact]
    public void OpenSettings_navigates_to_the_settings_page()
    {
        var (vm, _, _, nav) = Build();

        vm.OpenSettingsCommand.Execute(null);

        Assert.IsType<SettingsViewModel>(nav.Current);
    }

    [Fact]
    public void Extended_frequencies_are_hidden_by_default_but_present_in_the_model()
    {
        var (vm, _, _, _) = Build();

        Assert.False(vm.ShowExtended);
        Assert.Equal(Audiogram.Frequencies.Length, vm.Rows.Count);          // all 9 rows exist
        Assert.Equal(Audiogram.VisibleFrequencies(false).Count, vm.VisibleRows.Count);
        Assert.DoesNotContain(vm.VisibleRows, r => Audiogram.IsExtended(r.Hz));
    }

    [Fact]
    public void Toggling_extended_frequencies_shows_all_nine_rows()
    {
        var (vm, _, _, _) = Build();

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
        var (vm, store, _, _) = Build();

        vm.ToggleShowExtendedCommand.Execute(null);
        vm.VisibleRows[0].IncrementLeftCommand.Execute(null);   // 125 Hz row, now visible
        vm.ToggleShowExtendedCommand.Execute(null);             // hide again
        vm.VisibleRows[0].IncrementLeftCommand.Execute(null);   // now the 250 Hz row

        Assert.Equal(2, store.SaveCount);
        Assert.Equal(Audiogram.Seed(AudiogramKind.Patient).Rows[0].LeftDb + Audiogram.StepDb,
            store.Patient.Rows[0].LeftDb);
    }
}
