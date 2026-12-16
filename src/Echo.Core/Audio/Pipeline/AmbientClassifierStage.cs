// src/Echo.Core/Audio/Pipeline/AmbientClassifierStage.cs
using System;

namespace Echo.Core.Audio.Pipeline;

/// <summary>
/// Phase 5.1 ambient auto-switching, sensing half: an analysis-only stage that
/// classifies the listening scene from the raw microphone signal — quiet room
/// vs loud environment — so <see cref="AmbientAutoSwitchService"/> can follow
/// the day with the matching auto EQ profile (Everyday ↔ Party).
///
/// It sits FIRST in the chain (Classifier → EQ → Gain → Limiter) and is
/// bit-exact passthrough: it reads samples to measure the room and never
/// writes them. Measuring the RAW mic signal (before EQ and before the master
/// volume) makes the classification input-referred — it hears the room, not
/// what the app is doing to it.
///
/// Pipeline: each burst's samples accumulate into a chunk level (RMS in dBFS,
/// ~100 ms); chunk levels fill a 1 s rolling window whose mean is the scene
/// level; the scene flips only after the level has sat on the other side of a
/// hysteresis gap for <see cref="DwellMs"/> continuously. The gap
/// (<see cref="ExitLoudDb"/> … <see cref="EnterLoudDb"/>) plus the dwell means
/// a room hovering around the threshold — or a passing truck — can never flap
/// the EQ.
///
/// Threading: Process runs on the echo-process thread; the same thread raises
/// SceneChanged (one small allocation per actual scene change — rare). UI
/// readers of CurrentScene/LevelDb may see one-chunk-old values, which is
/// fine for a status chip. Zero steady-state allocation otherwise.
/// </summary>
public sealed class AmbientClassifierStage : IAudioStage, IResettableStage
{
    /// <summary>Scene level enters "loud" at or above this window mean (dBFS).</summary>
    public const double EnterLoudDb = -24;

    /// <summary>Scene leaves "loud" only below this window mean (dBFS) — the
    /// lower edge of the hysteresis gap that prevents threshold flapping.</summary>
    public const double ExitLoudDb = -32;

    /// <summary>The level must sit continuously on the other side for this
    /// long before the scene changes. Passing sirens are ignored; genuinely
    /// arriving (or leaving) loud places register within seconds.</summary>
    public const double DwellMs = 3000;

    /// <summary>Chunk length: one level sample for the window.</summary>
    public const double ChunkMs = 100;

    /// <summary>Length of the rolling level window (the scene level is its mean).</summary>
    public const double WindowMs = 1000;

    /// <summary>Level reported for digital silence, and the floor for window means.</summary>
    public const double SilenceDb = -100;

    /// <summary>Phase 5.4: how far the sensitivity offset may shift the
    /// loud/quiet thresholds, in dB. Positive offsets make the classifier
    /// call rooms loud more eagerly (a quieter room already counts), negative
    /// ones more conservatively; the hysteresis gap itself never changes.</summary>
    public const float MaxSensitivityOffsetDb = 12f;

    private readonly double _chunkMs;
    private readonly double _dwellMs;
    private readonly double _enterLoudDb;
    private readonly double _exitLoudDb;
    private readonly int _chunkFrames;
    private readonly float[] _window;
    private int _windowCount;
    private int _windowHead;

    private double _sumSq;
    private int _pendingFrames;

    private double _loudStreakMs;
    private double _quietStreakMs;

    private volatile float _levelDb = (float)SilenceDb;
    private volatile float _sensitivityOffsetDb;
    private AmbientScene _scene = AmbientScene.Quiet;

    public AmbientClassifierStage(int sampleRate,
        double chunkMs = ChunkMs, double dwellMs = DwellMs,
        double enterLoudDb = EnterLoudDb, double exitLoudDb = ExitLoudDb)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (exitLoudDb >= enterLoudDb)
            throw new ArgumentException("The hysteresis gap is inverted: exitLoudDb must be below enterLoudDb.");

