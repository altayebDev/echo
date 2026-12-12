using System;
using System.Globalization;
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

    [Fact]
    public void ToggleNormalEditing_opens_a_24h_window_when_locked()
    {
        var window = new FakeEditingWindow();
        var vm = new SettingsViewModel(window);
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
        var vm = new SettingsViewModel(window);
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
        var vm = new SettingsViewModel(window);
        vm.ToggleNormalEditingCommand.Execute(null);   // on
        vm.ToggleNormalEditingCommand.Execute(null);   // off

        vm.ToggleNormalEditingCommand.Execute(null);   // on again

        Assert.True(vm.CanEditNormal);
        Assert.Equal(2, window.EnableCount);
    }
}

public sealed class AudiogramLabelTests
{
    [Fact]
    public void Labels_use_invariant_digits_on_any_device_locale()
    {
        // An Arabic-locale device must still see Western digits in the
        // chart and table: 250, 1k, 2k, 4k, 8k — never Arabic-Indic ones.
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-EG");

            Assert.Equal("250", Audiogram.Label(250));
            Assert.Equal("500", Audiogram.Label(500));
            Assert.Equal("1k", Audiogram.Label(1000));
            Assert.Equal("2k", Audiogram.Label(2000));
            Assert.Equal("4k", Audiogram.Label(4000));
            Assert.Equal("8k", Audiogram.Label(8000));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}
