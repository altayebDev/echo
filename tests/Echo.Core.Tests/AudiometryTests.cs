using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;
using Echo.Core.Audio.Pipeline;

namespace Echo.Core.Tests;

public sealed class JsonAudiogramStoreTests
{
    private static Audiogram Custom() => new(
        new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero),
        Audiogram.Frequencies.Select((hz, i) => new FrequencyThresholds(hz, 10 + i * 5, 20 + i * 5)).ToList());

    [Fact]
    public void Save_then_load_round_trips_the_thresholds()
    {
        string dir = Path.Combine(Path.GetTempPath(), "echo-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JsonAudiogramStore(dir);
            Audiogram saved = Custom();

            store.Save(saved);
            Audiogram loaded = store.Load();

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
            Audiogram loaded = store.Load();

            Assert.Equal(Audiogram.Seed().Rows, loaded.Rows);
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

            Assert.Equal(Audiogram.Seed().Rows, store.Load().Rows);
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
            Audiogram loaded = store.Load();

            Assert.Equal(Audiogram.Frequencies, loaded.Rows.Select(r => r.Hz));
            IReadOnlyList<FrequencyThresholds> seed = Audiogram.Seed().Rows;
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
            WriteFile(dir, "patient.json", OldSevenRowFile(
                [12, 22, 999, 42, 52, 62, 72], [15, 25, 35, 45, 55, 65, 75],
                extraRowsJson: "{\"Hz\":1750,\"Left\":5,\"Right\":5}"));

            var store = new JsonAudiogramStore(dir);
            Audiogram loaded = store.Load();

            IReadOnlyList<FrequencyThresholds> seed = Audiogram.Seed().Rows;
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

    [Fact]
    public void A_leftover_normal_file_from_an_older_build_is_ignored()
    {
        // Pre-Patch-14 installs carry a normal.json next to patient.json. The
        // store must not read it — the patient file alone feeds everything.
        string dir = Path.Combine(Path.GetTempPath(), "echo-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "normal.json"), "{ this is not json");

            var store = new JsonAudiogramStore(dir);

            Assert.Equal(Audiogram.Seed().Rows, store.Load().Rows);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public sealed class SettingsViewModelTests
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
        public int MaxVolumePercent { get; set; } = 1500;
        public float MaxEqBoostDb { get; set; } = 40f;
        public bool CompressionEnabled { get; set; } = true;
        public bool HowlGuardEnabled { get; set; } = true;
        public bool HowlAutoDuckEnabled { get; set; } = true;
        public bool LimiterEnabled { get; set; } = true;
        public AudioInputMode LastInputMode { get; set; }
        public bool AllowPhoneMic { get; set; }   // interface member; tests default to off
    }

    [Fact]
    public void ShowExtended_defaults_to_hidden()
    {
        var vm = new SettingsViewModel(new FakeViewOptions());

        Assert.False(vm.ShowExtended);
    }

    [Fact]
    public void ToggleShowExtended_flips_and_writes_through_to_the_store()
    {
        var options = new FakeViewOptions();
        var vm = new SettingsViewModel(options);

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

        var vm = new SettingsViewModel(options);

        Assert.True(vm.ShowExtended);
    }

    // ---- Patch 31: the ceiling sliders read out ------------------------------

    [Fact]
    public void The_ceiling_readouts_name_their_value_and_unit()
    {
        // 600 % / +15 dB: the round's example — "ceiling at 15" must say dB.
        var options = new FakeViewOptions { MaxVolumePercent = 600, MaxEqBoostDb = 15f };

        var vm = new SettingsViewModel(options);

        Assert.Equal("600 %", vm.VolumeCeilingText);
        Assert.Equal("+15 dB", vm.EqBoostCeilingText);   // the whistle-line default
    }

    [Fact]
    public void Dragging_the_eq_ceiling_updates_its_readout_live()
    {
        var vm = new SettingsViewModel(new FakeViewOptions { MaxEqBoostDb = 40f });
        string? shown = null;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.EqBoostCeilingText)) shown = vm.EqBoostCeilingText;
        };

        vm.MaxEqBoostDb = 15;   // one slider move, no rebinding

        Assert.Equal("+15 dB", shown);
    }

    [Fact]
    public void Dragging_the_volume_ceiling_updates_its_readout_live()
    {
        var vm = new SettingsViewModel(new FakeViewOptions { MaxVolumePercent = 1500 });
        string? shown = null;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.VolumeCeilingText)) shown = vm.VolumeCeilingText;
        };

        vm.VolumeCeilingPercent = 600;

        Assert.Equal("600 %", shown);
    }

    [Fact]
    public void The_sensitivity_readout_is_signed()
    {
        var vm = new SettingsViewModel(new FakeViewOptions());

        vm.AmbientSensitivityDb = 6;    // eager — switches to loud sooner
        Assert.Equal("+6 dB", vm.AmbientSensitivityText);

        vm.AmbientSensitivityDb = -3;   // waits for genuinely loud rooms
        Assert.Equal("-3 dB", vm.AmbientSensitivityText);

        vm.AmbientSensitivityDb = 0;    // the shipped threshold, unsigned
        Assert.Equal("0 dB", vm.AmbientSensitivityText);
    }

    [Fact]
    public void The_readouts_stay_western_on_an_arabic_locale()
    {
        // An Arabic-locale device must read "1500 %" / "+15 dB" — never
        // Arabic-Indic digits, the same contract as the audiogram labels.
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-EG");

            var vm = new SettingsViewModel(new FakeViewOptions
            {
                MaxVolumePercent = 1500,
                MaxEqBoostDb = 15f,
            });

            Assert.Equal("1500 %", vm.VolumeCeilingText);
            Assert.Equal("+15 dB", vm.EqBoostCeilingText);
            Assert.Equal("0 dB", vm.AmbientSensitivityText);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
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
