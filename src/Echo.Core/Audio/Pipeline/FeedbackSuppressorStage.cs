// src/Echo.Core/Audio/Pipeline/FeedbackSuppressorStage.cs
using System;

namespace Echo.Core.Audio.Pipeline;

/// <summary>
/// Phase 5.1 howl guard, DSP half: an adaptive feedback (Larsen) suppressor.
/// Amplified passthrough closes an acoustic loop — speaker → room → microphone —
/// and whenever the loop gain at some frequency reaches 1 the phone starts to
/// howl. The user's device howls even below the 100 % master-volume mark
/// (Android's mic AGC alone can contribute ~20 dB), so no static gain cap can
/// prevent it; the loop must be broken <i>at the ringing frequency</i>.
///
/// The stage watches the signal with a 1024-point FFT (analysis every
/// <see cref="Hop"/> samples, ~10.7 ms at 48 kHz). A howl looks nothing like
/// speech or music: one spectral bin that is <see cref="PeakRatioDb"/> louder
/// than its neighborhood, above an absolute floor (<see cref="MinHowlDbFs"/>),
/// parked at the same frequency for <see cref="DwellFrames"/> consecutive
/// frames. When that signature holds, a biquad notch (RBJ peaking-EQ design,
/// <see cref="NotchDepthDb"/> deep, Q = <see cref="NotchQ"/>) is planted on the
/// offending bin — up to <see cref="MaxNotches"/> of them. An 18 dB electronic
/// cut at exactly the ringing frequency drops the loop gain back below 1, the
/// oscillation dies within a few tens of milliseconds, and amplification
/// everywhere else is untouched. Each notch follows a slowly drifting howl
/// (± 3 bins per frame) and is released <see cref="HoldMs"/> after the tone
/// stops feeding it.
///
/// Chain position (Android): Classifier → EQ → Gain → <b>FeedbackSuppressor</b>
/// → Limiter. It sits after the master gain so the detector sees the boosted
/// signal that actually drives the speaker, and before the limiter so the
/// limiter's headroom is not wasted on a howl the notch is about to remove.
///
/// With no active notches the stage is bit-exact passthrough (the samples are
/// not even copied to float), so headphone listening — the normal case — pays
/// nothing. Threading: all state lives on the echo-process thread; the UI can
/// read <see cref="ActiveNotchCount"/>/frequencies and may lag one burst.
///
/// Patch 38: <see cref="Enabled"/> (default on) takes the whole guard out of
/// the chain — detection AND suppression — as a straight passthrough, the same
/// contract <see cref="CompressorStage.Enabled"/> established. The flag is
/// flipped on the UI thread and read once per Process on the audio thread; the
/// audio side also clears any planted notches on the first disabled burst, so
/// the notch bank can never outlive the switch (the next Start listening or a
/// re-enable begins clean, and the diagnostics read zero immediately). The
/// howl auto-duck reads <see cref="ActiveNotchCount"/>, so a disabled guard
/// also disarms the duck automatically — the two settings stay independent.
/// </summary>
public sealed class FeedbackSuppressorStage : IAudioStage, IResettableStage
{
    /// <summary>FFT length in samples (~21.3 ms at 48 kHz). Power of two.</summary>
    public const int FrameSize = 1024;

    /// <summary>Analysis stride: one FFT per this many input samples (~10.7 ms at
    /// 48 kHz). Patch 15 doubled the stride from 256: the patch 14 logcat showed
    /// the process loop CPU-bound at 73–78 % of realtime with the audio path
    /// already lean, and this FFT was the single biggest DSP item (a 1024-point
    /// transform every 5.3 ms). Halving the rate halves that cost; the wall-clock
    /// detection latency is preserved exactly by halving <see cref="DwellFrames"/>.</summary>
    public const int Hop = 512;

    /// <summary>Maximum simultaneously planted notches. Six covers a nasty room
    /// without starving speech of gain.</summary>
    public const int MaxNotches = 6;

    /// <summary>Consecutive analysis frames a bin must hold the howl signature
    /// before a notch is planted. 6 frames at the ~10.7 ms hop = ~64 ms — the
    /// same wall-clock dwell as the original 12 × 5.3 ms, at half the FFT cost.
    /// Speech vowels and music harmonics breathe across bins; a Larsen tone
    /// does not.</summary>
    public const int DwellFrames = 6;

    /// <summary>A notch survives this long (ms) without its howl re-appearing,
    /// then is released. Covers the grow-fade-grow pattern of a marginal loop.</summary>
    public const double HoldMs = 1500;

