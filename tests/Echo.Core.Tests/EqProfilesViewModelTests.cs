// tests/Echo.Core.Tests/EqProfilesViewModelTests.cs
using System;
using System.IO;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Navigation;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>The EQ page rules: the list mirrors the store, exactly one active
/// profile (store invariant), autos cannot be edited/deleted from the page,
/// duplication opens the editor on an unsaved copy, deletion asks first.</summary>
public sealed class EqProfilesViewModelTests
{
    private static readonly string[] ExpectedAutoPlusTwoUsers = { "Everyday -auto", "Party -auto", "UserB", "UserA" };

    private sealed class FakeEngine : IAudioEngine
    {
        public EngineState State => EngineState.Stopped;
        public PipelineMetrics Metrics => new(0, 0, 0);
        public Exception? LastError => null;
#pragma warning disable CS0067 // required by IAudioEngine; the fake never raises it
        public event EventHandler? StateChanged;
#pragma warning restore CS0067
        public void Start() { }
        public void Stop() { }
    }

    private sealed class FakeEditingWindow : IEditingWindow
    {
        public bool CanEditNormal => false;
        public DateTimeOffset? UntilUtc => null;
        public void EnableFor(TimeSpan duration) { }
        public void Disable() { }
    }

    private sealed class FakeViewOptions : IViewOptions
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }   // interface member; tests default to false
    }

    private sealed class Fixture
    {
        public NavigationService Nav { get; } = new();
        public JsonAudiogramStore Audiograms { get; }
        public JsonEqProfileStore Profiles { get; }
        public EqProfileService Service { get; }
        public EqEditorViewModel Editor { get; }
        public EqProfilesViewModel Page { get; }

        public Fixture()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"echo-eq-page-{Guid.NewGuid():N}");
            Audiograms = new JsonAudiogramStore(dir);
            Profiles = new JsonEqProfileStore(dir);
            Service = new EqProfileService(Audiograms, Profiles);
            Editor = new EqEditorViewModel(Profiles, Nav, Service,
                new SettingsViewModel(new FakeEditingWindow(), new FakeViewOptions()));
            Page = new EqProfilesViewModel(Profiles, Editor, Nav);
        }

        /// <summary>Creates the two auto profiles via the real service path.</summary>
        public void SeedAutos() => Service.RegenerateAutos();
    }

    private static EqProfile Profile(string name, bool active = false, EqProfileSource source = EqProfileSource.User) =>
        new() { Name = name, IsActive = active, Source = source };

    [Fact]
    public void The_list_mirrors_the_store_with_autos_first()
    {
        var fx = new Fixture();
        fx.Profiles.Save(new EqProfile { Name = "UserA", Source = EqProfileSource.User });
        fx.Profiles.Save(new EqProfile { Name = "UserB", Source = EqProfileSource.User });
        fx.Service.RegenerateAutos();   // adds two autos

        var names = fx.Page.Profiles.Select(p => p.Name).ToList();

        Assert.Equal(4, names.Count);
        Assert.Equal(ExpectedAutoPlusTwoUsers, names);
    }

    [Fact]
    public void Activate_makes_exactly_one_profile_active()
    {
        var fx = new Fixture();
        fx.Profiles.Save(Profile("first", active: true));
        fx.Profiles.Save(Profile("second"));

        EqProfileItemViewModel second = fx.Page.Profiles.Single(p => p.Name == "second");
        fx.Page.ActivateCommand.Execute(second);

        Assert.Single(fx.Profiles.LoadAll(), p => p.IsActive);
        Assert.Equal("second", fx.Profiles.LoadAll().Single(p => p.IsActive).Name);
        Assert.True(fx.Page.Profiles.Single(p => p.Name == "second").IsActive);
    }

    [Fact]
    public void Activate_on_an_already_active_profile_is_a_no_op()
    {
        var fx = new Fixture();
        fx.Profiles.Save(Profile("first", active: true));

        fx.Page.ActivateCommand.Execute(fx.Page.Profiles.Single(p => p.Name == "first"));

        Assert.Equal("first", fx.Profiles.LoadAll().Single(p => p.IsActive).Name);
    }

    [Fact]
    public void CreateNew_opens_the_editor_on_an_unsaved_blank_profile()
    {
        var fx = new Fixture();
        fx.Profiles.Save(Profile("first", active: true));

        fx.Page.CreateNewCommand.Execute(null);

        Assert.True(fx.Editor.IsNew);
        Assert.False(fx.Editor.IsReadOnly);
        Assert.Equal("", fx.Editor.Name);
        Assert.All(fx.Editor.Bands, b => Assert.Equal(0, b.GainDb));
        Assert.Single(fx.Profiles.LoadAll(), p => p.Name == "first");   // the blank profile is NOT persisted
        Assert.True(fx.Nav.Current is EqEditorViewModel);
    }

    [Fact]
    public void Duplicating_a_user_profile_opens_an_unsaved_copy()
    {
        var fx = new Fixture();
        var original = Profile("Daily", active: true);
        original.LeftBandGainDb = [1, 2, 3, 4, 5, 6, 7, 8, 9];
        fx.Profiles.Save(original);

        fx.Page.DuplicateCommand.Execute(fx.Page.Profiles.Single(p => p.Name == "Daily"));

        Assert.True(fx.Editor.IsNew);
        Assert.Equal("Daily copy", fx.Editor.Name);
        Assert.False(fx.Editor.IsReadOnly);
        Assert.Equal(3, fx.Editor.Bands.Single(b => b.Band == 2).GainDb);   // numbers carried over (left 500 Hz)
        Assert.Single(fx.Profiles.LoadAll(), p => p.Name == "Daily");       // still only the original
    }

    [Fact]
    public void Duplicating_an_auto_creates_an_editable_user_copy()
    {
        var fx = new Fixture();
        fx.SeedAutos();

        fx.Page.DuplicateCommand.Execute(fx.Page.Profiles.Single(p => p.Name == EqProfileService.EverydayAutoName));

        Assert.True(fx.Editor.IsNew);
        Assert.False(fx.Editor.IsReadOnly);            // the copy is tunable
        Assert.Equal($"{EqProfileService.EverydayAutoName} copy", fx.Editor.Name);

        // Saving the copy lands a USER profile; the auto itself stays an auto.
        fx.Editor.SaveCommand.Execute(null);
        Assert.Equal(3, fx.Profiles.LoadAll().Count);
        EqProfile copy = fx.Profiles.LoadAll().Single(p => !p.IsAuto);
        Assert.Equal($"{EqProfileService.EverydayAutoName} copy", copy.Name);
        Assert.Equal(EqProfileSource.User, copy.Source);
    }

    [Fact]
    public void Autos_cannot_be_deleted_from_the_page()
    {
        var fx = new Fixture();
        fx.Service.RegenerateAutos();

        fx.Page.RequestDeleteCommand.Execute(fx.Page.Profiles.First(p => p.IsAuto));

        Assert.Null(fx.Page.DeleteCandidate);          // the guard refused
        Assert.Equal(2, fx.Profiles.LoadAll().Count);
    }

    [Fact]
    public void Deleting_a_user_profile_asks_then_removes_it()
    {
        var fx = new Fixture();
        fx.Profiles.Save(Profile("first", active: true));
        fx.Profiles.Save(Profile("second"));

        fx.Page.RequestDeleteCommand.Execute(fx.Page.Profiles.Single(p => p.Name == "second"));
        Assert.NotNull(fx.Page.DeleteCandidate);       // confirmation card shows
        Assert.Equal(2, fx.Profiles.LoadAll().Count);  // nothing deleted yet

        fx.Page.ConfirmDeleteCommand.Execute(null);

        Assert.Equal("first", Assert.Single(fx.Profiles.LoadAll()).Name);
        Assert.Null(fx.Page.DeleteCandidate);
    }

    [Fact]
    public void Cancelling_the_delete_keeps_everything()
    {
        var fx = new Fixture();
        fx.Profiles.Save(Profile("first"));

        fx.Page.RequestDeleteCommand.Execute(fx.Page.Profiles.Single());
        fx.Page.CancelDeleteCommand.Execute(null);

        Assert.Null(fx.Page.DeleteCandidate);
        Assert.Single(fx.Profiles.LoadAll());
    }

    [Fact]
    public void The_list_refreshes_when_the_store_changes()
    {
        var fx = new Fixture();
        Assert.Empty(fx.Page.Profiles);

        fx.Profiles.Save(Profile("late"));

        Assert.Equal("late", Assert.Single(fx.Page.Profiles).Name);
    }

    [Fact]
    public void Deleting_the_active_profile_leaves_nothing_active()
    {
        var fx = new Fixture();
        fx.Profiles.Save(Profile("only", active: true));

        fx.Page.RequestDeleteCommand.Execute(fx.Page.Profiles.Single(p => p.Name == "only"));
        fx.Page.ConfirmDeleteCommand.Execute(null);

        Assert.Empty(fx.Profiles.LoadAll());
        // Engine-side consequence: the service flattens the EQ (no active profile).
        var eqStage = new EqualizerStage(48_000);
        var service = new EqProfileService(fx.Audiograms, fx.Profiles, eqStage);
        service.ApplyActiveToEngine();
        Assert.All(Enumerable.Range(0, 9), band => Assert.Equal(0f, eqStage.Equalizer.GetBandGain(band)));
    }
}
