using System;
using System.Collections.Generic;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Navigation;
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
        }
    }

    private sealed class FakeEditingWindow : IEditingWindow
    {
        public bool Open;
        public bool CanEditNormal => Open;
        public DateTimeOffset? UntilUtc => Open ? DateTimeOffset.UtcNow + TimeSpan.FromHours(24) : null;
        public void EnableFor(TimeSpan duration) => Open = true;
    }

    private static (AudiogramViewModel Vm, FakeStore Store, FakeEditingWindow Window, NavigationService Nav) Build()
    {
        var store = new FakeStore();
        var window = new FakeEditingWindow();
        var settings = new SettingsViewModel(window);
        var nav = new NavigationService();
        var items = new List<NavigationItem> { new(NavigationRegion.Drawer, "Settings", "M0 0", settings) };
        var vm = new AudiogramViewModel(store, window, nav, items);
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

        Assert.Equal("Settings", nav.Current?.Title);
    }
}
