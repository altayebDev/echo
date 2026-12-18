// src/Echo.Core/Audio/Pipeline/HowlAutoDuck.cs
using System;
using System.Threading;

namespace Echo.Core.Audio.Pipeline;

/// <summary>
/// 5.5 howl auto-duck (Patch 32) — the belt-and-braces behind the notch
/// guard. The plan's own words: the guard handles the howl itself; this is
/// the gain-ramp safety net for the pathological case, "howls spread over
/// many frequencies, six notches exhausted". The thirteenth report made the
/// case real: active notches regularly reached <b>five of six</b> — wired
/// and SCO sessions alike — with 6000 Hz replanting every few seconds, the
/// bank one howl away from full. When that crowding holds while the limiter
/// rides its ceiling, the loop gain is still ≥ 1 at too many frequencies for
/// six 18 dB cuts to buy back — so the master gain itself ramps down.
///
/// Mechanics: a 1 s poll reads <see cref="FeedbackSuppressorStage.ActiveNotchCount"/>
/// and <see cref="SoftLimiter.GainReductionDb"/> (both documented as safe to
/// read off the audio thread). Five consecutive crowded ticks (notches ≥ 5,
/// limiter shaving ≥ 0.75 dB — the short-domain maximum is ≈ 1.3 dB, so
/// "near-ceiling reduction" means full-scale signal, not −6 dB) engage the
/// duck at −3 dB; while the bank stays crowded it deepens 3 dB per second
/// to a −12 dB floor. Engagement is confirmed slowly (3 s) so a passing
/// truck never ducks the volume; recovery is deliberate, not automatic: the
/// duck HOLDS once the crowding clears — the plan's "let the user raise it
/// again" — and any volume control press (or the engine stopping) releases
/// it to unity. A Home chip names the duck and how to take it back.
///
/// Threading: one <see cref="Timer"/> tick plus UI-thread resets, all through
/// a single gate; the GainStage write is the same volatile contract the
/// sliders already use. The log lines join the guard's in logcat so the next
/// device report can attribute a quiet passage to the ramp.
///
/// Patch 38: <see cref="Enabled"/> (default on) disarms the controller — the
/// poll then releases any held duck to unity and never engages again, so the
/// −3 dB/s ramp cannot touch the volume while the user is trialing the chain
/// without it. Independent of the guard's own switch: turning the guard off
/// already starves the duck's notch counter (an empty bank never reads
/// crowded), this flag is the explicit belt-and-braces off position.
/// </summary>
public sealed class HowlAutoDuck : IDisposable
{
    /// <summary>Poll period. One read of two volatile-ish counters — no cost
    /// worth optimizing; 1 s makes the ramp's dB/second figure literal.</summary>
    public const int PollPeriodMs = 1000;

    /// <summary>The crowd line: this many of the guard's six notches holding
    /// at once. The thirteenth report peaked at exactly five — waiting for a
    /// full bank would never have fired on the evidence we have.</summary>
    public const int CrowdedNotches = 5;

    /// <summary>Limiter reduction (dB, positive magnitude) the engagement
    /// window must see. Full-scale signal gives ≈ 1.3 dB on the short-domain
    /// chain; 0.75 demands the signal is genuinely slamming the ceiling.</summary>
    public const float MinLimiterReductionDb = 0.75f;

    /// <summary>Consecutive crowded ticks before the duck engages (3 s) —
    /// confirmation hysteresis, so transient crowding never moves the volume.</summary>
    public const int EngageTicks = 3;

    /// <summary>Ramp rate: 3 dB per crowded second. A gentle audible fade,
    /// never a jump — the guard's notches keep working underneath.</summary>
    public const float DuckStepDb = 3f;

    /// <summary>The floor: −12 dB of duck. Twelve dB off every frequency's
    /// loop gain — enough to matter while the notches keep working
    /// underneath, shallow enough that speech stays usable while the user
    /// decides what to do.</summary>
    public const float MaxDuckDb = 12f;

    private readonly FeedbackSuppressorStage _guard;
    private readonly SoftLimiterStage _limiter;
    private readonly GainStage _gain;
    private readonly Func<EngineState>? _engineState;
    private readonly Action<string>? _log;
    private readonly Timer? _timer;
    private readonly object _gate = new();

    private int _sustainTicks;
    private bool _engaged;
    private float _duckDb;
    private volatile bool _enabled = true;

    /// <summary>Whether the auto-duck may engage. False (Patch 38) releases any
    /// held duck on the next poll and never engages again — Settings flips it
    /// at runtime. Default on (Patch 32's sound).</summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>Raised on the timer thread (or the caller's thread for
    /// <see cref="NotifyUserVolumeChanged"/>) whenever the engaged state or
    /// the depth changed — the Home chip's signal.</summary>
    public event EventHandler<HowlDuckEventArgs>? Changed;

