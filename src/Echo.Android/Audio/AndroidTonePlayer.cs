// src/Echo.Android/Audio/AndroidTonePlayer.cs

using Android.Media;
using Android.Util;
using Echo.Core.Audiometry.HearingTest;
using AndroidFormat = Android.Media.AudioFormat;

namespace Echo.Android.Audio;

/// <summary>
/// Patch 35: the hearing test's stimulus path — one private AudioTrack beside
/// the pipeline's sink, the "separate, quiet output path" the ITonePlayer
/// contract describes. The engine loop is untouched: two tracks mix at the
/// system level, and the session's tones ride the media stream — the volume
/// the session copy tells the user to set once, before measuring.
///
/// Level → amplitude is deliberately uncoupled from SPL: 120 dB HL renders at
/// full scale and every 5 dB step divides the amplitude by the same factor
/// (10^((level−120)/20)). No two earphones produce the same SPL at the same
/// digital level, so thresholds are device-relative — their SHAPE is what the
/// half-gain prescription consumes, and any uniform offset lands on the
/// volume knob. PCM float (not 16-bit) is what keeps that honest: at 16 bits
/// the whole bottom of the audiometric range quantizes to digital silence
/// (the −90 dB floor sits right at the 30 dB start level), which would bias
/// every normal-hearing threshold upward. Float keeps −10…120 dB HL smooth
/// end to end.
///
/// Presentation shape: the tone warbles (±4 % around the carrier, 2 Hz) so it
/// never sits on a room mode or invites the listener to "carry" a steady
/// sine, and 15 ms raised-cosine fades keep the onset free of clicks — a
/// click is a cue, and cues skew home thresholds. The right-ear flag puts the
/// stimulus in the right channel only; the left channel carries silence (and
/// vice versa).
///
/// Lifecycle: MODE_STATIC, one buffer per presentation, wall-clock end
/// (duration + a 150 ms tail — no state polling to buy, the tone ends when
/// the math says it ends). Abort pauses the track and cancels the wait.
/// Exactly one Ended fires per Play, on a worker thread, failures included —
/// a refused track must still unlock the session, not strand it presenting.
///
/// Patch 36 fixes the only on-device compile error patch 35 shipped:
/// AudioTrack.Write has no three-argument float[] overload in the binding
/// (the shim's invented one let it pass) — the float path takes the
/// four-argument form with WriteMode.Blocking. The class also became
/// IDisposable so CA1001's disposable-field complaint (_flight) has an
/// honest answer instead of a suppression.
///
/// Patch 37 fixes the compile error patch 36 still shipped: the binding
/// flattens Java's nested AudioTrack.WriteMode annotation to a TOP-LEVEL
/// Android.Media.WriteMode enum — neither AudioTrack.WriteMode nor an
/// AudioTrackWriteMode alias exists, so the qualifying prefix was itself
/// the bug. Every other member the class touches was verified against the
/// Mono.Android reference assembly (Microsoft.Android.Ref.36), which now
/// also backs the verification shim, so invented binding names fail the
/// local gate instead of a device build.
/// </summary>
internal sealed class AndroidTonePlayer : ITonePlayer, IDisposable
{
    private const string Tag = "echo";
    private const int SampleRateHz = 48_000;
    private const int FadeMs = 15;
    private const int EndTailMs = 150;
    private const double WarbleDepth = 0.04;     // ±4 % around the carrier
    private const double WarbleRateHz = 2.0;     // two swings per second

    private readonly object _gate = new();
    private float[]? _buffer;                    // reused while one request is in flight
    private AudioTrack? _track;
    private CancellationTokenSource? _flight;
    private bool _playing;

    public bool IsPlaying
    {
        get { lock (_gate) return _playing; }
    }

    public event EventHandler? Ended;

    public void Play(TestToneRequest request)
    {
        lock (_gate)
        {
            if (_playing) return;   // one request in flight — a re-Play is a caller bug
            _playing = true;
            _flight = new CancellationTokenSource();
        }

        CancellationTokenSource flight = _flight!;
        Task.Run(() => RunPresentation(request, flight));
    }

    public void Abort()
    {
        lock (_gate)
        {
            try { _track?.Pause(); } catch { /* best-effort silence */ }
            _flight?.Cancel();
        }
    }

    /// <summary>DI never disposes singletons, so this runs only in tests and
    /// teardown paths — the honest answer to owning a CancellationTokenSource
    /// field (CA1001): abort anything in flight and release the flight.</summary>
    public void Dispose()
    {
        CancellationTokenSource? flight;
        lock (_gate)
        {
            try { _track?.Pause(); } catch { }
            flight = _flight;
            _flight?.Cancel();
        }

        flight?.Dispose();
    }