    /// <summary>Prominence (dB) a bin needs over the mean of its ±
    /// <see cref="Neighborhood"/>-bin neighborhood to count as a howl peak.</summary>
    public const double PeakRatioDb = 15;

    /// <summary>Absolute in-bin level floor (dBFS). Below this nothing is
    /// investigated, so background hiss never grows notches.</summary>
    public const double MinHowlDbFs = -40;

    /// <summary>Detection band edges. The floor sits just below the 125 Hz EQ
    /// band: patch 14 prescribes up to +33 dB there, so a Larsen loop at 125 Hz
    /// is reachable and the old 300 Hz floor left the guard blind to it. Below
    /// ~90 Hz lives mains hum (50/60 Hz — one FFT bin down, out of range) and
    /// traffic rumble (tonal-ish, but broadband and never parked 15 dB above
    /// its neighborhood); above 8 kHz the mic and speaker of a phone have
    /// little loop gain left.</summary>
    public const double MinFreqHz = 90;
    public const double MaxFreqHz = 8000;

    /// <summary>Notch shape: RBJ peaking-EQ at −18 dB, Q 30 (≈ 40 Hz wide at
    /// 1.2 kHz) — narrow enough to leave speech alone, wide enough to cover a
    /// howl parked one bin away from the detection bin.</summary>
    public const double NotchQ = 30;
    public const double NotchDepthDb = -18;

    /// <summary>Prominence baseline half-width in bins (± this many).</summary>
    public const int Neighborhood = 16;

    /// <summary>Floor for the per-notch Q (patch 15): a fixed Q of 30 at low
    /// frequencies is a notch a few Hz wide — narrower than one 46.9 Hz FFT
    /// bin, so a howl parked half a bin away would slip past it. The notch
    /// bandwidth is therefore never narrower than 1.5 bins (see
    /// <see cref="DesignNotch"/>); this floor keeps the biquad well-behaved.</summary>
    private const double NotchMinQ = 4;

    /// <summary>Streak decay per analysis frame (patch 15): 6 per ~10.7 ms is
    /// the same wall-clock decay rate the original 3 per ~5.3 ms kept, so a
    /// candidate dies just as fast when its peak moves away.</summary>
    private const int StreakDecay = 6;

    private readonly int _sampleRate;
    private readonly int _frameSize;
    private readonly int _hop;
    private readonly int _dwellFrames;
    private readonly double _holdMs;
    private readonly double _peakRatioDb;
    private readonly double _minHowlDbFs;
    private readonly double _hopMs;
    private readonly int _kMin, _kMax;
    private readonly float _levelNorm;      // 20·log10(4/N) — bin power → dBFS offset

    // FFT machinery (allocated once; zero steady-state allocation)
    private readonly float[] _window;       // Hann
    private readonly float[] _re, _im;      // FFT work buffers
    private readonly int[] _rev;            // bit-reversal permutation
    private readonly float[] _cosT, _sinT;  // twiddle tables

    // Raw-signal history (circular, FrameSize long) + hop accounting
    private readonly float[] _hist;
    private int _histFill;
    private int _histHead;                  // next write position
    private int _sinceHop;

    // Detection state
    private readonly float[] _pow;          // power spectrum of the last frame
    private readonly int[] _streak;         // consecutive howl frames per bin

    // Planted notches (fixed slots; null = free)
    private sealed class Notch
    {
        public int Bin;
        public double HoldLeftMs;
        public float B0, B1, B2, A1, A2;    // normalized DF-I coefficients
        public float X1, X2, Y1, Y2;        // DF-I state
    }

    private readonly Notch?[] _notches = new Notch?[MaxNotches];
    private int _activeNotches;

    private volatile bool _enabled = true;

    /// <summary>Whether the howl guard is in the chain. False bypasses Process
    /// bit-exactly (the buffer is returned untouched) and clears the planted
    /// notch bank on the first disabled burst — the audio thread owns the
    /// clear, so no cross-thread state juggling. Default on (Phase 5.1's
    /// sound); Settings flips it at runtime (Patch 38). While off, the howl
    /// auto-duck sees an empty notch bank and never engages.</summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>Raised on the audio thread whenever a notch is planted or released —
    /// one small payload per event, which is rare by design.</summary>
    public event EventHandler<HowlGuardEvent>? GuardChanged;

