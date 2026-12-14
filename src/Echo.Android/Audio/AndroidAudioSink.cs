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
/// </summary>
internal sealed class AndroidAudioSink : IHeadsetSink, ISinkTelemetry, IDisposable
{
    private const string Tag = "echo";
    private AudioTrack? _track;

    private int _bufferFrames;
    private long _writtenFrames;
    private int _underruns;
    private int _lastLoggedUnderruns;
    private long _startTs;

    private bool _playing;

    public AudioFormat Format { get; }

    public AndroidAudioSink(AudioFormat format) => Format = format;

    // ---- ISinkTelemetry ----------------------------------------------------

    public int BufferFrames => _bufferFrames;

    public int UnderrunCount => _underruns;

    /// <summary>Frames currently queued for playback: everything written minus
    /// what wall-clock playback has consumed since Play(). Clamped to [0, buffer].</summary>
    public int EstimatedBufferedFrames
    {
        get
        {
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
        _lastLoggedUnderruns = 0;
        _track = track;
        _playing = false;
        // No silence priming: the pipeline pre-rolls REAL audio and the first
        // Write starts Play() with a fed buffer (patch 12).
        Log.Info(Tag, $"[echo] headset started · AudioTrack {Format.SampleRate} Hz mono PCM16 · buffer {bufferBytes} B ({_bufferFrames} frames) · pre-roll by pipeline");
    }

    public void Write(short[] buffer, int frames)
    {
        if (_track is null)
            throw new InvalidOperationException("AndroidAudioSink.Write called before Start().");

        if (!_playing)
        {
            try
            {
                _track.Play();                    // starts on first real audio, not on Start()
                _playing = true;
                _startTs = Stopwatch.GetTimestamp();   // playback clock starts here, not at Start()
            }
            catch (Exception ex)
            {
                _track.Release();
                _track = null;
                throw new InvalidOperationException("AudioTrack refused to start on first write.", ex);
            }
        }

        int written = _track.Write(buffer, 0, frames);   // blocks while playback drains the buffer
        _writtenFrames += frames;
        if (OperatingSystem.IsAndroidVersionAtLeast(24))
            _underruns = _track.UnderrunCount;   // API 24+; stays 0 below, so no false logging
        if (_underruns != _lastLoggedUnderruns)
        {
            Log.Info(Tag, $"[echo] underrun delta +{_underruns - _lastLoggedUnderruns} (total {_underruns}) at t={Stopwatch.GetElapsedTime(_startTs).TotalMilliseconds:F0} ms");
            _lastLoggedUnderruns = _underruns;
        }
        if (written < 0)
            throw new InvalidOperationException($"AudioTrack.Write failed with code {written}.");
        if (written < frames)
            throw new InvalidOperationException($"AudioTrack.Write short write: {written}/{frames} frames.");
    }

    public void Stop()
    {
        _playing = false;
        if (OperatingSystem.IsAndroidVersionAtLeast(24) && _track is not null)
        {
            try { _underruns = _track.UnderrunCount; } catch { /* diagnostic sugar only */ }
        }
        try { _track?.Stop(); } catch { /* best-effort teardown */ }
        try { _track?.Release(); } catch { /* best-effort teardown */ }
        _track = null;
        Log.Info(Tag, $"[echo] headset stopped · underruns: {_underruns}");
    }

    public void Dispose() => Stop();
}
