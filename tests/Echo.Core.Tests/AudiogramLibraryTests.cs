using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Echo.Core.Audiometry;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// The audiogram LIBRARY (Patch 36): audiograms.json holds every profile,
/// exactly one carries the Main flag, and the pre-36 patient.json imports as
/// that Main profile on first read. The single-graph facade (Load/Save) must
/// keep following whichever profile is Main, so the prescription and the auto
/// EQ profiles never notice the library underneath.
/// </summary>
public sealed class AudiogramLibraryTests
{
    private static Audiogram Custom(int leftOffset = 0) => new(
        new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero),
        Audiogram.Frequencies.Select((hz, i) => new FrequencyThresholds(hz, 10 + i * 5 + leftOffset, 20 + i * 5)).ToList());

    private static string NewDir() =>
        Path.Combine(Path.GetTempPath(), "echo-aud-lib-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void A_fresh_library_seeds_one_active_Main_profile()
    {
        string dir = NewDir();
        try
        {
            var store = new JsonAudiogramStore(dir);

            IReadOnlyList<AudiogramProfile> all = store.LoadAll();

            AudiogramProfile main = Assert.Single(all);
            Assert.True(main.IsActive);
            Assert.Equal(AudiogramProfile.MainName, main.Name);
            Assert.Equal(Audiogram.Seed().Rows, main.Rows);
            Assert.Equal(Audiogram.Seed().Rows, store.Load().Rows);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Save_writes_into_the_main_profile_and_keeps_the_library_single()
    {
        string dir = NewDir();
        try
        {
            var store = new JsonAudiogramStore(dir);

            store.Save(Custom());

            AudiogramProfile main = Assert.Single(store.LoadAll());
            Assert.Equal(Custom().Rows, main.Rows);
            Assert.Equal(Custom().Rows, store.Load().Rows);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SaveProfile_adds_a_profile_and_enforces_the_single_Main_invariant()
    {
        string dir = NewDir();
        try
        {
            var store = new JsonAudiogramStore(dir);
            store.Save(Custom());                                   // Main exists

            var measured = new AudiogramProfile { Name = "Measured 17 Dec", IsActive = true };
            store.SaveProfile(measured);

            IReadOnlyList<AudiogramProfile> all = store.LoadAll();
            Assert.Equal(2, all.Count);
            AudiogramProfile main = Assert.Single(all, p => p.IsActive);
            Assert.Equal(measured.Id, main.Id);                     // the new profile took the spot…
            Assert.All(all.Where(p => p.Id != measured.Id), p => Assert.False(p.IsActive));   // …and only it
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Saving_a_profile_that_is_not_Main_leaves_the_Main_spot_alone()
    {
        string dir = NewDir();
        try
        {
            var store = new JsonAudiogramStore(dir);
            store.Save(Custom());

            store.SaveProfile(new AudiogramProfile { Name = "Draft", IsActive = false });

            IReadOnlyList<AudiogramProfile> all = store.LoadAll();
            Assert.Equal(2, all.Count);
            Assert.Single(all, p => p.IsActive);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Activate_hands_the_Main_spot_over_and_Load_follows()
    {
        string dir = NewDir();
        try
        {
            var store = new JsonAudiogramStore(dir);
            store.Save(Custom());                                   // Main carries 10+… curves
            var other = new AudiogramProfile
            {
                Name = "Other",
                Rows = Audiogram.Frequencies.Select(hz => new FrequencyThresholds(hz, 40, 40)).ToList(),
            };
            store.SaveProfile(other);

            store.Activate(other.Id);

            Audiogram loaded = store.Load();
            Assert.Equal(40, loaded.Rows.Single(r => r.Hz == 1000).LeftDb);
            IReadOnlyList<AudiogramProfile> all = store.LoadAll();
            Assert.Single(all, p => p.IsActive);
            Assert.Equal(other.Id, all.First(p => p.IsActive).Id);
            Assert.Equal(other.Id, all[0].Id);                      // the Main graph leads the list
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Delete_removes_a_profile_and_promotes_one_when_the_Main_went()
    {
        string dir = NewDir();
        try
        {
            var store = new JsonAudiogramStore(dir);
            store.Save(Custom());                                   // Main, edited first
            var newer = new AudiogramProfile { Name = "Newer" };
            store.SaveProfile(newer);                               // edited second

            store.Delete(newer.Id);                                 // delete a non-Main one
            Assert.Equal(1, store.LoadAll().Count);
            Assert.True(store.LoadAll()[0].IsActive);               // Main untouched

            store.Delete(store.LoadAll()[0].Id);                    // delete the Main one

            AudiogramProfile remaining = Assert.Single(store.LoadAll());
            Assert.True(remaining.IsActive);                        // the seed profile returns as Main
            Assert.Equal(Audiogram.Seed().Rows, remaining.Rows);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Deleting_the_last_profile_falls_back_to_a_fresh_seed_Main()
    {
        string dir = NewDir();
        try
        {
            var store = new JsonAudiogramStore(dir);
            store.Save(Custom());
            Guid mainId = store.LoadAll()[0].Id;

            store.Delete(mainId);

            // A graph-less library would leave the prescription without input;
            // the honest fallback is the same one a fresh install gets.
            AudiogramProfile main = Assert.Single(store.LoadAll());
            Assert.True(main.IsActive);
            Assert.Equal(Audiogram.Seed().Rows, main.Rows);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- the legacy import -----------------------------------------------------

    [Fact]
    public void The_legacy_patient_file_imports_as_the_Main_profile_and_stays_on_disk()
    {
        string dir = NewDir();
        try
        {
            Directory.CreateDirectory(dir);
            string patient = Path.Combine(dir, "patient.json");
            File.WriteAllText(patient,
                "{\"SavedAt\":\"2026-01-01T00:00:00Z\",\"Rows\":[{\"Hz\":250,\"Left\":12,\"Right\":15}]}");

            var store = new JsonAudiogramStore(dir);
            AudiogramProfile main = Assert.Single(store.LoadAll());

            Assert.True(main.IsActive);
            Assert.Equal(AudiogramProfile.MainName, main.Name);
            Assert.Equal(12, main.Rows.Single(r => r.Hz == 250).LeftDb);
            // The file carries only the 250 Hz row: every other row falls back
            // to the seed (0 dB HL = "never measured"), the Patch 14 rule.
            Assert.Equal(Audiogram.Seed().Rows.Single(r => r.Hz == 8000).RightDb,
                main.Rows.Single(r => r.Hz == 8000).RightDb);
            Assert.True(File.Exists(patient));                      // the old file is never deleted
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_import_happens_once_and_later_writes_go_to_the_library_file()
    {
        string dir = NewDir();
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "patient.json"),
                "{\"SavedAt\":\"2026-01-01T00:00:00Z\",\"Rows\":[{\"Hz\":500,\"Left\":18,\"Right\":18}]}");

            var store = new JsonAudiogramStore(dir);
            Assert.Single(store.LoadAll());
            store.SaveProfile(new AudiogramProfile { Name = "Measured", IsActive = true });

            Assert.Equal(2, store.LoadAll().Count);
            Assert.True(File.Exists(Path.Combine(dir, "audiograms.json")));   // the library file exists now
            Assert.True(File.Exists(Path.Combine(dir, "patient.json")));     // and the legacy file survives
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- robustness -------------------------------------------------------------

    [Fact]
    public void A_corrupt_library_file_falls_back_to_the_seed()
    {
        string dir = NewDir();
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "audiograms.json"), "{ this is not json");

            var store = new JsonAudiogramStore(dir);

            AudiogramProfile main = Assert.Single(store.LoadAll());
            Assert.True(main.IsActive);
            Assert.Equal(Audiogram.Seed().Rows, store.Load().Rows);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_library_that_lost_its_Main_flag_gets_one_repaired()
    {
        string dir = NewDir();
        try
        {
            Directory.CreateDirectory(dir);
            string library = Path.Combine(dir, "audiograms.json");
            File.WriteAllText(library,
                """
                {"Profiles":[
                  {"Id":"11111111-1111-1111-1111-111111111111","Name":"First","IsActive":false,
                   "CreatedAt":"2026-01-01T00:00:00Z","UpdatedAt":"2026-01-02T00:00:00Z","Rows":[]},
                  {"Id":"22222222-2222-2222-2222-222222222222","Name":"Second","IsActive":false,
                   "CreatedAt":"2026-01-01T00:00:00Z","UpdatedAt":"2026-01-03T00:00:00Z","Rows":[]}
                ]}
                """);

            var store = new JsonAudiogramStore(dir);

            IReadOnlyList<AudiogramProfile> all = store.LoadAll();
            Assert.Equal(2, all.Count);
            AudiogramProfile main = Assert.Single(all, p => p.IsActive);
            Assert.Equal("Second", main.Name);   // the most recently edited one is promoted
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Out_of_range_rows_are_seeded_per_profile()
    {
        string dir = NewDir();
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "audiograms.json"),
                """
                {"Profiles":[
                  {"Id":"33333333-3333-3333-3333-333333333333","Name":"Main","IsActive":true,
                   "CreatedAt":"2026-01-01T00:00:00Z","UpdatedAt":"2026-01-01T00:00:00Z",
                   "Rows":[{"Hz":1000,"Left":999,"Right":5},{"Hz":1750,"Left":3,"Right":3}]}
                ]}
                """);

            var store = new JsonAudiogramStore(dir);

            Audiogram loaded = store.Load();
            Assert.Equal(Audiogram.Frequencies, loaded.Rows.Select(r => r.Hz));
            // The 1000 Hz row has one out-of-range field, so the whole ROW is
            // dropped and re-seeded (row-level granularity, Patch 14's rule);
            // the unknown 1750 Hz row disappears entirely.
            Assert.Equal(Audiogram.Seed().Rows.Single(r => r.Hz == 1000).LeftDb,
                loaded.Rows.Single(r => r.Hz == 1000).LeftDb);
            Assert.Equal(Audiogram.Seed().Rows.Single(r => r.Hz == 1000).RightDb,
                loaded.Rows.Single(r => r.Hz == 1000).RightDb);
            Assert.DoesNotContain(loaded.Rows, r => r.Hz == 1750);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
