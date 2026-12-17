// src/Echo.Core/Audiometry/HearingTest/ThresholdSearch.cs
using System;

namespace Echo.Core.Audiometry.HearingTest;

/// <summary>Where one frequency's threshold hunt stands. The hunt is the
/// same shape for every frequency: find any audible level, bracket below
/// it, then confirm on the way up.</summary>
public enum ThresholdPhase
{
    /// <summary>Nothing heard yet — climbing from the start level in 5 dB steps.</summary>
    SearchingFirstHeard,

    /// <summary>Heard once — descending in 10 dB steps to find the level the
    /// ear stops hearing, which brackets the threshold from above.</summary>
    Descending,

    /// <summary>Bracketed — ascending in 5 dB steps from the missed level;
    /// two heard responses out of three presentations at a level confirm it
    /// as the threshold.</summary>
    Ascending,

    /// <summary>Finished — <see cref="ThresholdSearch.ThresholdDb"/> is final.</summary>
    Done,
}

/// <summary>
/// One frequency's threshold hunt — the core of the hearing test (Patch 34).
/// A simplified Hughson–Westlake ascending procedure on the audiogram's own
/// scale (−10…120 dB HL, 5 dB steps): start at 30 dB; on a miss climb 5 dB
/// until something is heard (or the ceiling says "maxed out"); on the first
/// heard, descend 10 dB steps until a miss; then ascend 5 dB steps, and the
/// lowest level heard in two of three presentations is the threshold.
///
/// The caller drives one presentation at a time: read <see cref="LevelDb"/>,
/// play the tone, call <see cref="Submit"/> with the response. Every step is
/// deterministic, so the tests script whole hunts response-by-response.
///
/// Two honest endings beyond the clean confirm: the 24-presentation cap
/// aborts a wandering hunt as an <see cref="IsEstimate"/> at the level it
/// reached (the audiogram still takes the number; the session labels it an
/// estimate), and nothing heard all the way to the ceiling records 120 dB
/// as <see cref="IsMaxedOut"/>. This is a screening aid, not clinical
/// audiometry — no masking, no transducer calibration, one stimulus shape.
/// </summary>
public sealed class ThresholdSearch
{
    /// <summary>First presentation level — above the normal-hearing range at
    /// every frequency, so the climb only happens for real losses.</summary>
    public const int StartLevelDb = 30;

    /// <summary>Climb step when nothing is heard (and the ascending step).</summary>
    public const int UpStepDb = 5;

    /// <summary>The bracketing descent after the first heard response.</summary>
    public const int DownStepDb = 10;

    /// <summary>Presentations allowed at one ascending level before the
    /// ascent moves up (a 1-of-3 is not a threshold).</summary>
    public const int ConfirmPresentations = 3;

    /// <summary>Heard responses at one ascending level that confirm it
    /// (two of three — the Hughson–Westlake rule, one level only).</summary>
    public const int ConfirmHeardCount = 2;

    /// <summary>Total presentations per frequency before the hunt is aborted
    /// as an estimate — a wandering subject must still end the session.</summary>
    public const int MaxPresentations = 24;

    private int _levelDb = StartLevelDb;
    private int _presentedHere;
    private int _heardHere;
    private int _presentations;

    /// <summary>The phase the hunt is in; <see cref="ThresholdPhase.Done"/>
    /// once <see cref="IsDone"/>.</summary>
    public ThresholdPhase Phase { get; private set; } = ThresholdPhase.SearchingFirstHeard;

    /// <summary>The level the next tone should play at (−10…120, 5 dB grid).</summary>
    public int LevelDb => _levelDb;

    /// <summary>Whether the hunt finished — further submits are no-ops.</summary>
    public bool IsDone => Phase == ThresholdPhase.Done;

    /// <summary>Presentations consumed so far, across all phases.</summary>
    public int Presentations => _presentations;

    /// <summary>The final threshold. Meaningful only when <see cref="IsDone"/>.</summary>
    public int ThresholdDb { get; private set; }

    /// <summary>True when the presentation cap aborted the hunt — the number
    /// is the best level reached, not a confirmed threshold.</summary>
    public bool IsEstimate { get; private set; }

    /// <summary>True when nothing was heard even at the ceiling; the
    /// threshold is recorded at 120 dB, the scale's top.</summary>
    public bool IsMaxedOut { get; private set; }

    /// <summary>Feeds one presentation outcome (the user heard the tone or
    /// did not). No-op once <see cref="IsDone"/>.</summary>
    public void Submit(bool heard)
    {
        if (IsDone) return;
        _presentations++;

        switch (Phase)
        {
            case ThresholdPhase.SearchingFirstHeard:
                if (heard)
                {
                    _levelDb = Math.Max(Audiogram.MinDb, _levelDb - DownStepDb);
                    Phase = ThresholdPhase.Descending;
                }
                else if (_levelDb + UpStepDb > Audiogram.MaxDb)
                {
                    Finish(Audiogram.MaxDb, maxedOut: true);
                }
                else
                {
                    _levelDb += UpStepDb;
                }

                break;

            case ThresholdPhase.Descending:
                if (heard)
                {
                    if (_levelDb - DownStepDb < Audiogram.MinDb)
                    {
                        Finish(Audiogram.MinDb);   // hears the floor — that is the threshold
                    }
                    else
                    {
                        _levelDb -= DownStepDb;
                    }
                }
                else
                {
                    Phase = ThresholdPhase.Ascending;
                    _presentedHere = 0;
                    _heardHere = 0;
                    AscendOrFinish();
                }

                break;

            case ThresholdPhase.Ascending:
                _presentedHere++;
                if (heard) _heardHere++;
                if (_heardHere >= ConfirmHeardCount)
                {
                    Finish(_levelDb);
                    break;
                }

                if (_presentedHere >= ConfirmPresentations)
                {
                    _presentedHere = 0;
                    _heardHere = 0;
                    AscendOrFinish();
                }

                break;
        }

        if (!IsDone && _presentations >= MaxPresentations)
        {
            Finish(_levelDb, estimate: true);
        }
    }

    /// <summary>Steps the ascent up one grid step, or ends the hunt at the
    /// ceiling when the grid runs out (heard somewhere, confirmable nowhere).</summary>
    private void AscendOrFinish()
    {
        if (_levelDb + UpStepDb > Audiogram.MaxDb)
        {
            Finish(Audiogram.MaxDb, maxedOut: true);
        }
        else
        {
            _levelDb += UpStepDb;
        }
    }

    private void Finish(int threshold, bool estimate = false, bool maxedOut = false)
    {
        ThresholdDb = threshold;
        IsEstimate = estimate;
        IsMaxedOut = maxedOut;
        Phase = ThresholdPhase.Done;
    }
}