    private void RunPresentation(TestToneRequest request, CancellationTokenSource flight)
    {
        try
        {
            int frames = SampleRateHz * request.DurationMs / 1000;
            float[] pcm = Render(request, frames);
            AudioTrack track = BuildTrack(pcm.Length * sizeof(float));
            lock (_gate) _track = track;

            if (flight.IsCancellationRequested) return;   // aborted before the mixer ever started

            // The float[] overload is four-argument by binding design (the
            // byte[]/short[] paths own the three-argument forms) — patch 36's
            // on-device fix for the CS1503 the shim could not see. The mode
            // argument is Android.Media.WriteMode, a top-level binding enum:
            // Java's nested AudioTrack.WriteMode annotation is flattened out
            // of existence (patch 37's CS0117 fix), so no qualifier.
            int written = track.Write(pcm, 0, pcm.Length, WriteMode.Blocking);
            if (written < pcm.Length)
            {
                throw new InvalidOperationException($"AudioTrack.Write short write: {written}/{pcm.Length} floats.");
            }

            track.Play();

            long deadline = Environment.TickCount64 + request.DurationMs + EndTailMs;
            while (!flight.IsCancellationRequested && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(20);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, $"[echo] tone presentation failed: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                try { _track?.Pause(); } catch { /* best-effort teardown */ }
                try { _track?.Stop(); } catch { }
                try { _track?.Release(); } catch { }
                _track = null;
                _flight = null;
                _playing = false;
            }

            flight.Dispose();
            Ended?.Invoke(this, EventArgs.Empty);   // exactly once per Play — even on failure
        }
    }

    /// <summary>Synthesizes the warble into the shared stereo buffer. The
    /// phase accumulates across the swing (never resets per sample), so the
    /// tone sweeps smoothly instead of jumping.</summary>
    private float[] Render(TestToneRequest request, int frames)
    {
        int samples = frames * 2;   // stereo interleaved: one frame = L,R
        lock (_gate)
        {
            if (_buffer is null || _buffer.Length < samples)
            {
                _buffer = new float[samples];
            }
        }

        float[] pcm = _buffer;
        double amplitude = Math.Pow(10, (request.LevelDb - 120) / 20.0);
        int fadeFrames = Math.Min(SampleRateHz * FadeMs / 1000, frames / 2);
        double phase = 0;

        for (int i = 0; i < frames; i++)
        {
            double t = (double)i / SampleRateHz;
            double hz = request.Hz * (1 + WarbleDepth * Math.Sin(2 * Math.PI * WarbleRateHz * t));
            phase += 2 * Math.PI * hz / SampleRateHz;

            // Raised-cosine fade in and out: no click at either edge.
            double envelope = 1;
            if (fadeFrames > 0)
            {
                if (i < fadeFrames)
                {
                    envelope = 0.5 * (1 - Math.Cos(Math.PI * i / fadeFrames));
                }
                else if (i >= frames - fadeFrames)
                {
                    envelope = 0.5 * (1 - Math.Cos(Math.PI * (frames - i) / fadeFrames));
                }
            }

            double s = Math.Clamp(amplitude * envelope * Math.Sin(phase), -1.0, 1.0);

            int o = i * 2;
            if (request.RightEar)
            {
                pcm[o] = 0f;
                pcm[o + 1] = (float)s;
            }
            else
            {
                pcm[o] = (float)s;
                pcm[o + 1] = 0f;
            }
        }

        return pcm;
    }

    private static AudioTrack BuildTrack(int bufferBytes)
    {
        int minBytes = AudioTrack.GetMinBufferSize(SampleRateHz, ChannelOut.Stereo, Encoding.PcmFloat);
        if (minBytes <= 0)
        {
            throw new InvalidOperationException(
                $"AudioTrack.GetMinBufferSize rejected {SampleRateHz} Hz stereo PCM float on this device.");
        }

        bufferBytes = Math.Max(bufferBytes, minBytes);

        var attrBuilder = new AudioAttributes.Builder();
        attrBuilder.SetUsage(AudioUsageKind.Media);
        attrBuilder.SetContentType(AudioContentType.Music);

        var fmtBuilder = new AndroidFormat.Builder();
        fmtBuilder.SetSampleRate(SampleRateHz);
        fmtBuilder.SetEncoding(Encoding.PcmFloat);
        fmtBuilder.SetChannelMask(ChannelOut.Stereo);

        var trackBuilder = new AudioTrack.Builder();
        trackBuilder.SetAudioAttributes(attrBuilder.Build()!);
        trackBuilder.SetAudioFormat(fmtBuilder.Build()!);
        trackBuilder.SetTransferMode(AudioTrackMode.Static);
        trackBuilder.SetBufferSizeInBytes(bufferBytes);

        AudioTrack track = trackBuilder.Build()!;
        Log.Info(Tag, $"[echo] tone track ready · {SampleRateHz} Hz stereo PCM float · static buffer {bufferBytes} B");
        return track;
    }
}
