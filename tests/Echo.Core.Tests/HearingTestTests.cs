// tests/Echo.Core.Tests/HearingTestTests.cs
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Echo.Core.Audiometry;
using Echo.Core.Audiometry.HearingTest;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Xunit;

namespace Echo.Core.Tests;

/// <summary>
/// The threshold hunt: start at 30 dB, climb on misses, bracket ten below
/// the first heard, confirm two-of-three on the way up — with the cap and
/// the ceiling as the two honest non-clinical endings.
/// </summary>
public sealed class ThresholdSearchTests
{
    [Fact]
    public void Starts_at_30_db_and_the_first_heard_brackets_ten_below()
    {
        var search = new ThresholdSearch();

        Assert.Equal(30, search.LevelDb);
        Assert.Equal(ThresholdPhase.SearchingFirstHeard, search.Phase);
        Assert.False(search.IsDone);

        search.Submit(heard: true);

        Assert.Equal(20, search.LevelDb);                      // bracket below the first heard
        Assert.Equal(ThresholdPhase.Descending, search.Phase);
        Assert.Equal(1, search.Presentations);
    }

    [Fact]
    public void Nothing_heard_climbs_to_the_ceiling_and_records_maxed_out()
    {
        var search = new ThresholdSearch();

        for (int i = 0; i < 18; i++)
        {
            search.Submit(heard: false);                       // 30 → 120 on the 5 dB grid
        }

        Assert.Equal(120, search.LevelDb);
        Assert.False(search.IsDone);

        search.Submit(heard: false);                           // the ceiling answers the question

        Assert.True(search.IsDone);
        Assert.Equal(120, search.ThresholdDb);
        Assert.True(search.IsMaxedOut);
        Assert.False(search.IsEstimate);
        Assert.Equal(19, search.Presentations);
    }

    [Fact]
    public void The_normal_hearing_trace_confirms_5_db_in_six_presentations()
    {
        var search = new ThresholdSearch();

        search.Submit(true);   Assert.Equal(20, search.LevelDb);   // heard 30 → bracket
        search.Submit(true);   Assert.Equal(10, search.LevelDb);   // heard 20
        search.Submit(true);   Assert.Equal(0, search.LevelDb);    // heard 10
        search.Submit(false);  Assert.Equal(5, search.LevelDb);    // missed 0 → ascend
        search.Submit(true);   Assert.Equal(5, search.LevelDb);    // heard 5 (1 of …)
        Assert.False(search.IsDone);
        search.Submit(true);                                      // heard 5 again → 2 of 3

        Assert.True(search.IsDone);
        Assert.Equal(5, search.ThresholdDb);
        Assert.False(search.IsEstimate);
        Assert.False(search.IsMaxedOut);
        Assert.Equal(ThresholdPhase.Done, search.Phase);
        Assert.Equal(6, search.Presentations);
    }

    [Fact]
    public void One_heard_of_three_at_a_level_moves_the_ascent_up()
    {
        var search = new ThresholdSearch();

        search.Submit(true);    // 30 heard → 20
        search.Submit(false);   // 20 missed → ascend from 25

        Assert.Equal(25, search.LevelDb);
        search.Submit(true);    // 25 heard (1 of 3)
        search.Submit(false);   // 25 missed (2 of 3)
        search.Submit(false);   // 25 missed (3 of 3) → not a threshold, move up

        Assert.Equal(30, search.LevelDb);
        search.Submit(true);    // 30 heard (1 of 3)
        search.Submit(true);    // 30 heard again (2 of 3) → confirmed

        Assert.True(search.IsDone);
        Assert.Equal(30, search.ThresholdDb);
        Assert.Equal(7, search.Presentations);
    }

    [Fact]
    public void Heard_all_the_way_down_pins_the_threshold_at_the_floor()
    {
        var search = new ThresholdSearch();

        search.Submit(true);    // 30 → 20
        search.Submit(true);    // 20 → 10
        search.Submit(true);    // 10 → 0
        search.Submit(true);    // 0 → −10 (the grid's floor)
        search.Submit(true);    // −10 heard again → nothing below to bracket

        Assert.True(search.IsDone);
        Assert.Equal(Audiogram.MinDb, search.ThresholdDb);
    }

