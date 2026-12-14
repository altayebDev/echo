// src/Echo.Android/Audio/AndroidAudioSink.cs

using System.Diagnostics;
using Android.Media;
using Android.Util;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using AudioFormat = Echo.Core.Audio.AudioFormat;
using AndroidFormat = Android.Media.AudioFormat;

namespace Echo.Android.Audio;

/// <summary>
/// Adapter: headset via AudioTrack in blocking STREAM mode. AudioTrack.Write BLOCKS
/// while playback drains the buffer — the pipeline thread is throttled by real playback,
/// so AudioTrack itself is the clock. That's why there is no producer thread here.
///
/// Patch 12 playback headroom: the buffer grows to 4× the HAL minimum (~170 ms on
/// most devices) and the sink reports its state to the pipeline via ISinkTelemetry —
/// the process loop keeps ~60 ms of audio pre-rolled in the device buffer instead of
/// feeding it just-in-time (the old silence priming + just-in-time feeding starved
/// the mixer at every cycle on this device; see the patch 11 logcat). The level
/// estimate integrates everything written against wall-clock playback: played
/// frames ≈ elapsed seconds × sample rate, so level ≈ written − played. Good to a
/// few ms, which is all the controller needs.
///
/// Patch 13 telemetry cadence: the patch 12 logcat caught the process loop at
/// ~35 600 of 48 000 frames/s (74 %) with the ring full and the device buffer dry —
/// while the headroom controller lived inside its top-up loop from the first
/// underrun to the end of the session (one "sink underrun detected" line, then 525
/// "underrun delta" lines and no pace line until Stop). The per-Write costs were
/// the throttle: every Write polled AudioTrack.UnderrunCount — a server-side query
/// — and logged a logcat line whenever the count moved. 480 frames of audio are
/// 10 ms; ~4 ms of per-Write overhead paces the loop at ~36 k frames/s, the device
/// buffer drains, every mix cycle underruns, every underrun logs — a self-
/// sustaining lockstep that also deleted ~25 % of the mic signal at the ring
/// (816 000 frames written, ~1.09 M played, 602 ring overruns). The sink therefore
/// does nothing per Write but the Write itself: underrun counts are read only when
/// someone asks (the 5 s pace line, stop-time metrics), and playback starts only
/// after the device buffer holds the pre-roll target — Play() on an empty track
/// underruns within one mixer period (underrun #1 at t=4 ms in the logcat), and
/// the written-vs-played deficit that follows is exactly what the headroom
/// controller can never repay. The latency probe gets playAfterFrames: 0 — its
/// blocking-Write-as-clock scheme wants the mixer running from the first burst.
/// </summary>
internal sealed class AndroidAudioSink : IHeadsetSink, ISinkTelemetry, IDisposable
{
    private const string Tag = "echo";
    private AudioTrack? _track;

    private readonly int _playAfterFrames;
    private int _bufferFrames;
    private long _writtenFrames;
    private int _underruns;
    private long _startTs;

    private bool _playing;

    public AudioFormat Format { get; }

    /// <param name="playAfterFrames">Queue this much audio before calling Play(),
    /// so the mixer starts on a fed buffer instead of an empty one. 0 = play on
    /// the very first write (the latency probe).</param>
    public AndroidAudioSink(AudioFormat format, int playAfterFrames = AudioPipeline.DefaultPrimeFrames)
    {
        Format = format;
        _playAfterFrames = Math.Max(0, playAfterFrames);
    }

    // ---- ISinkTelemetry ----------------------------------------------------

    public int BufferFrames => _bufferFrames;

    /// <summary>Read strictly on demand (pace line, stop metrics) — never inside
    /// the audio path. The device-side query is far too costly to pay per Write.</summary>
    public int UnderrunCount
    {
        get
        {
            if (_track is not null && OperatingSystem.IsAndroidVersionAtLeast(24))
            {
                try { _underruns = _track.UnderrunCount; }
                catch { /* keep the last known count */ }
            }
            return _underruns;
        }
    }