    public FeedbackSuppressorStage(int sampleRate,
        int frameSize = FrameSize, int hop = Hop, int dwellFrames = DwellFrames,
        double holdMs = HoldMs, double peakRatioDb = PeakRatioDb,
        double minHowlDbFs = MinHowlDbFs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (frameSize < 128 || frameSize > 16384 || (frameSize & (frameSize - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(frameSize),
                "frameSize must be a power of two between 128 and 16384.");
        if (hop <= 0 || hop > frameSize)
            throw new ArgumentOutOfRangeException(nameof(hop), "hop must be in (0, frameSize].");
        if (dwellFrames < 1)
            throw new ArgumentOutOfRangeException(nameof(dwellFrames));
        if (!double.IsFinite(holdMs) || holdMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(holdMs));
        if (!double.IsFinite(peakRatioDb) || peakRatioDb <= 0)
            throw new ArgumentOutOfRangeException(nameof(peakRatioDb));
        if (!double.IsFinite(minHowlDbFs))
            throw new ArgumentOutOfRangeException(nameof(minHowlDbFs));

        _sampleRate = sampleRate;
        _frameSize = frameSize;
        _hop = hop;
        _dwellFrames = dwellFrames;
        _holdMs = holdMs;
        _peakRatioDb = peakRatioDb;
        _minHowlDbFs = minHowlDbFs;
        _hopMs = hop * 1000.0 / sampleRate;
        _levelNorm = (float)(20 * Math.Log10(4.0 / frameSize));   // 10·log₁₀(pow) + this = dBFS

        int bins = frameSize / 2 + 1;
        _kMin = Math.Max(2, (int)Math.Ceiling(MinFreqHz * frameSize / sampleRate));
        _kMax = Math.Min(bins - 2, (int)Math.Floor(MaxFreqHz * frameSize / sampleRate));
        if (_kMax < _kMin) (_kMin, _kMax) = (2, bins - 2);   // degenerate sample rates → full band

        _window = new float[frameSize];
        for (int i = 0; i < frameSize; i++)
            _window[i] = 0.5f * (1 - MathF.Cos(2 * MathF.PI * i / frameSize));

        _re = new float[frameSize];
        _im = new float[frameSize];
        _rev = new int[frameSize];
        int bits = BitCount(frameSize - 1);
        for (int i = 0; i < frameSize; i++)
        {
            int r = 0, v = i;
            for (int b = 0; b < bits; b++) { r = (r << 1) | (v & 1); v >>= 1; }
            _rev[i] = r;
        }
        _cosT = new float[frameSize / 2];
        _sinT = new float[frameSize / 2];
        for (int t = 0; t < frameSize / 2; t++)
        {
            double ang = 2 * Math.PI * t / frameSize;
            _cosT[t] = (float)Math.Cos(ang);
            _sinT[t] = (float)Math.Sin(ang);
        }

        _hist = new float[frameSize];
        _pow = new float[bins];
        _streak = new int[bins];
    }

    /// <summary>How many notches are currently planted.</summary>
    public int ActiveNotchCount => _activeNotches;

    /// <summary>Center frequencies of the planted notches (snapshot, ascending
    /// order). Diagnostics and tests only — allocates.</summary>
    public float[] GetNotchFrequencies()
    {
        var freqs = new float[_activeNotches];
        int n = 0;
        for (int slot = 0; slot < MaxNotches; slot++)
        {
            var notch = _notches[slot];
            if (notch is not null) freqs[n++] = notch.Bin * _sampleRate / (float)_frameSize;
        }
        return freqs;
    }

    /// <summary>Clears history, streaks and all notches — the input switch's
    /// hook (via <see cref="IResettableStage"/>) and a test helper; a device
    /// switch is exactly when stale notch memory must not survive.</summary>
    void IResettableStage.ResetState() => Reset();

    public void Reset()
    {
        Array.Clear(_hist);
        Array.Clear(_streak);
        _histFill = 0;
        _histHead = 0;
        _sinceHop = 0;
        for (int slot = 0; slot < MaxNotches; slot++) _notches[slot] = null;
        _activeNotches = 0;
    }

    public int Process(short[] buffer, int frames)
    {
        // Patch 38 bypass: the whole guard out of the chain, bit-exact. The
        // notch bank is cleared HERE (audio thread) rather than in the Enabled
        // setter (UI thread) — one thread owns all state, the same reason the
        // detector listens to the raw signal below.
        if (!_enabled)
        {
            if (_activeNotches > 0) Reset();
            return frames;
        }

        // 1) Feed the RAW (pre-notch) signal to the detector — a planted notch
        //    removes the howl from the output, and if the detector listened to
        //    the filtered signal it would release the notch and let the howl
        //    regrow in a loop. Listening to the input keeps the notch held.
        for (int i = 0; i < frames; i++)
        {
            _hist[_histHead] = buffer[i] / 32768f;
            _histHead = _histHead + 1 == _frameSize ? 0 : _histHead + 1;
            if (_histFill < _frameSize) _histFill++;
        }
        _sinceHop += frames;
        while (_sinceHop >= _hop)
        {
            Analyze();
            _sinceHop -= _hop;
        }

        // 2) Suppress: cascade the planted notches through the burst in place.
        if (_activeNotches > 0)
        {
            for (int i = 0; i < frames; i++)
            {
                float x = buffer[i] / 32768f;
                for (int slot = 0; slot < MaxNotches; slot++)
                {
                    var n = _notches[slot];
                    if (n is null) continue;
                    float y = n.B0 * x + n.B1 * n.X1 + n.B2 * n.X2 - n.A1 * n.Y1 - n.A2 * n.Y2;
                    n.X2 = n.X1; n.X1 = x;
                    n.Y2 = n.Y1; n.Y1 = y;
                    x = y;
                }
                int scaled = (int)MathF.Round(x * 32768f);
                // saturate, don't wrap — a wrapped short is a polarity flip
                buffer[i] = (short)Math.Clamp(scaled, -32768, 32767);
            }
        }

        return frames;
    }

    // ---- detection ---------------------------------------------------------

    private void Analyze()
    {
        // Window the last FrameSize samples out of the circular history.
        for (int i = 0; i < _frameSize; i++)
        {
            int idx = _histHead - _frameSize + i;
            if (idx < 0) idx += _frameSize;
            _re[i] = _hist[idx] * _window[i];
            _im[i] = 0;
        }
        Fft();

        int bins = _pow.Length;
        for (int k = 0; k < bins; k++) _pow[k] = _re[k] * _re[k] + _im[k] * _im[k];

        // Candidate scan: local max, prominent over its neighborhood, loud enough.
        for (int k = _kMin; k <= _kMax; k++)
        {
            float p = _pow[k];
            bool isPeak = p > _pow[k - 1] && p > _pow[k + 1] && p >= _pow[k - 2] && p >= _pow[k + 2];

            if (!isPeak)
            {
                if (_streak[k] > 0) _streak[k] = Math.Max(0, _streak[k] - StreakDecay);
                continue;
            }

            double mean = NeighborhoodMean(k);
            double ratioDb = 10 * Math.Log10(p / (mean + 1e-12f));
            double levelDbFs = 10 * Math.Log10(p + 1e-12f) + _levelNorm;

            if (ratioDb >= _peakRatioDb && levelDbFs >= _minHowlDbFs)
            {
                // A drifting howl walks its peak to the next bin; carry the
                // streak over so the walk doesn't restart the dwell clock.
                if (_streak[k] == 0 && k > 0 && _streak[k - 1] >= 2) _streak[k] = _streak[k - 1];
                _streak[k]++;
            }
            else if (_streak[k] > 0)
            {
                _streak[k] = Math.Max(0, _streak[k] - StreakDecay);
            }
        }

        ManageNotches();
    }

    private double NeighborhoodMean(int k)
    {
        double sum = 0;
        int count = 0;
        for (int j = k - Neighborhood; j <= k + Neighborhood; j++)
        {
            if (j < 0 || j >= _pow.Length) continue;
            if (Math.Abs(j - k) <= 2) continue;   // the peak's own skirt must not vote
            sum += _pow[j];
            count++;
        }
        return count > 0 ? sum / count : 0;
    }

    private void ManageNotches()
    {
        double binHz = _sampleRate / (double)_frameSize;

        // 1) Refresh, follow, or expire each planted notch.
        for (int slot = 0; slot < MaxNotches; slot++)
        {
            var notch = _notches[slot];
            if (notch is null) continue;

            int best = -1;
            float bestPow = 0;
            for (int j = Math.Max(_kMin, notch.Bin - 3);
                 j <= Math.Min(_kMax, notch.Bin + 3); j++)
            {
                if (_streak[j] > 0 && _pow[j] > bestPow) { bestPow = _pow[j]; best = j; }
            }

            if (best >= 0)
            {
                if (best != notch.Bin) DesignNotch(notch, best);
                notch.HoldLeftMs = _holdMs;
            }
            else
            {
                notch.HoldLeftMs -= _hopMs;
                if (notch.HoldLeftMs <= 0)
                {
                    _notches[slot] = null;
                    _activeNotches--;
                    GuardChanged?.Invoke(this, new HowlGuardEvent(
                        notch.Bin * _sampleRate / (float)_frameSize, released: true));
                }
            }
        }

        // 2) Plant new notches on howls not already covered.
        for (int k = _kMin; k <= _kMax; k++)
        {
            if (_streak[k] < _dwellFrames) continue;

            bool covered = false;
            for (int slot = 0; slot < MaxNotches; slot++)
            {
                var notch = _notches[slot];
                if (notch is not null && Math.Abs(notch.Bin - k) <= 3) { covered = true; break; }
            }
            if (covered) continue;

            int free = -1;
            for (int slot = 0; slot < MaxNotches; slot++)
                if (_notches[slot] is null) { free = slot; break; }
            if (free < 0) break;   // all six slots busy — strongest six already planted

            var fresh = new Notch();
            DesignNotch(fresh, k);
            fresh.HoldLeftMs = _holdMs;
            _notches[free] = fresh;
            _activeNotches++;
            GuardChanged?.Invoke(this, new HowlGuardEvent(
                k * _sampleRate / (float)_frameSize, released: false));
        }
    }

    /// <summary>RBJ peaking-EQ biquad with gain <see cref="NotchDepthDb"/> at the
    /// bin's frequency — at f0 the transfer is exactly the depth, skirts fall off
    /// with Q. State resets so old oscillation history can't inject a transient.
    /// Patch 15: the Q is frequency-aware. High bands keep <see cref="NotchQ"/>
    /// (Q 30 ≈ 200 Hz wide at 6 kHz); lower bands widen until the notch covers
    /// at least 1.5 FFT bins — a fixed Q 30 at 140 Hz would be a 4.7 Hz sliver
    /// with the howl parked up to half a bin (23 Hz) away from the detection
    /// bin. A ~70 Hz cut at 500 Hz is still surgical compared with the 1/3-
    /// octave (~115 Hz at 500 Hz) notches of commercial feedback suppressors.</summary>
    private void DesignNotch(Notch n, int bin)
    {
        double f0 = bin * _sampleRate / (double)_frameSize;
        double binHz = _sampleRate / (double)_frameSize;
        double bandwidth = Math.Max(f0 / NotchQ, 1.5 * binHz);
        double q = Math.Clamp(f0 / bandwidth, NotchMinQ, NotchQ);
        double a = Math.Pow(10, NotchDepthDb / 40);
        double w0 = 2 * Math.PI * f0 / _sampleRate;
        double cw = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2 * q);

        double b0 = 1 + alpha * a;
        double b1 = -2 * cw;
        double b2 = 1 - alpha * a;
        double a0 = 1 + alpha / a;
        double a1 = -2 * cw;
        double a2 = 1 - alpha / a;

        n.B0 = (float)(b0 / a0);
        n.B1 = (float)(b1 / a0);
        n.B2 = (float)(b2 / a0);
        n.A1 = (float)(a1 / a0);
        n.A2 = (float)(a2 / a0);
        n.Bin = bin;
        n.X1 = n.X2 = n.Y1 = n.Y2 = 0;
    }

    // ---- FFT ---------------------------------------------------------------

    private void Fft()
    {
        int n = _frameSize;
        for (int i = 0; i < n; i++)
        {
            int j = _rev[i];
            if (i >= j) continue;
            (_re[i], _re[j]) = (_re[j], _re[i]);
            (_im[i], _im[j]) = (_im[j], _im[i]);
        }

        for (int size = 2; size <= n; size <<= 1)
        {
            int half = size >> 1;
            int step = n / size;
            for (int baseIdx = 0; baseIdx < n; baseIdx += size)
            {
                for (int j = baseIdx, t = 0; j < baseIdx + half; j++, t += step)
                {
                    float c = _cosT[t], s = _sinT[t];
                    float tre = _re[j + half] * c + _im[j + half] * s;
                    float tim = _im[j + half] * c - _re[j + half] * s;
                    _re[j + half] = _re[j] - tre;
                    _im[j + half] = _im[j] - tim;
                    _re[j] += tre;
                    _im[j] += tim;
                }
            }
        }
    }

    private static int BitCount(int v)
    {
        int bits = 0;
        while (v > 0) { bits++; v >>= 1; }
        return bits;
    }
}

/// <summary>Payload of <see cref="FeedbackSuppressorStage.GuardChanged"/>:
/// the notch center frequency and whether it was planted or released.</summary>
public sealed class HowlGuardEvent : EventArgs
{
    public HowlGuardEvent(float frequencyHz, bool released)
    {
        FrequencyHz = frequencyHz;
        Released = released;
    }

    /// <summary>Notch center frequency in Hz.</summary>
    public float FrequencyHz { get; }

    /// <summary>True when the notch was released (howl gone), false when planted.</summary>
    public bool Released { get; }
}