    [Fact]
    public void The_presentation_cap_aborts_a_wandering_hunt_as_an_estimate()
    {
        var search = new ThresholdSearch();

        search.Submit(true);    // 30 heard → 20
        search.Submit(false);   // 20 missed → ascend from 25
        // Every ascending level answers exactly 1-of-3 — the ascent wanders up forever…
        for (int i = 0; i < 21; i++)
        {
            search.Submit(i % 3 == 0);                          // H, m, m per level: 25…55
        }

        search.Submit(true);                                    // …one more at 60 hits the cap

        Assert.True(search.IsDone);
        Assert.True(search.IsEstimate);
        Assert.False(search.IsMaxedOut);
        Assert.Equal(60, search.ThresholdDb);
        Assert.Equal(ThresholdSearch.MaxPresentations, search.Presentations);
    }

    [Fact]
    public void Submitting_after_the_hunt_is_done_is_a_no_op()
    {
        var search = new ThresholdSearch();
        foreach (bool heard in new[] { true, true, true, false, true, true })
        {
            search.Submit(heard);                               // the 5 dB normal-hearing trace
        }

        Assert.True(search.IsDone);
        search.Submit(true);
        search.Submit(false);
        search.Submit(true);

        Assert.Equal(6, search.Presentations);                  // nothing consumed
        Assert.Equal(5, search.ThresholdDb);                    // nothing moved
    }

    [Fact]
    public void Levels_stay_on_the_audiometric_grid_through_any_script()
    {
        var search = new ThresholdSearch();
        int seed = 7;                                           // a fixed LCG — deterministic "subject"
        bool Next()
        {
            seed = seed * 1103515245 + 12345;
            return seed < 0;
        }

        for (int i = 0; i < 40; i++)
        {
            search.Submit(Next());
            Assert.InRange(search.LevelDb, Audiogram.MinDb, Audiogram.MaxDb);
            Assert.Equal(0, search.LevelDb % Audiogram.StepDb); // always on the 5 dB grid
        }

        Assert.True(search.IsDone);                             // the cap guarantees every hunt ends
    }
}

/// <summary>
/// The guided session: auto-presented tones at the hunt's level, answers
/// locked until the presentation ends, left ear first, the interstitial,
/// the right-ear repeat, skips, and the save that merges measured rows per
/// ear into the audiogram — whose Changed event regenerates the autos.
/// </summary>
public sealed class HearingTestViewModelTests
{
    private sealed class FakeTonePlayer : ITonePlayer
    {
        public bool IsPlaying { get; private set; }
        public List<TestToneRequest> Requests { get; } = [];
        public event EventHandler? Ended;

        public void Play(TestToneRequest request)
        {
            Requests.Add(request);
            IsPlaying = true;
        }

        public void Abort()
        {
            if (!IsPlaying) return;
            IsPlaying = false;
            Ended?.Invoke(this, EventArgs.Empty);
        }

        public void Finish()
        {
            if (!IsPlaying) return;
            IsPlaying = false;
            Ended?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class FakeViewOptions : IAppSettings
    {
        public bool ShowExtendedFrequencies { get; set; }
        public bool AmbientAutoSwitchEnabled { get; set; }
        public Guid? EverydaySceneProfileId { get; set; }
        public Guid? PartySceneProfileId { get; set; }
        public float AmbientSensitivityOffsetDb { get; set; }
        public int LastVolumePercent { get; set; } = 100;
        public int MaxVolumePercent { get; set; } = 1500;
        public float MaxEqBoostDb { get; set; } = 40f;
        public bool CompressionEnabled { get; set; } = true;
        public bool HowlGuardEnabled { get; set; } = true;
        public bool HowlAutoDuckEnabled { get; set; } = true;
        public bool LimiterEnabled { get; set; } = true;
        public AudioInputMode LastInputMode { get; set; }
        public bool AllowPhoneMic { get; set; }
    }

    private sealed class Fixture
    {
        public FakeTonePlayer Player { get; } = new();
        public JsonAudiogramStore Audiograms { get; }
        public JsonEqProfileStore Profiles { get; }
        public EqProfileService Service { get; }
        public EqualizerStage EqStage { get; } = new(48_000);
        public HearingTestViewModel Session { get; }

        public Fixture(bool showExtended = false)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"echo-hearing-{Guid.NewGuid():N}");
            Audiograms = new JsonAudiogramStore(dir);
            Profiles = new JsonEqProfileStore(dir);
            Service = new EqProfileService(Audiograms, Profiles, EqStage);
            var settings = new SettingsViewModel(new FakeViewOptions
            {
                ShowExtendedFrequencies = showExtended,
            });
            Session = new HearingTestViewModel(Player, Audiograms, settings);
        }

