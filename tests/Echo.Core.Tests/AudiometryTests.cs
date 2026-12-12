using System;
using System.IO;
using System.Linq;
using Echo.Core.Audiometry;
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
        public bool CanEditNormal => Open;
        public DateTimeOffset? UntilUtc => Open ? DateTimeOffset.UtcNow + TimeSpan.FromHours(24) : null;
        public void EnableFor(TimeSpan duration) => Open = true;
    }

    [Fact]
    public void EnableNormalEditing_opens_a_24h_window()
    {
        var window = new FakeEditingWindow();
        var vm = new SettingsViewModel(window);
        Assert.False(vm.CanEditNormal);

        vm.EnableNormalEditingCommand.Execute(null);

        Assert.True(vm.CanEditNormal);
        Assert.NotNull(vm.NormalEditingUntil);
    }
}
