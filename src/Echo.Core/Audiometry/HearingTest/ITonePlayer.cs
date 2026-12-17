// src/Echo.Core/Audiometry/HearingTest/ITonePlayer.cs
using System;

namespace Echo.Core.Audiometry.HearingTest;

/// <summary>One stimulus presentation request. The level is the audiometric
/// presentation level on the audiogram's own −10…120 dB scale; how that
/// maps to output amplitude is the implementation's business and its
/// calibration caveat — no two earphones produce the same SPL at the same
/// digital level, so thresholds measured this way are device-relative
/// (their SHAPE is what the prescription consumes; any uniform offset lands
/// on the volume knob).</summary>
public sealed record TestToneRequest(int Hz, int LevelDb, bool RightEar, int DurationMs);

/// <summary>
/// Plays one hearing-test stimulus at a time (Patch 34 contract; the real
/// Android AudioTrack implementation arrives with the page in Patch 35).
/// The engine's loop is untouched — this is a separate, quiet output path
/// for synthesized tones, one request in flight at any moment.
///
/// Implementation contract:
///  • <see cref="Play"/> starts one stimulus and returns immediately;
///    exactly one <see cref="Ended"/> follows per Play, when the tone
///    finishes — or immediately when <see cref="Abort"/> cuts it short.
///  • <see cref="Ended"/> may fire on any thread; the session view model
///    marshals onto the UI context it captured at construction.
///  • Stimuli should warble (slow frequency swing of a few percent) or
///    pulse, never sit as a bare sine: a steady tone beats against room
///    modes and invites the listener to "carry" it, both of which skew a
///    home threshold.
///  • <see cref="IsPlaying"/> mirrors the request in flight, so a re-Play
///    before Ended is a caller bug, not a mixer decision.
/// </summary>
public interface ITonePlayer
{
    /// <summary>Whether a stimulus is currently in flight.</summary>
    bool IsPlaying { get; }

    /// <summary>Starts one stimulus; raises <see cref="Ended"/> when it is done.</summary>
    void Play(TestToneRequest request);

    /// <summary>Cuts the current stimulus short (raises <see cref="Ended"/>).
    /// Named Abort rather than Stop: CA1716 keeps interface members off the
    /// reserved-language-keyword list (VB's Stop statement).</summary>
    void Abort();

    /// <summary>Raised once per Play when the stimulus finishes or is stopped.</summary>
    event EventHandler? Ended;
}