        /// <summary>Feeds a hunt script: ends the in-flight tone, answers, repeat.</summary>
        public void Answer(params bool[] responses)
        {
            foreach (bool heard in responses)
            {
                Player.Finish();
                (heard ? Session.HeardCommand : Session.NotHeardCommand).Execute(null);
            }
        }
    }

    /// <summary>The normal-hearing answer trace: heard 30/20/10, missed 0,
    /// heard 5 twice — a 5 dB threshold in six presentations.</summary>
    private static readonly bool[] NormalHearing = [true, true, true, false, true, true];

    [Fact]
    public void Start_presents_the_first_left_ear_tone_at_30_db()
    {
        var fx = new Fixture();

        fx.Session.StartCommand.Execute(null);

        Assert.Equal(HearingTestPhase.Testing, fx.Session.Phase);
        Assert.Equal("Left ear", fx.Session.EarLabel);
        Assert.Equal("250 Hz", fx.Session.FrequencyLabel);
        Assert.Equal("30 dB", fx.Session.LevelText);
        Assert.Equal("1 of 7", fx.Session.ProgressText);        // 125 Hz / 3 kHz hidden
        Assert.True(fx.Session.IsPresenting);
        Assert.False(fx.Session.AwaitingResponse);

        TestToneRequest request = Assert.Single(fx.Player.Requests);
        Assert.Equal(250, request.Hz);
        Assert.Equal(30, request.LevelDb);
        Assert.False(request.RightEar);
        Assert.Equal(HearingTestViewModel.StimulusDurationMs, request.DurationMs);
    }

    [Fact]
    public void Answers_are_locked_until_the_presentation_ends()
    {
        var fx = new Fixture();
        fx.Session.StartCommand.Execute(null);

        fx.Session.HeardCommand.Execute(null);                  // tone still playing → ignored
        Assert.Single(fx.Player.Requests);
        Assert.False(fx.Session.AwaitingResponse);
        Assert.Equal("30 dB", fx.Session.LevelText);

        fx.Player.Finish();                                     // the tone ends…
        Assert.True(fx.Session.AwaitingResponse);               // …the answers unlock

        fx.Session.HeardCommand.Execute(null);                  // hunt brackets ten below
        Assert.Equal(2, fx.Player.Requests.Count);
        Assert.Equal(20, fx.Player.Requests[1].LevelDb);
        Assert.True(fx.Session.IsPresenting);                   // the next tone is already on
    }

    [Fact]
    public void The_normal_hearing_trace_confirms_5_db_and_moves_on()
    {
        var fx = new Fixture();
        fx.Session.StartCommand.Execute(null);

        fx.Answer(NormalHearing);

        HearingTestResult result = Assert.Single(fx.Session.Results);
        Assert.Equal(250, result.Hz);
        Assert.False(result.RightEar);
        Assert.Equal(5, result.ThresholdDb);
        Assert.False(result.IsEstimate);
        Assert.False(result.IsMaxedOut);

        Assert.Equal("500 Hz", fx.Session.FrequencyLabel);      // the sweep advanced
        Assert.Equal("2 of 7", fx.Session.ProgressText);
        Assert.Equal(7, fx.Player.Requests.Count);              // six hunts + the next tone
    }

    [Fact]
    public void A_full_left_ear_sweep_lands_on_the_between_ears_interstitial()
    {
        var fx = new Fixture();
        fx.Session.StartCommand.Execute(null);

        for (int i = 0; i < 7; i++)
        {
            fx.Answer(NormalHearing);
        }

        Assert.Equal(HearingTestPhase.BetweenEars, fx.Session.Phase);
        Assert.Equal(7, fx.Session.Results.Count);              // one 5 dB row per frequency
        Assert.All(fx.Session.Results, r => Assert.False(r.RightEar));
        Assert.All(fx.Session.Results, r => Assert.Equal(5, r.ThresholdDb));
    }