    /// <summary>Frames currently queued for playback: everything written minus
    /// what wall-clock playback has consumed since Play(). Clamped to [0, buffer].
    /// Before Play() nothing has been consumed, so the level is simply what has
    /// been written — that is what lets the pipeline fill the device buffer to
    /// the prime target while the mixer is still deferred.</summary>
    public int EstimatedBufferedFrames
    {
        get
        {
            if (!_playing)
                return (int)Math.Clamp(_writtenFrames, 0, _bufferFrames);
            double played = Stopwatch.GetElapsedTime(_startTs).TotalSeconds * Format.SampleRate;
            return (int)Math.Clamp(_writtenFrames - played, 0, _bufferFrames);
        }
    }

    // ---- IHeadsetSink ------------------------------------------------------

    public void Start()
    {
        if (_track is not null) return;

        int minBytes = AudioTrack.GetMinBufferSize(Format.SampleRate, ChannelOut.Mono, Encoding.Pcm16bit);
        if (minBytes <= 0)
            throw new InvalidOperationException(
                $"AudioTrack.GetMinBufferSize rejected {Format.SampleRate} Hz mono PCM16 on this device.");

        int bufferBytes = minBytes * 4;   // ~170 ms on most devices: room for the pre-roll target
        _bufferFrames = bufferBytes / 2;  // mono PCM16: 1 frame = 2 bytes

        var attrBuilder = new AudioAttributes.Builder();
        attrBuilder.SetUsage(AudioUsageKind.Media);
        attrBuilder.SetContentType(AudioContentType.Music);

        var fmtBuilder = new AndroidFormat.Builder();
        fmtBuilder.SetSampleRate(Format.SampleRate);
        fmtBuilder.SetEncoding(Encoding.Pcm16bit);
        fmtBuilder.SetChannelMask(ChannelOut.Mono);

        var trackBuilder = new AudioTrack.Builder();
        trackBuilder.SetAudioAttributes(attrBuilder.Build()!);
        trackBuilder.SetAudioFormat(fmtBuilder.Build()!);
        trackBuilder.SetTransferMode(AudioTrackMode.Stream);
        trackBuilder.SetBufferSizeInBytes(bufferBytes);

        AudioTrack track = trackBuilder.Build()!;
        _startTs = Stopwatch.GetTimestamp();
        _writtenFrames = 0;
        _underruns = 0;
        _track = track;
        _playing = false;
        // No silence priming: the pipeline pre-rolls REAL audio and playback
        // starts only once the device buffer holds the prime target (patch 13).
        Log.Info(Tag, $"[echo] headset started · AudioTrack {Format.SampleRate} Hz mono PCM16 · buffer {bufferBytes} B ({_bufferFrames} frames) · plays after {_playAfterFrames} frames queued");
    }

    public void Write(short[] buffer, int frames)
    {
        AudioTrack track = _track
            ?? throw new InvalidOperationException("AndroidAudioSink.Write called before Start().");

        bool starting = !_playing;
        int written = track.Write(buffer, 0, frames);   // audio lands first — even the very first burst
        _writtenFrames += frames;
        EnsureAccepted(written, frames);

        if (starting && _writtenFrames >= _playAfterFrames)
            StartPlayback(track);   // the mixer starts on a fed buffer, never on an empty one
    }

    private void StartPlayback(AudioTrack track)
    {
        try
        {
            track.Play();
            _playing = true;
            _startTs = Stopwatch.GetTimestamp();   // the playback clock starts with the mixer
        }
        catch (Exception ex)
        {
            track.Release();
            _track = null;
            throw new InvalidOperationException("AudioTrack refused to start.", ex);
        }
        Log.Info(Tag, $"[echo] playback started · {_writtenFrames} frames ({_writtenFrames * 1000.0 / Format.SampleRate:F0} ms) pre-queued");
    }

    private static void EnsureAccepted(int written, int frames)
    {
        if (written < 0)
            throw new InvalidOperationException($"AudioTrack.Write failed with code {written}.");
        if (written < frames)
            throw new InvalidOperationException($"AudioTrack.Write short write: {written}/{frames} frames.");
    }

    public void Stop()
    {
        _playing = false;
        int underruns = UnderrunCount;   // one last read for the summary line
        try { _track?.Stop(); } catch { /* best-effort teardown */ }
        try { _track?.Release(); } catch { /* best-effort teardown */ }
        _track = null;
        Log.Info(Tag, $"[echo] headset stopped · underruns: {underruns}");
    }

    public void Dispose() => Stop();
}
