// src/Echo.Core/ViewModels/HearingTestViewModel.cs
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audiometry;
using Echo.Core.Audiometry.HearingTest;
using Echo.Core.Navigation;
using Echo.Core.Settings;

namespace Echo.Core.ViewModels;

/// <summary>Where the guided session stands: the intro card, the per-tone
/// hunt, the ear-change interstitial, or the summary over what was measured.</summary>
public enum HearingTestPhase
{
    /// <summary>The preamble: quiet room, both earphones, the disclaimer.</summary>
    Intro,

    /// <summary>A tone is playing or awaiting its heard / not-heard answer.</summary>
    Testing,

    /// <summary>The left ear's frequencies are done; the right ear awaits.</summary>
    BetweenEars,

    /// <summary>Both ears walked — the summary offers save or discard.</summary>
    Summary,
}

/// <summary>One finished frequency hunt: the threshold it landed on (the
/// audiogram row value), plus the two honest flags — an estimate is a
/// cap-aborted hunt, a maxed-out means nothing was heard even at the
/// 120 dB ceiling (the row records 120).</summary>
public sealed record HearingTestResult(int Hz, bool RightEar, int ThresholdDb, bool IsEstimate, bool IsMaxedOut);

/// <summary>
/// The guided hearing test (Patch 34 core) — measure the user's own
/// audiogram instead of typing one, then let the existing pipeline do the
/// rest: a save lands a NEW profile in <see cref="IAudiogramStore"/> whose
/// Changed event already regenerates the Everyday/Party auto profiles through
/// <c>EqProfileService</c>, boost ceiling included. Nothing downstream
/// changes; this adds the measurement leg the app never had.
///
/// Shape: one <see cref="ThresholdSearch"/> per frequency, walked left ear
/// first over the visible audiogram frequencies (the extended-frequency
/// preference decides 7 or 9). Each presentation auto-plays at the hunt's
/// current level; when the player reports the tone ended, the user answers
/// heard / not-heard and the hunt advances on its own. Skipping a frequency
/// records nothing — the audiogram row keeps whatever it had. A finished
/// hunt becomes a <see cref="HearingTestResult"/>; after both ears the
/// summary offers save (merged per ear: only measured rows are overwritten)
/// or discard.
///
/// Threading follows the AmbientAutoSwitchService pattern: the UI context is
/// captured at construction (the composition root builds on the UI thread),
/// and the player's <see cref="ITonePlayer.Ended"/> — which may fire on the
/// audio thread — is marshalled through it. Stale Ended events (after a
/// an Abort) are ignored via the in-flight guard.
///
/// Patch 35 gives the VM its page and its way home: the audiogram page's
/// measure button calls <see cref="ResetToIntro"/> and navigates here; the
/// summary's Done and the discard both return through the navigation
/// journal (GoBack pops the audiogram page that pushed this session). The
/// optional navigation keeps the patch-34 tests as direct constructions.
/// </summary>
public sealed partial class HearingTestViewModel : ViewModelBase, IDisposable
{
    /// <summary>How long one test tone plays. Long enough to catch a warble
    /// cycle, short enough that a seven-frequency sweep stays brisk.</summary>
    public const int StimulusDurationMs = 1500;

    private readonly ITonePlayer _player;
    private readonly IAudiogramStore _store;
    private readonly SettingsViewModel _settings;
    private readonly INavigationService? _navigation;
    private readonly SynchronizationContext? _uiContext;
    private readonly List<HearingTestResult> _results = [];

    private int[] _frequencies = [];
    private int _frequencyIndex;
    private bool _earIsRight;
    private ThresholdSearch? _search;

    public HearingTestViewModel(ITonePlayer player, IAudiogramStore store, SettingsViewModel settings,
        INavigationService? navigation = null)
    {
        _player = player;
        _store = store;
        _settings = settings;
        _navigation = navigation;
        _uiContext = SynchronizationContext.Current;
        _player.Ended += OnPlayerEnded;
    }

    public override string Title => "Hearing test";

    public void Dispose() => _player.Ended -= OnPlayerEnded;

    // ---- Intro copy (the page shows these on the Intro card) --------------

    public string IntroHeadline => "Quick hearing check";

    public string IntroBody =>
        "Find a quiet room and put both earphones on. Echo plays short warbled tones, one frequency " +
        "at a time — answer whether you heard each one, and it builds your audiogram for the EQ " +
        "prescription. The levels are relative to your earphones, not calibrated SPL, and this is " +
        "a tuning aid, not a medical exam.";

    // ---- Session state -----------------------------------------------------

    /// <summary>The session's phase; the page renders one card per phase.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIntro), nameof(ShowTesting), nameof(ShowBetweenEars), nameof(ShowSummary))]
    public partial HearingTestPhase Phase { get; set; } = HearingTestPhase.Intro;

