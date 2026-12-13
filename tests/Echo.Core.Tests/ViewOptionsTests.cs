// tests/Echo.Core.Tests/ViewOptionsTests.cs
using System;
using System.IO;
using Echo.Core.Settings;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>The view-options store: display preferences survive a restart and
/// a corrupt file degrades to the default instead of throwing.</summary>
public sealed class JsonViewOptionsStoreTests
{
    private static string FreshDir() =>
        Path.Combine(Path.GetTempPath(), "echo-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Defaults_to_hidden_when_no_file_exists()
    {
        string dir = FreshDir();
        try
        {
            var store = new JsonViewOptionsStore(dir);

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
            var first = new JsonViewOptionsStore(dir);
            first.ShowExtendedFrequencies = true;

            var second = new JsonViewOptionsStore(dir);   // simulates an app restart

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

            var store = new JsonViewOptionsStore(dir);

            Assert.False(store.ShowExtendedFrequencies);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