    /// <summary>Platform heads pass <c>() => engine.State</c>; unit tests
    /// pass a closure they control. Null treats every tick as running.</summary>
    public HowlAutoDuck(FeedbackSuppressorStage guard, SoftLimiterStage limiter, GainStage gain,
        Func<EngineState>? engineState = null, Action<string>? log = null, bool startTimer = true)
    {
        _guard = guard;
        _limiter = limiter;
        _gain = gain;
        _engineState = engineState;
        _log = log;
        _timer = startTimer ? new Timer(_ => Poll(), null, PollPeriodMs, PollPeriodMs) : null;
    }

    /// <summary>Whether the duck is currently holding the gain down.</summary>
    public bool IsEngaged { get { lock (_gate) return _engaged; } }

    /// <summary>Current duck depth in dB (0 = none; negative never).</summary>
    public float DuckDb { get { lock (_gate) return _duckDb; } }

    /// <summary>One safety-net evaluation. Public so tests can drive it
    /// deterministically (startTimer: false) and so the platform timer's
    /// callback is this single entry point.</summary>
    public void Poll()
    {
        // Patch 38: the off position releases first (the user may have flipped
        // the toggle while a duck held), then the poll does nothing. Same gate,
        // same Changed signal as every other release — the Home chip clears.
        if (!_enabled)
        {
            bool released = false;
            lock (_gate)
            {
                if (_engaged || _duckDb > 0f)
                {
                    ResetLocked("howl auto-duck disabled");
                    released = true;
                }
                _sustainTicks = 0;
            }
            if (released) Changed?.Invoke(this, new HowlDuckEventArgs(false, 0f));
            return;
        }

        bool raise = false;
        bool engaged;
        float db;
        lock (_gate)
        {
            EngineState state = _engineState is not null ? _engineState() : EngineState.Running;
            if (state is not EngineState.Running)
            {
                if (_engaged || _duckDb > 0f)
                {
                    ResetLocked($"engine {state.ToString().ToLowerInvariant()}");
                    raise = true;
                }
                _sustainTicks = 0;
            }
            else
            {
                int notches = _guard.ActiveNotchCount;
                float reduction = -_limiter.Limiter.GainReductionDb;   // ≥ 0: what the limiter shaves

                if (!_engaged)
                {
                    bool crowded = notches >= CrowdedNotches && reduction >= MinLimiterReductionDb;
                    _sustainTicks = crowded ? _sustainTicks + 1 : 0;
                    if (_sustainTicks >= EngageTicks)
                    {
                        _engaged = true;
                        _duckDb = DuckStepDb;
                        ApplyDuckLocked();
                        _log?.Invoke($"[echo] howl auto-duck: engaged at -{_duckDb:F0} dB — notch bank crowded " +
                                     $"({notches}/{FeedbackSuppressorStage.MaxNotches}), limiter riding its ceiling");
                        raise = true;
                    }
                }
                else if (notches >= CrowdedNotches && _duckDb < MaxDuckDb)
                {
                    // Still pathological: deepen one step. The limiter reading
                    // rides along in the log only — once engaged, the bank is
                    // the howl discriminator (ducking quiets the limiter long
                    // before it quiets the loop).
                    _duckDb = Math.Min(MaxDuckDb, _duckDb + DuckStepDb);
                    ApplyDuckLocked();
                    _log?.Invoke($"[echo] howl auto-duck: -{_duckDb:F0} dB (notches {notches}, limiter -{reduction:F1} dB)");
                    raise = true;
                }
                // Engaged with the bank back under the crowd line: hold. The
                // plan's contract — the user raises it again — no auto-restore
                // pumping the howl back up while they listen.
            }
            engaged = _engaged;
            db = _duckDb;
        }
        if (raise) Changed?.Invoke(this, new HowlDuckEventArgs(engaged, db));
    }

    /// <summary>The user touched a volume control. Releases the duck to
    /// unity (the plan's "let the user raise it again"); if the howl is
    /// still alive the guard keeps notching and the duck re-engages on its
    /// own after the confirmation window — belt and braces, both belts on.</summary>
    public void NotifyUserVolumeChanged()
    {
        bool raise = false;
        lock (_gate)
        {
            if (_engaged || _duckDb > 0f)
            {
                ResetLocked("volume raised");
                raise = true;
            }
            _sustainTicks = 0;   // a fresh confirmation window either way
        }
        if (raise) Changed?.Invoke(this, new HowlDuckEventArgs(false, 0f));
    }

    public void Dispose() => _timer?.Dispose();

    private void ApplyDuckLocked() => _gain.Duck = MathF.Pow(10f, -_duckDb / 20f);

    private void ResetLocked(string reason)
    {
        _engaged = false;
        _duckDb = 0f;
        _gain.Duck = 1f;
        _log?.Invoke($"[echo] howl auto-duck: released ({reason})");
    }
}

/// <summary>One duck state change: <see cref="Engaged"/> false means the
/// duck released (chip clears); true carries the current depth in dB.</summary>
public sealed record HowlDuckEventArgs(bool Engaged, float DuckDb);
