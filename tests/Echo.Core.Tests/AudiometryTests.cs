using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

public sealed class JsonAudiogramStoreTests
{
    private static Audiogram Custom(AudiogramKind kind) => new(
        kind, new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero),
        Audiogram.Frequencies.Select((hz, i) => new FrequencyThresholds(hz, 10 + i * 5, 20 + i * 5)).ToList());

    [Fact]
    public void Save_then_load_round_trips_the_thresholds()
    {
        string dir = Path.Combine(Path.GetTempPath(), "echo-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JsonAudiogramStore(dir);
            Audiogram saved = Custom(AudiogramKind.Patient);

            store.Save(saved);
            Audiogram loaded = store.Load(AudiogramKind.Patient);

            Assert.Equal(saved.Rows, loaded.Rows);
            // Save stamps "now" by design: the file records when it was written.
            Assert.True(Math.Abs((loaded.SavedAt - DateTimeOffset.UtcNow).TotalSeconds) < 60);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Missing_file_falls_back_to_seed()
    {
        string dir = Path.Combine(Path.GetTempPath(), "echo-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JsonAudiogramStore(dir);
            Audiogram loaded = store.Load(AudiogramKind.Normal);

            Assert.Equal(Audiogram.Seed(AudiogramKind.Normal).Rows, loaded.Rows);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Corrupt_file_falls_back_to_seed()
    {
        string dir = Path.Combine(Path.GetTempPath(), "echo-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "patient.json"), "{ this is not json");

            var store = new JsonAudiogramStore(dir);

            Assert.Equal(Audiogram.Seed(AudiogramKind.Patient).Rows, store.Load(AudiogramKind.Patient).Rows);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // --- extended-frequency migration -------------------------------------
    // Files written before 125 Hz / 3 kHz existed carry only 7 rows. Loading
    // must keep every measured threshold and fill the two new rows from the
    // seed — never silently reset the audiogram to a fresh install.

    private static void WriteFile(string dir, string name, string json) =>
        File.WriteAllText(Path.Combine(dir, name), json);

    private static string OldSevenRowFile(int[] lefts, int[] rights, string extraRowsJson = "")
    {
        int[] hz = [250, 500, 1000, 2000, 4000, 6000, 8000];
        var rows = string.Join(",",
            hz.Select((f, i) => $"{{\"Hz\":{f},\"Left\":{lefts[i]},\"Right\":{rights[i]}}}"));
        if (extraRowsJson.Length > 0)
        {
            rows += "," + extraRowsJson;
        }

        return $"{{\"SavedAt\":\"2026-01-01T00:00:00Z\",\"Rows\":[{rows}]}}";
    }

    [Fact]
    public void Old_seven_row_file_is_upgraded_without_losing_measurements()
    {
        string dir = Path.Combine(Path.GetTempPath(), "echo-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            WriteFile(dir, "patient.json", OldSevenRowFile(
                [12, 22, 32, 42, 52, 62, 72], [15, 25, 35, 45, 55, 65, 75]));

            var store = new JsonAudiogramStore(dir);
            Audiogram loaded = store.Load(AudiogramKind.Patient);

            Assert.Equal(Audiogram.Frequencies, loaded.Rows.Select(r => r.Hz));
            IReadOnlyList<FrequencyThresholds> seed = Audiogram.Seed(AudiogramKind.Patient).Rows;
            Assert.Equal(12, loaded.Rows.Single(r => r.Hz == 250).LeftDb);
            Assert.Equal(75, loaded.Rows.Single(r => r.Hz == 8000).RightDb);
            Assert.Equal(seed.Single(r => r.Hz == 125).LeftDb, loaded.Rows.Single(r => r.Hz == 125).LeftDb);
            Assert.Equal(seed.Single(r => r.Hz == 3000).RightDb, loaded.Rows.Single(r => r.Hz == 3000).RightDb);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Unknown_frequencies_and_out_of_range_rows_are_seeded_row_wise()
    {
        string dir = Path.Combine(Path.GetTempPath(), "echo-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            // 1000 Hz has an out-of-range value; 1750 Hz is not an audiometric
            // row; everything else must survive.
            WriteFile(dir, "normal.json", OldSevenRowFile(
                [12, 22, 999, 42, 52, 62, 72], [15, 25, 35, 45, 55, 65, 75],
                extraRowsJson: "{\"Hz\":1750,\"Left\":5,\"Right\":5}"));

            var store = new JsonAudiogramStore(dir);
            Audiogram loaded = store.Load(AudiogramKind.Normal);

            IReadOnlyList<FrequencyThresholds> seed = Audiogram.Seed(AudiogramKind.Normal).Rows;
            Assert.Equal(12, loaded.Rows.Single(r => r.Hz == 250).LeftDb);
            Assert.Equal(seed.Single(r => r.Hz == 1000).LeftDb, loaded.Rows.Single(r => r.Hz == 1000).LeftDb);
            Assert.DoesNotContain(loaded.Rows, r => r.Hz == 1750);
            Assert.Equal(Audiogram.Frequencies, loaded.Rows.Select(r => r.Hz));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public sealed class JsonEditingWindowStoreTests
{
    private static string FreshDir() =>
        Path.Combine(Path.GetTempPath(), "echo-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void EnableFor_opens_the_window_and_persists_across_instances()
    {
        string dir = FreshDir();
        try
        {
            var first = new JsonEditingWindowStore(dir);
            Assert.False(first.CanEditNormal);

            first.EnableFor(TimeSpan.FromHours(24));

            Assert.True(first.CanEditNormal);

            var second = new JsonEditingWindowStore(dir);   // simulates an app restart
            Assert.True(second.CanEditNormal);
            Assert.NotNull(second.UntilUtc);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Disable_closes_the_window_and_persists_across_instances()
    {
        string dir = FreshDir();
        try
        {
            var first = new JsonEditingWindowStore(dir);
            first.EnableFor(TimeSpan.FromHours(24));
            Assert.True(first.CanEditNormal);

            first.Disable();

            Assert.False(first.CanEditNormal);
            Assert.Null(first.UntilUtc);

            var second = new JsonEditingWindowStore(dir);   // simulates an app restart
            Assert.False(second.CanEditNormal);             // a restart must not resurrect it
            Assert.Null(second.UntilUtc);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Expired_window_is_closed()
    {
        string dir = FreshDir();
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "editwindow.json"),
                """{"NormalEditingUntilUtc": "2020-01-01T00:00:00Z"}""");

            var store = new JsonEditingWindowStore(dir);

            // The timestamp is still stored; it is the derived CanEditNormal that closes.
            Assert.NotNull(store.UntilUtc);
            Assert.True(store.UntilUtc!.Value < DateTimeOffset.UtcNow);
            Assert.False(store.CanEditNormal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public sealed class SettingsViewModelTests
{
    private sealed class FakeEditingWindow : IEditingWindow
    {
        public bool Open;
        public int EnableCount, DisableCount;
        public bool CanEditNormal => Open;
        public DateTimeOffset? UntilUtc => Open ? DateTimeOffset.UtcNow + TimeSpan.FromHours(24) : null;
        public void EnableFor(TimeSpan duration) { Open = true; EnableCount++; }
        public void Disable() { Open = false; DisableCount++; }
    }

    private sealed class FakeViewOptions : IViewOptions
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }   // interface member; tests default to false
    }

    [Fact]
    public void ToggleNormalEditing_opens_a_24h_window_when_locked()
    {
        var window = new FakeEditingWindow();
        var vm = new SettingsViewModel(window, new FakeViewOptions());
        Assert.False(vm.CanEditNormal);

        vm.ToggleNormalEditingCommand.Execute(null);

        Assert.True(vm.CanEditNormal);
        Assert.NotNull(vm.NormalEditingUntil);
        Assert.Equal(1, window.EnableCount);
        Assert.Equal(0, window.DisableCount);
    }

    [Fact]
    public void ToggleNormalEditing_locks_again_when_open()
    {
        var window = new FakeEditingWindow();
        var vm = new SettingsViewModel(window, new FakeViewOptions());
        vm.ToggleNormalEditingCommand.Execute(null);   // on
        Assert.True(vm.CanEditNormal);

        vm.ToggleNormalEditingCommand.Execute(null);   // off

        Assert.False(vm.CanEditNormal);
        Assert.Equal("Editing is locked.", vm.NormalEditingUntil);
        Assert.Equal(1, window.EnableCount);
        Assert.Equal(1, window.DisableCount);
    }

    [Fact]
    public void ToggleNormalEditing_reopens_after_manual_lock()
    {
        var window = new FakeEditingWindow();
        var vm = new SettingsViewModel(window, new FakeViewOptions());
        vm.ToggleNormalEditingCommand.Execute(null);   // on
        vm.ToggleNormalEditingCommand.Execute(null);   // off

        vm.ToggleNormalEditingCommand.Execute(null);   // on again

        Assert.True(vm.CanEditNormal);
        Assert.Equal(2, window.EnableCount);
    }

    [Fact]
    public void ShowExtended_defaults_to_hidden()
    {
        var vm = new SettingsViewModel(new FakeEditingWindow(), new FakeViewOptions());

        Assert.False(vm.ShowExtended);
    }

    [Fact]
    public void ToggleShowExtended_flips_and_writes_through_to_the_store()
    {
        var options = new FakeViewOptions();
        var vm = new SettingsViewModel(new FakeEditingWindow(), options);

        vm.ToggleShowExtendedCommand.Execute(null);

        Assert.True(vm.ShowExtended);
        Assert.True(options.ShowExtendedFrequencies);

        vm.ToggleShowExtendedCommand.Execute(null);

        Assert.False(vm.ShowExtended);
        Assert.False(options.ShowExtendedFrequencies);
    }

    [Fact]
    public void A_stored_preference_survives_a_new_settings_page()
    {
        var options = new FakeViewOptions { ShowExtendedFrequencies = true };

        var vm = new SettingsViewModel(new FakeEditingWindow(), options);

        Assert.True(vm.ShowExtended);
    }
}

public sealed class AudiogramLabelTests
{
    [Fact]
    public void Labels_use_invariant_digits_on_any_device_locale()
    {
        // An Arabic-locale device must still see Western digits in the
        // chart and table: 125, 250, 1k, 2k, 3k, 4k, 8k — never Arabic-Indic ones.
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-EG");

            Assert.Equal("125", Audiogram.Label(125));
            Assert.Equal("250", Audiogram.Label(250));
            Assert.Equal("500", Audiogram.Label(500));
            Assert.Equal("1k", Audiogram.Label(1000));
            Assert.Equal("2k", Audiogram.Label(2000));
            Assert.Equal("3k", Audiogram.Label(3000));
            Assert.Equal("4k", Audiogram.Label(4000));
            Assert.Equal("8k", Audiogram.Label(8000));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}