    // The page switches cards on these four, not on the enum — XAML bindings
    // stay boolean and the phase logic never leaks into the view.
    public bool ShowIntro => Phase == HearingTestPhase.Intro;

    public bool ShowTesting => Phase == HearingTestPhase.Testing;

    public bool ShowBetweenEars => Phase == HearingTestPhase.BetweenEars;

    public bool ShowSummary => Phase == HearingTestPhase.Summary;

    /// <summary>"Left ear" / "Right ear" — which ear's sweep is on the floor.</summary>
    [ObservableProperty]
    public partial string EarLabel { get; set; } = "Left ear";

    /// <summary>The frequency under test: "250 Hz", "1 kHz", "3 kHz" — Western digits everywhere.</summary>
    [ObservableProperty]
    public partial string FrequencyLabel { get; set; } = "";

    /// <summary>The current presentation level: "30 dB" — Western digits everywhere.</summary>
    [ObservableProperty]
    public partial string LevelText { get; set; } = "";

    /// <summary>"2 of 7" — the position inside the current ear's sweep.</summary>
    [ObservableProperty]
    public partial string ProgressText { get; set; } = "";

    /// <summary>A stimulus is in flight; answers wait for it to end.</summary>
    [ObservableProperty]
    public partial bool IsPresenting { get; set; }

    /// <summary>The tone ended — the heard / not-heard buttons are live.</summary>
    [ObservableProperty]
    public partial bool AwaitingResponse { get; set; }

    /// <summary>The summary line over both ears' hunts.</summary>
    [ObservableProperty]
    public partial string SummaryText { get; set; } = "";

    /// <summary>Set once the merged audiogram is stored (and the autos regenerate).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaved))]
    public partial string? SavedNote { get; set; }

    /// <summary>The summary's save happened — the Done button replaces Save/Discard.</summary>
    public bool HasSaved => SavedNote is not null;

    /// <summary>Everything measured so far, in walk order — the summary's source of truth.</summary>
    public IReadOnlyList<HearingTestResult> Results => _results;

    // ---- Commands ----------------------------------------------------------

    /// <summary>Begins the session: left ear, first visible frequency.</summary>
    [RelayCommand]
    private void Start()
    {
        _results.Clear();
        SavedNote = null;
        _earIsRight = false;
        EarLabel = "Left ear";
        _frequencies = Audiogram.VisibleFrequencies(_settings.ShowExtended).ToArray();
        _frequencyIndex = 0;
        Phase = HearingTestPhase.Testing;
        BeginFrequency();
    }

    /// <summary>The tone was heard at this level.</summary>
    [RelayCommand]
    private void Heard() => Report(heard: true);

    /// <summary>The tone was not heard at this level.</summary>
    [RelayCommand]
    private void NotHeard() => Report(heard: false);

    /// <summary>Parks this frequency unmeasured and moves on — its audiogram
    /// row keeps whatever it had.</summary>
    [RelayCommand]
    private void SkipFrequency()
    {
        if (Phase != HearingTestPhase.Testing) return;
        _player.Abort();                    // a late Ended lands on the in-flight guard
        IsPresenting = false;
        AwaitingResponse = false;
        AdvanceFrequency();
    }

    /// <summary>The left ear is done — same sweep for the right ear.</summary>
    [RelayCommand]
    private void ContinueToRightEar()
    {
        if (Phase != HearingTestPhase.BetweenEars) return;
        _earIsRight = true;
        EarLabel = "Right ear";
        _frequencyIndex = 0;
        Phase = HearingTestPhase.Testing;
        BeginFrequency();
    }

    /// <summary>Saves the session as a NEW audiogram profile (Patch 36) and
    /// hands it the Main spot: the measured rows merge over the CURRENT Main
    /// graph's rows (only the frequencies this session measured are
    /// overwritten, per ear — skipped frequencies carry the previous graph's
    /// values), the previous graph itself stays untouched for comparison, and
    /// the store's Changed event regenerates the auto profiles from there.</summary>
    [RelayCommand]
    private void Save()
    {
        if (Phase != HearingTestPhase.Summary || _results.Count == 0) return;

        Dictionary<int, HearingTestResult> left = _results.Where(r => !r.RightEar)
            .GroupBy(r => r.Hz).ToDictionary(g => g.Key, g => g.Last());
        Dictionary<int, HearingTestResult> right = _results.Where(r => r.RightEar)
            .GroupBy(r => r.Hz).ToDictionary(g => g.Key, g => g.Last());

        IReadOnlyList<FrequencyThresholds> baseRows = _store.LoadAll()
            .FirstOrDefault(p => p.IsActive)?.Rows ?? Audiogram.Seed().Rows;

        List<FrequencyThresholds> rows = baseRows
            .Select(row => new FrequencyThresholds(
                row.Hz,
                left.TryGetValue(row.Hz, out HearingTestResult? l) ? l.ThresholdDb : row.LeftDb,
                right.TryGetValue(row.Hz, out HearingTestResult? r) ? r.ThresholdDb : row.RightDb))
            .ToList();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var measured = new AudiogramProfile
        {
            Name = string.Format(CultureInfo.InvariantCulture, "Measured {0:dd MMM, HH:mm}", now),
            IsActive = true,   // the measurement takes the Main spot — the previous graph stays for comparison
            Rows = rows,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };

        _store.SaveProfile(measured);
        SavedNote = $"Saved as \"{measured.Name}\" — now the Main audiogram; the auto profiles follow it.";
    }