        _chunkMs = chunkMs;
        _dwellMs = dwellMs;
        _enterLoudDb = enterLoudDb;
        _exitLoudDb = exitLoudDb;
        _chunkFrames = Math.Max(1, (int)Math.Round(sampleRate * chunkMs / 1000.0));
        int windowChunks = Math.Max(1, (int)Math.Round(WindowMs / chunkMs));
        _window = new float[windowChunks];
    }

    /// <summary>Raised on the audio thread when the scene decision changes.</summary>
    public event EventHandler<AmbientSceneChange>? SceneChanged;

    /// <summary>The scene decided so far (starts Quiet until proven loud).</summary>
    public AmbientScene CurrentScene => _scene;

    /// <summary>Phase 5.4: whole-dB sensitivity offset subtracted from the
    /// loud-enter and loud-exit thresholds at decision time — positive means
    /// a quieter room already counts as loud. The constructor thresholds and
    /// the hysteresis gap between them are untouched; clamped to
    /// ±<see cref="MaxSensitivityOffsetDb"/>. Written from Settings (UI
    /// thread), read per chunk (audio thread) — a one-chunk stale value is
    /// harmless.</summary>
    public float SensitivityOffsetDb
    {
        get => _sensitivityOffsetDb;
        set => _sensitivityOffsetDb = Math.Clamp(value, -MaxSensitivityOffsetDb, MaxSensitivityOffsetDb);
    }

    /// <summary>Current window-mean level in dBFS — the number the decisions use.</summary>
    public float LevelDb => _levelDb;

    /// <summary>True once the rolling window is full (decisions start now).</summary>
    public bool IsWarmedUp => _windowCount >= _window.Length;

    /// <summary>Clears window, streaks and scene memory — the input switch's
    /// hook (via <see cref="IResettableStage"/>) and a test helper; stale
    /// chunks age out on their own within one window anyway.</summary>
    void IResettableStage.ResetState() => Reset();

    public void Reset()
    {
        Array.Clear(_window);
        _windowCount = 0;
        _windowHead = 0;
        _sumSq = 0;
        _pendingFrames = 0;
        _loudStreakMs = 0;
        _quietStreakMs = 0;
        _levelDb = (float)SilenceDb;
        _scene = AmbientScene.Quiet;
    }

    /// <summary>Bit-exact passthrough: measures the burst, never touches it.</summary>
    public int Process(short[] buffer, int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            float x = buffer[i] / 32768f;
            _sumSq += x * x;
        }

        _pendingFrames += frames;
        if (_pendingFrames >= _chunkFrames)
        {
            OnChunk();
        }

        return frames;   // analysis only — the samples go through untouched
    }

    private void OnChunk()
    {
        // RMS of the accumulated samples, expressed in dBFS (20·log₁₀; a
        // full-scale sine is −3 dB, digital silence lands on the floor).
        double rms = Math.Sqrt(_sumSq / _pendingFrames);
        float chunkDb = (float)(rms > 0 ? 20 * Math.Log10(rms) : SilenceDb);
        chunkDb = MathF.Max(chunkDb, (float)SilenceDb);

        _sumSq = 0;
        _pendingFrames = 0;

        _window[_windowHead] = chunkDb;
        _windowHead = (_windowHead + 1) % _window.Length;
        if (_windowCount < _window.Length) _windowCount++;

        double mean = 0;
        for (int i = 0; i < _windowCount; i++) mean += _window[i];
        mean /= _windowCount;
        _levelDb = (float)Math.Max(mean, SilenceDb);

        if (!IsWarmedUp)
        {
            // Not enough history yet — keep streaks neutral so the first
            // decision waits for a full window of real audio.
            _loudStreakMs = 0;
            _quietStreakMs = 0;
            return;
        }

        // Hysteresis + dwell: only the outer regions accumulate streak time;
        // the gap between them resets both. The sensitivity offset slides BOTH
        // thresholds by the same amount, so the gap — the anti-flap margin —
        // is preserved for any offset.
        double enterLoudDb = _enterLoudDb - _sensitivityOffsetDb;
        double exitLoudDb = _exitLoudDb - _sensitivityOffsetDb;
        if (_levelDb >= enterLoudDb)
        {
            _loudStreakMs += _chunkMs;
            _quietStreakMs = 0;
        }
        else if (_levelDb <= exitLoudDb)
        {
            _quietStreakMs += _chunkMs;
            _loudStreakMs = 0;
        }
        else
        {
            _loudStreakMs = 0;
            _quietStreakMs = 0;
        }

        if (_scene == AmbientScene.Quiet && _loudStreakMs >= _dwellMs)
        {
            _scene = AmbientScene.Loud;
            _loudStreakMs = 0;
            SceneChanged?.Invoke(this, new AmbientSceneChange(AmbientScene.Loud, _levelDb));
        }
        else if (_scene == AmbientScene.Loud && _quietStreakMs >= _dwellMs)
        {
            _scene = AmbientScene.Quiet;
            _quietStreakMs = 0;
            SceneChanged?.Invoke(this, new AmbientSceneChange(AmbientScene.Quiet, _levelDb));
        }
    }
}