    [Fact]
    public void The_right_ear_repeats_the_sweep_flagged_right_and_sums_up()
    {
        var fx = new Fixture();
        fx.Session.StartCommand.Execute(null);
        for (int i = 0; i < 7; i++)
        {
            fx.Answer(NormalHearing);
        }

        fx.Session.ContinueToRightEarCommand.Execute(null);

        Assert.Equal(HearingTestPhase.Testing, fx.Session.Phase);
        Assert.Equal("Right ear", fx.Session.EarLabel);
        Assert.Equal("1 of 7", fx.Session.ProgressText);        // the sweep restarts…
        Assert.True(fx.Player.Requests.Last().RightEar);        // …flagged to the right ear

        for (int i = 0; i < 7; i++)
        {
            fx.Answer(NormalHearing);
        }

        Assert.Equal(HearingTestPhase.Summary, fx.Session.Phase);
        Assert.Equal(14, fx.Session.Results.Count);
        Assert.Contains("Left ear: 7 of 7 frequencies measured", fx.Session.SummaryText);
        Assert.Contains("Right ear: 7 of 7 frequencies measured", fx.Session.SummaryText);
    }

    [Fact]
    public void Skips_leave_their_rows_untouched_when_the_session_saves()
    {
        var fx = new Fixture();
        fx.Audiograms.Save(new Audiogram(DateTimeOffset.UtcNow,
            Audiogram.Frequencies.Select(hz => new FrequencyThresholds(hz, 30, 20)).ToList()));

        fx.Session.StartCommand.Execute(null);
        fx.Session.SkipFrequencyCommand.Execute(null);          // 250 Hz parked
        fx.Session.SkipFrequencyCommand.Execute(null);          // 500 Hz parked
        for (int i = 0; i < 5; i++)
        {
            fx.Answer(NormalHearing);                           // 1k…8k measured at 5 dB
        }

        Assert.Equal(HearingTestPhase.BetweenEars, fx.Session.Phase);
        Assert.Equal(5, fx.Session.Results.Count);              // skips recorded nothing

        fx.Session.ContinueToRightEarCommand.Execute(null);
        for (int i = 0; i < 7; i++)
        {
            fx.Session.SkipFrequencyCommand.Execute(null);      // the whole right ear parked
        }

        Assert.Equal(HearingTestPhase.Summary, fx.Session.Phase);
        fx.Session.SaveCommand.Execute(null);

        Audiogram stored = fx.Audiograms.Load();
        Assert.Equal(30, stored.Rows.Single(r => r.Hz == 250).LeftDb);   // skipped → the Main graph's value
        Assert.Equal(30, stored.Rows.Single(r => r.Hz == 500).LeftDb);
        Assert.Equal(5, stored.Rows.Single(r => r.Hz == 1000).LeftDb);   // measured → 5 dB
        Assert.Equal(5, stored.Rows.Single(r => r.Hz == 8000).LeftDb);
        Assert.All(stored.Rows, r => Assert.Equal(20, r.RightDb));       // right ear untouched
        Assert.NotNull(fx.Session.SavedNote);

        // Patch 36: the save is a NEW profile taking the Main spot — the
        // previous graph survives untouched for comparison.
        IReadOnlyList<AudiogramProfile> library = fx.Audiograms.LoadAll();
        Assert.Equal(2, library.Count);
        AudiogramProfile measured = Assert.Single(library, p => p.IsActive);
        Assert.StartsWith("Measured ", measured.Name);
        AudiogramProfile previous = Assert.Single(library, p => !p.IsActive);
        Assert.Equal(AudiogramProfile.MainName, previous.Name);
        Assert.Equal(30, previous.Rows.Single(r => r.Hz == 250).LeftDb);
    }

    [Fact]
    public void Save_regenerates_the_auto_profiles_from_the_measured_curve()
    {
        var fx = new Fixture();
        fx.Session.StartCommand.Execute(null);
        for (int i = 0; i < 7; i++)
        {
            fx.Answer(NormalHearing);                           // left ear, everything at 5 dB
        }

        fx.Session.ContinueToRightEarCommand.Execute(null);
        for (int i = 0; i < 7; i++)
        {
            fx.Answer(NormalHearing);                           // right ear, the same
        }

        Assert.Equal(HearingTestPhase.Summary, fx.Session.Phase);
        fx.Session.SaveCommand.Execute(null);

        IReadOnlyList<EqProfile> profiles = fx.Profiles.LoadAll();
        Assert.Contains(profiles, p => p.Name == EqProfileService.EverydayAutoName);
        Assert.Contains(profiles, p => p.Name == EqProfileService.PartyAutoName);

        EqProfile everyday = profiles.Single(p => p.Name == EqProfileService.EverydayAutoName);
        Assert.All(everyday.LeftBandGainDb, g => Assert.Equal(3, g));    // half of 5, rounded up
        Assert.All(everyday.RightBandGainDb, g => Assert.Equal(3, g));
    }

