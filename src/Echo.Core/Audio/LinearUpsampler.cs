// src/Echo.Core/Audio/LinearUpsampler.cs

namespace Echo.Core.Audio;

/// <summary>
/// Integer-ratio linear upsampler for PCM16 streams — the bridge that lets a
/// capture device opened at its NATIVE rate feed a pipeline running at the
/// port contract's rate.
///
/// Why it exists (patch 27, tenth device report): pinning the microphone to
/// the Bluetooth SCO device (patch 26's routing) exposed the HFP link's true
/// bandwidth — 8 kHz CVSD or 16 kHz mSBC, never 48 kHz. Opening the AudioRecord
/// at 48 kHz over that link asks the device HAL to resample 16k→48k in real
/// time, and the report's Huawei HAL could not sustain it: every 10 ms of
/// audio took ~14 ms to deliver, the pipeline paced at 71 % (34.4 k of
/// 48 k frames/s), the ring starved 2508 times and the sink underran 3112
/// times in one session. The fix lives on OUR side of the HAL boundary:
/// open the capture at the SCO-native rate (cheap or no HAL resampling) and
/// resample in managed code, where the cost is a few multiplies per frame on
/// the echo-mic thread — a thread with 10 ms of slack per burst and, as the
/// report shows, 30 ms of headroom to spare.
///
/// The transform is exact linear interpolation at an integer ratio (Step =
/// OutputRate / InputRate, ≥ 2): between every two consecutive input samples
/// it emits Step samples of the straight line connecting them, both endpoints
/// included. The very first sample of the stream primes the interpolator and
/// is emitted verbatim; from then on every input sample yields exactly Step
/// output samples, so a chunked feed and a whole-signal feed produce
/// identical output. A 16 000 Hz stream of N frames becomes 1 + 3·(N−1)
/// frames at 48 000 Hz — the missing Step−1 samples are the priming offset,
/// ~40 µs of audio per session and, next to the ~979 ms the SCO sink buffer
/// runs, beyond inaudible.
///
/// Intended for one thread (the capture loop); the instance carries phase
/// state and is deliberately not thread-safe. Mono PCM16 only — 1 short = 1
/// frame, which keeps the arithmetic in int range (|delta| ≤ 65535, ×Step ≤ 6).
/// </summary>
public sealed class LinearUpsampler
{
    public int InputRate { get; }
    public int OutputRate { get; }
    /// <summary>The exact integer ratio: 16 k → 48 k is 3, 8 k → 48 k is 6.</summary>
    public int Step { get; }

    private short _prev;
    private bool _primed;

    public LinearUpsampler(int inputRate, int outputRate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inputRate, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(outputRate, 1);
        if (outputRate <= inputRate || outputRate % inputRate != 0)
            throw new ArgumentException(
                $"Upsampling needs an integer ratio ≥ 2: {inputRate} → {outputRate} does not qualify.",
                nameof(outputRate));

        InputRate = inputRate;
        OutputRate = outputRate;
        Step = outputRate / inputRate;
    }

    /// <summary>Largest number of frames <see cref="Transform"/> can write for
    /// a read of <paramref name="inputCount"/> input frames — size the staging
    /// buffer once with this.</summary>
    public int MaxOutputFrames(int inputCount) => inputCount * Step;

    /// <summary>Resamples <paramref name="inputCount"/> frames from
    /// <paramref name="input"/> and writes the interpolated frames into
    /// <paramref name="output"/>; returns how many frames were written.
    /// Output must be sized by <see cref="MaxOutputFrames"/>. Crosses read
    /// boundaries seamlessly: the last input frame of one call interpolates
    /// into the first frame of the next.</summary>
    public int Transform(short[] input, int inputCount, short[] output)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfLessThan(inputCount, 0);
        if (output.Length < inputCount * Step)
            throw new ArgumentException(
                $"Output holds {output.Length} frames; a read of {inputCount} can emit up to {inputCount * Step}.",
                nameof(output));

        int written = 0;
        for (int i = 0; i < inputCount; i++)
        {
            short s = input[i];
            if (!_primed)
            {
                _primed = true;   // the first sample anchors the line — nothing to interpolate toward yet
                _prev = s;
                output[written++] = s;
                continue;
            }

            int delta = s - _prev;
            for (int j = 1; j <= Step; j++)
                output[written++] = (short)(_prev + delta * j / Step);
            _prev = s;
        }
        return written;
    }

    /// <summary>Forgets the stream: the next Transform primes again. Used when
    /// a reopened capture device (the SCO rate probe) starts a fresh stream.</summary>
    public void Reset()
    {
        _primed = false;
        _prev = 0;
    }
}
