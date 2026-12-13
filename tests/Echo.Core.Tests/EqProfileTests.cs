// tests/Echo.Core.Tests/EqProfileTests.cs
using System;
using System.IO;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Audio.Dsp;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>Phase 4.3 persistence: JSON round-trip, the single-active
/// invariant, the Changed event and deletion semantics.</summary>
public sealed class EqProfileTests
{
    private static string TempDir() =>
        Path.Combine(Path.GetTempPath(), $"echo-eq-tests-{Guid.NewGuid():N}");

    private static EqProfile Profile(string name, bool active = false, EqProfileSource source = EqProfileSource.User) =>
        new()
        {
            Name = name,
            IsActive = active,
            Source = source,
            Q = 2.5,
            LeftBandGainDb = [1, 2, 3, 4, 5, 6, 7, 8, 9],
            RightBandGainDb = [9, 8, 7, 6, 5, 4, 3, 2, 1],
        };

    [Fact]
    public void Missing_file_loads_as_empty()
    {
        var store = new JsonEqProfileStore(TempDir());

        Assert.Empty(store.LoadAll());
    }

    [Fact]
    public void Save_then_load_round_trips_every_field()
    {
        string dir = TempDir();
        var original = Profile("My curve", active: true);
        var store = new JsonEqProfileStore(dir);
        store.Save(original);

        var store2 = new JsonEqProfileStore(dir);   // simulates an app restart
        EqProfile loaded = Assert.Single(store2.LoadAll());

        Assert.Equal(original.Id, loaded.Id);
        Assert.Equal("My curve", loaded.Name);
        Assert.True(loaded.IsActive);
        Assert.Equal(2.5, loaded.Q);
        Assert.Equal(original.LeftBandGainDb, loaded.LeftBandGainDb);
        Assert.Equal(original.RightBandGainDb, loaded.RightBandGainDb);
        Assert.Equal(EqProfileSource.User, loaded.Source);
    }

    [Fact]
    public void Corrupt_file_loads_as_empty()
    {
        string dir = TempDir();
        var store = new JsonEqProfileStore(dir);      // ctor creates the directory
        File.WriteAllText(Path.Combine(dir, "eq-profiles.json"), "{ this is not json");

        Assert.Empty(store.LoadAll());
    }

    [Fact]
    public void Saving_an_active_profile_deactivates_every_other_profile()
    {
        var store = new JsonEqProfileStore(TempDir());
        var first = Profile("first", active: true);
        var second = Profile("second");
        store.Save(first);
        store.Save(second);

        second.IsActive = true;
        store.Save(second);

        IReadOnlyList<EqProfile> all = store.LoadAll();
        Assert.Single(all, p => p.IsActive);
        Assert.Equal("second", all.Single(p => p.IsActive).Name);
    }

    [Fact]
    public void Save_raises_changed_delete_raises_changed()
    {
        var store = new JsonEqProfileStore(TempDir());
        int events = 0;
        store.Changed += (_, _) => events++;

        var profile = Profile("x");
        store.Save(profile);
        store.Delete(profile.Id);

        Assert.Equal(2, events);
    }

    [Fact]
    public void Delete_removes_only_the_target_profile()
    {
        var store = new JsonEqProfileStore(TempDir());
        var first = Profile("first");
        var second = Profile("second");
        store.Save(first);
        store.Save(second);

        store.Delete(first.Id);

        Assert.Equal("second", Assert.Single(store.LoadAll()).Name);
    }

    [Fact]
    public void Corrupt_gains_arrays_are_replaced_by_zeros_on_load()
    {
        string dir = TempDir();
        var store = new JsonEqProfileStore(dir);      // ctor creates the directory
        File.WriteAllText(Path.Combine(dir, "eq-profiles.json"), """
            { "Profiles": [ { "Id": "6c9f8a1e-0000-0000-0000-000000000001",
                "Name": "broken", "IsActive": true, "Q": 2,
                "Left": [1, 2, 3], "Right": null, "Source": "User",
                "CreatedAt": "2026-01-01T00:00:00Z", "UpdatedAt": "2026-01-01T00:00:00Z" } ] }
            """);
        EqProfile loaded = Assert.Single(store.LoadAll());

        Assert.Equal(EqProfile.ZeroGains(), loaded.LeftBandGainDb);
        Assert.Equal(EqProfile.ZeroGains(), loaded.RightBandGainDb);
        // A surviving-but-broken profile must never push a wrong-length curve
        // into the engine — WorstBandGainDb is defined for 9 bands only.
        Assert.Equal(EqProfile.BandCount, loaded.WorstBandGainDb().Length);
    }

    [Fact]
    public void Worst_band_gain_takes_the_louder_ear_and_clamps()
    {
        var profile = new EqProfile
        {
            LeftBandGainDb = [0, -10, 30, 45, 0, 0, 0, 0, 0],
            RightBandGainDb = [5, 0, 20, 0, 0, 0, 0, 0, 0],
        };

        float[] worst = profile.WorstBandGainDb();

        Assert.Equal(5f, worst[0]);                       // right louder
        Assert.Equal(0f, worst[1]);                       // −10 vs 0 → 0 (never negative on mono)
        Assert.Equal(30f, worst[2]);                      // left louder
        Assert.Equal(Equalizer.MaxBandGainDb, worst[3]);  // 45 clamped to +40
    }

    [Fact]
    public void DeepCopy_copies_numbers_but_rebinds_identity()
    {
        var original = Profile("Daily", active: true, source: EqProfileSource.Auto);
        original.Q = 3.5;

        EqProfile copy = original.DeepCopy("Mine");

        Assert.Equal("Mine", copy.Name);
        Assert.False(copy.IsActive);                      // a copy never steals the active spot
        Assert.Equal(EqProfileSource.User, copy.Source);  // copies of autos are user profiles
        Assert.Equal(original.Q, copy.Q);
        Assert.NotEqual(original.Id, copy.Id);
        Assert.Equal(original.LeftBandGainDb, copy.LeftBandGainDb);
        Assert.NotSame(original.LeftBandGainDb, copy.LeftBandGainDb);   // deep, not aliased
    }
}