    [Fact]
    public void A_save_becomes_a_new_active_profile_and_the_previous_graph_survives()
    {
        var fx = new Fixture();
        fx.Audiograms.Save(new Audiogram(DateTimeOffset.UtcNow,
            Audiogram.Frequencies.Select(hz => new FrequencyThresholds(hz, 40, 10)).ToList()));

        fx.Session.StartCommand.Execute(null);
        for (int i = 0; i < 7; i++)
        {
            fx.Answer(NormalHearing);
        }

        fx.Session.ContinueToRightEarCommand.Execute(null);
        for (int i = 0; i < 7; i++)
        {
            fx.Answer(NormalHearing);
        }

        fx.Session.SaveCommand.Execute(null);

        IReadOnlyList<AudiogramProfile> library = fx.Audiograms.LoadAll();
        Assert.Equal(2, library.Count);

        AudiogramProfile measured = library.Single(p => p.IsActive);
        Assert.StartsWith("Measured ", measured.Name);
        // The seven standard frequencies were measured at 5 dB…
        Assert.All(measured.Rows.Where(r => !Audiogram.IsExtended(r.Hz)),
            r => Assert.Equal(5, r.LeftDb));
        Assert.All(measured.Rows.Where(r => !Audiogram.IsExtended(r.Hz)),
            r => Assert.Equal(5, r.RightDb));
        // …while the hidden 125 Hz / 3 kHz rows carry the previous graph's values.
        Assert.Equal(40, measured.Rows.Single(r => r.Hz == 125).LeftDb);
        Assert.Equal(10, measured.Rows.Single(r => r.Hz == 125).RightDb);

        AudiogramProfile previous = library.Single(p => !p.IsActive);
        Assert.Equal(AudiogramProfile.MainName, previous.Name);
        Assert.All(previous.Rows, r => Assert.Equal(40, r.LeftDb));   // byte-for-byte the old graph
        Assert.All(previous.Rows, r => Assert.Equal(10, r.RightDb));

        Assert.Contains("Main audiogram", fx.Session.SavedNote);
    }

    [Fact]
    public void A_save_with_no_measurements_changes_nothing()
    {
        var fx = new Fixture();
        fx.Audiograms.Save(new Audiogram(DateTimeOffset.UtcNow,
            Audiogram.Frequencies.Select(hz => new FrequencyThresholds(hz, 40, 10)).ToList()));

        fx.Session.StartCommand.Execute(null);
        for (int i = 0; i < 7; i++)
        {
            fx.Session.SkipFrequencyCommand.Execute(null);          // nothing measured at all
        }

        fx.Session.ContinueToRightEarCommand.Execute(null);
        for (int i = 0; i < 7; i++)
        {
            fx.Session.SkipFrequencyCommand.Execute(null);
        }

        fx.Session.SaveCommand.Execute(null);                       // _results empty → guarded

        Assert.Single(fx.Audiograms.LoadAll());                     // no profile was created
        Assert.Null(fx.Session.SavedNote);
    }

    [Fact]
    public void A_maxed_out_frequency_records_the_ceiling()
    {
        var fx = new Fixture();

        fx.Session.StartCommand.Execute(null);
        for (int i = 0; i < 19; i++)
        {
            fx.Answer(false);                                   // 250 Hz: nothing heard to the top
        }

        HearingTestResult maxed = fx.Session.Results[0];
        Assert.Equal(250, maxed.Hz);
        Assert.Equal(120, maxed.ThresholdDb);
        Assert.True(maxed.IsMaxedOut);

        for (int i = 0; i < 6; i++)
        {
            fx.Session.SkipFrequencyCommand.Execute(null);      // the rest of the left ear parked
        }

        fx.Session.ContinueToRightEarCommand.Execute(null);
        for (int i = 0; i < 7; i++)
        {
            fx.Session.SkipFrequencyCommand.Execute(null);
        }

        fx.Session.SaveCommand.Execute(null);

        Assert.Equal(120, fx.Audiograms.Load().Rows.Single(r => r.Hz == 250).LeftDb);
        Assert.Contains("1 needs a second look", fx.Session.SummaryText);
    }

    [Fact]
    public void The_readouts_stay_western_on_an_arabic_locale()
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-EG");
            var fx = new Fixture();

            fx.Session.StartCommand.Execute(null);

            Assert.Equal("250 Hz", fx.Session.FrequencyLabel);
            Assert.Equal("30 dB", fx.Session.LevelText);
            Assert.Equal("1 of 7", fx.Session.ProgressText);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}
