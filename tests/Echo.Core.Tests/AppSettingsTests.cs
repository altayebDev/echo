// tests/Echo.Core.Tests/AppSettingsTests.cs
using System;
using System.IO;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>The view-options store: display preferences survive a restart and
/// a corrupt file degrades to the default instead of throwing.</summary>
public sealed class JsonAppSettingsStoreTests
{
    private static string FreshDir() =>
        Path.Combine(Path.GetTempPath(), "echo-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Defaults_to_hidden_when_no_file_exists()
    {
        string dir = FreshDir();
        try
        {
            var store = new JsonAppSettingsStore(dir);

            Assert.False(store.ShowExtendedFrequencies);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Set_persists_across_instances()
    {
        string dir = FreshDir();
        try
        {
            var first = new JsonAppSettingsStore(dir);
            first.ShowExtendedFrequencies = true;

            var second = new JsonAppSettingsStore(dir);   // simulates an app restart

            Assert.True(second.ShowExtendedFrequencies);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Corrupt_file_falls_back_to_hidden()
    {
        string dir = FreshDir();
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "viewoptions.json"), "{ not json");

            var store = new JsonAppSettingsStore(dir);

            Assert.False(store.ShowExtendedFrequencies);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Scene_assignments_persist_across_instances()
    {
        string dir = FreshDir();
        try
        {
            Guid quiet = Guid.NewGuid();
            Guid loud = Guid.NewGuid();

            var first = new JsonAppSettingsStore(dir);
            first.EverydaySceneProfileId = quiet;
            first.PartySceneProfileId = loud;

            var second = new JsonAppSettingsStore(dir);   // simulates an app restart

            Assert.Equal(quiet, second.EverydaySceneProfileId);
            Assert.Equal(loud, second.PartySceneProfileId);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_legacy_file_without_assignment_keys_loads_with_nulls()
    {
        string dir = FreshDir();
        try
        {
            Directory.CreateDirectory(dir);
            // exactly what the pre-Patch-16 app wrote — two keys only
            File.WriteAllText(Path.Combine(dir, "viewoptions.json"),
                "{\"ShowExtendedFrequencies\":true,\"AmbientAutoSwitchEnabled\":true}");

            var store = new JsonAppSettingsStore(dir);

            Assert.True(store.ShowExtendedFrequencies);       // old keys still load
            Assert.True(store.AmbientAutoSwitchEnabled);
            Assert.Null(store.EverydaySceneProfileId);        // new keys default to null…
            Assert.Null(store.PartySceneProfileId);           // …= the generated "-auto" pair
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Phase 5.4: the full settings surface --------------------------------

    [Fact]
    public void Phase_5_4_settings_round_trip_across_instances()
    {
        string dir = FreshDir();
        try
        {
            var first = new JsonAppSettingsStore(dir);
            first.LastVolumePercent = 800;
            first.MaxVolumePercent = 1200;
            first.MaxEqBoostDb = 25f;
            first.CompressionEnabled = false;
            first.AmbientSensitivityOffsetDb = -6f;
            first.LastInputMode = AudioInputMode.SystemAudio;

            var second = new JsonAppSettingsStore(dir);   // simulates an app restart

            Assert.Equal(800, second.LastVolumePercent);
            Assert.Equal(1200, second.MaxVolumePercent);
            Assert.Equal(25f, second.MaxEqBoostDb);
            Assert.False(second.CompressionEnabled);
            Assert.Equal(-6f, second.AmbientSensitivityOffsetDb);
            Assert.Equal(AudioInputMode.SystemAudio, second.LastInputMode);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Phase_5_4_defaults_apply_when_the_keys_are_missing()
    {
        string dir = FreshDir();
        try
        {
            // exactly what the pre-5.4 app wrote — four keys only
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "viewoptions.json"),
                "{\"ShowExtendedFrequencies\":false,\"AmbientAutoSwitchEnabled\":true}");

            var store = new JsonAppSettingsStore(dir);

            Assert.Equal(100, store.LastVolumePercent);       // restore starts at unity…
            Assert.Equal(3000, store.MaxVolumePercent);       // …with the full range allowed (Patch 40's doubled top)
            Assert.Equal(15f, store.MaxEqBoostDb);            // EQ ceiling = the measured whistle line (patch 30)
            Assert.True(store.CompressionEnabled);            // 5.2's sound stays the default
            Assert.Equal(0f, store.AmbientSensitivityOffsetDb);
            Assert.Equal(AudioInputMode.Microphone, store.LastInputMode);
            Assert.False(store.AllowPhoneMic);                // Patch 26: headset mic is the rule
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AllowPhoneMic_persists_across_instances()
    {
        string dir = FreshDir();
        try
        {
            var first = new JsonAppSettingsStore(dir);
            Assert.False(first.AllowPhoneMic);                // the default: headset mic first
            first.AllowPhoneMic = true;

            var second = new JsonAppSettingsStore(dir);   // simulates an app restart

            Assert.True(second.AllowPhoneMic);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Safety_limits_are_reclamped_defensively_on_load()
    {
        string dir = FreshDir();
        try
        {
            Directory.CreateDirectory(dir);
            // a hand-edited file trying to widen every limit
            File.WriteAllText(Path.Combine(dir, "viewoptions.json"),
                "{\"MaxVolumePercent\":5000,\"MaxEqBoostDb\":60,\"AmbientSensitivityOffsetDb\":99," +
                "\"LastVolumePercent\":-20,\"LastInputMode\":7}");

            var store = new JsonAppSettingsStore(dir);

            Assert.Equal(3000, store.MaxVolumePercent);       // ceiling narrowed to the hard bound (Patch 40's 3000)
            Assert.Equal(40f, store.MaxEqBoostDb);            // boost ceiling at the equalizer's own
            Assert.Equal(12f, store.AmbientSensitivityOffsetDb);
            Assert.Equal(0, store.LastVolumePercent);         // last volume clamped into range
            Assert.Equal(AudioInputMode.Microphone, store.LastInputMode);  // unknown mode → mic
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_written_file_is_versioned()
    {
        string dir = FreshDir();
        try
        {
            var store = new JsonAppSettingsStore(dir);
            store.CompressionEnabled = false;   // any write stamps the version

            string json = File.ReadAllText(Path.Combine(dir, "viewoptions.json"));

            Assert.Contains("\"Version\": 3", json);   // JsonOptions.WriteIndented → "key": value (Patch 40 raised the era)
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Patch 38: the signal-chain switches ---------------------------------

    [Fact]
    public void Signal_chain_switches_default_on_and_round_trip_across_instances()
    {
        string dir = FreshDir();
        try
        {
            var first = new JsonAppSettingsStore(dir);
            Assert.True(first.HowlGuardEnabled);           // the shipped sound, all four on
            Assert.True(first.HowlAutoDuckEnabled);
            Assert.True(first.LimiterEnabled);

            first.HowlGuardEnabled = false;
            first.HowlAutoDuckEnabled = false;
            first.LimiterEnabled = false;

            var second = new JsonAppSettingsStore(dir);   // simulates an app restart

            Assert.False(second.HowlGuardEnabled);
            Assert.False(second.HowlAutoDuckEnabled);
            Assert.False(second.LimiterEnabled);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_pre_patch_38_file_loads_with_every_signal_chain_switch_on()
    {
        string dir = FreshDir();
        try
        {
            Directory.CreateDirectory(dir);
            // exactly what the Patch 25-37 era app wrote — no chain keys yet
            File.WriteAllText(Path.Combine(dir, "viewoptions.json"),
                "{\"ShowExtendedFrequencies\":false,\"CompressionEnabled\":false,\"AllowPhoneMic\":true}");

            var store = new JsonAppSettingsStore(dir);

            Assert.False(store.CompressionEnabled);        // old keys still load
            Assert.True(store.AllowPhoneMic);
            Assert.True(store.HowlGuardEnabled);           // the new keys fall to "the shipped sound"
            Assert.True(store.HowlAutoDuckEnabled);
            Assert.True(store.LimiterEnabled);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Patch 40: the era-2 ceiling rides up to the doubled range ----------

    [Fact]
    public void Era2_ceiling_at_the_old_top_follows_the_new_top()
    {
        string dir = FreshDir();
        try
        {
            // exactly what the patch 31–39 era app wrote after any settings
            // change: Version 2, ceiling parked at the era's shipped top
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "viewoptions.json"),
                "{\"Version\":2,\"MaxVolumePercent\":1500,\"LastVolumePercent\":1500}");

            var store = new JsonAppSettingsStore(dir);

            Assert.Equal(3000, store.MaxVolumePercent);   // the old top was "full range" — it follows
            Assert.Equal(1500, store.LastVolumePercent);  // the last volume is a value, not a landmark
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Era2_ceiling_below_the_old_top_was_deliberate_and_stays()
    {
        string dir = FreshDir();
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "viewoptions.json"),
                "{\"Version\":2,\"MaxVolumePercent\":800}");

            var store = new JsonAppSettingsStore(dir);

            Assert.Equal(800, store.MaxVolumePercent);    // a deliberate lowering is respected
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Era3_file_keeps_a_deliberate_1500_ceiling()
    {
        string dir = FreshDir();
        try
        {
            // written by THIS build (any property write stamps Version 3):
            // 1500 here is the user's own choice, not the old default
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "viewoptions.json"),
                "{\"Version\":3,\"MaxVolumePercent\":1500}");

            var store = new JsonAppSettingsStore(dir);

            Assert.Equal(1500, store.MaxVolumePercent);   // no re-migration on the new era
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Era2_migration_stamps_version_3_on_the_next_write()
    {
        string dir = FreshDir();
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "viewoptions.json"),
                "{\"Version\":2,\"MaxVolumePercent\":1500}");

            var store = new JsonAppSettingsStore(dir);
            Assert.Equal(3000, store.MaxVolumePercent);   // the ride-up happened

            store.AllowPhoneMic = true;                   // any write re-stamps the era…

            string json = File.ReadAllText(Path.Combine(dir, "viewoptions.json"));
            Assert.Contains("\"Version\": 3", json);      // …and the file says so
            Assert.Contains("\"MaxVolumePercent\": 3000", json);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