    /// <summary>Parks the session back on the intro card — the reset both exits
    /// share, and what the audiogram page's measure button calls so a re-entry
    /// never lands on a stale summary.</summary>
    public void ResetToIntro()
    {
        _player.Abort();                    // a late Ended lands on the in-flight guard
        IsPresenting = false;
        AwaitingResponse = false;
        _results.Clear();
        SavedNote = null;
        SummaryText = "";
        Phase = HearingTestPhase.Intro;
    }

    /// <summary>Throws the session away and walks back to the audiogram page
    /// (patch 35's promised return; without a navigation service — the unit
    /// tests — the intro card stays the terminal state).</summary>
    [RelayCommand]
    private void Discard()
    {
        ResetToIntro();
        _navigation?.GoBack();
    }

    /// <summary>The summary was saved — Done tidies the session and walks back.</summary>
    [RelayCommand]
    private void Done()
    {
        ResetToIntro();
        _navigation?.GoBack();
    }

    // ---- The per-frequency engine -----------------------------------------

    private void BeginFrequency()
    {
        _search = new ThresholdSearch();
        FrequencyLabel = FormatHz(_frequencies[_frequencyIndex]);
        ProgressText = string.Format(CultureInfo.InvariantCulture, "{0} of {1}",
            _frequencyIndex + 1, _frequencies.Length);
        PresentTone();
    }

    private void PresentTone()
    {
        if (_search is null) return;
        IsPresenting = true;
        AwaitingResponse = false;
        LevelText = string.Format(CultureInfo.InvariantCulture, "{0} dB", _search.LevelDb);
        _player.Play(new TestToneRequest(_frequencies[_frequencyIndex], _search.LevelDb, _earIsRight, StimulusDurationMs));
    }

    private void Report(bool heard)
    {
        if (Phase != HearingTestPhase.Testing || _search is null || !AwaitingResponse) return;
        AwaitingResponse = false;
        _search.Submit(heard);

        if (_search.IsDone)
        {
            _results.Add(new HearingTestResult(
                _frequencies[_frequencyIndex], _earIsRight,
                _search.ThresholdDb, _search.IsEstimate, _search.IsMaxedOut));
            AdvanceFrequency();
        }
        else
        {
            PresentTone();   // the hunt needs another level — straight back to the floor
        }
    }

    private void AdvanceFrequency()
    {
        _search = null;
        _frequencyIndex++;
        if (_frequencyIndex < _frequencies.Length)
        {
            BeginFrequency();
            return;
        }

        if (!_earIsRight)
        {
            Phase = HearingTestPhase.BetweenEars;
            return;
        }

        BuildSummary();
        Phase = HearingTestPhase.Summary;
    }

    private void BuildSummary()
    {
        int left = _results.Count(r => !r.RightEar);
        int right = _results.Count(r => r.RightEar);
        int flagged = _results.Count(r => r.IsEstimate || r.IsMaxedOut);
        SummaryText = string.Format(CultureInfo.InvariantCulture,
            "Left ear: {0} of {1} frequencies measured · Right ear: {2} of {1} frequencies measured",
            left, _frequencies.Length, right);
        if (flagged > 0)
        {
            SummaryText += string.Format(CultureInfo.InvariantCulture,
                " · {0} {1} a second look (estimate or ceiling)",
                flagged, flagged == 1 ? "needs" : "need");
        }
    }

    // ---- Player plumbing (house thread-marshalling pattern) ----------------

    private void OnPlayerEnded(object? sender, EventArgs e)
    {
        if (_uiContext is not null && !Equals(_uiContext, SynchronizationContext.Current))
        {
            _uiContext.Post(_ => HandlePresentationEnded(), null);
            return;
        }

        HandlePresentationEnded();
    }

    private void HandlePresentationEnded()
    {
        // Stale events (an Abort during a skip or a discard) land here and are
        // ignored — only an in-flight presentation may unlock the answers.
        if (Phase != HearingTestPhase.Testing || _search is null || !IsPresenting) return;
        IsPresenting = false;
        AwaitingResponse = true;
    }

    // Invariant on purpose: readouts are numbers, not locale dates — CA1305.
    private static string FormatHz(int hz) => hz >= 1000
        ? string.Format(CultureInfo.InvariantCulture, "{0} kHz", hz / 1000)
        : string.Format(CultureInfo.InvariantCulture, "{0} Hz", hz);
}
