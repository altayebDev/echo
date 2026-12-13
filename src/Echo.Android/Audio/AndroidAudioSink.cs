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
/// </summary>
internal sealed class AndroidAudioSink : IHeadsetSink, IDisposable
{
    private const string Tag = "echo";
    private AudioTrack? _track;
    
    private int _lastUnderruns;
    private long _startTs;
    
    private bool _playing;

    public AudioFormat Format { get; }

    public AndroidAudioSink(AudioFormat format) => Format = format;

    public void Start()
{
    if (_track is not null) return;

    int minBytes = AudioTrack.GetMinBufferSize(Format.SampleRate, ChannelOut.Mono, Encoding.Pcm16bit);
    if (minBytes <= 0)
        throw new InvalidOperationException(
            $"AudioTrack.GetMinBufferSize rejected {Format.SampleRate} Hz mono PCM16 on this device.");

    int bufferBytes = minBytes * 2;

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

    try
    {
        int silenceFrames = bufferBytes / 4;                       // mono PCM16: bytes/4 = frames
        track.Write(new short[silenceFrames], 0, silenceFrames);   // prime ~245 ms while paused
    }
    catch (Exception ex)
    {
        track.Release();
        throw new InvalidOperationException(
            $"AudioTrack refused to start ({Format.SampleRate} Hz mono PCM16, {bufferBytes} B buffer).", ex);
    }

    _startTs = Stopwatch.GetTimestamp();
    _lastUnderruns = 0;
    _track = track;
    _playing = false;
    Log.Info(Tag, $"[echo] headset started · AudioTrack {Format.SampleRate} Hz mono PCM16 · buffer {bufferBytes} B");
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
        }
        catch (Exception ex)
        {
            _track.Release();
            _track = null;
            throw new InvalidOperationException("AudioTrack refused to start on first write.", ex);
        }
    }

    int written = _track.Write(buffer, 0, frames);   // blocks while playback drains the buffer
    int underruns = 0;
    if (OperatingSystem.IsAndroidVersionAtLeast(24))
        underruns = _track.UnderrunCount;   // API 24+; stays 0 below, so no false logging
    if (underruns != _lastUnderruns)
    {
        Log.Info(Tag, $"[echo] underrun delta +{underruns - _lastUnderruns} (total {underruns}) at t={Stopwatch.GetElapsedTime(_startTs).TotalMilliseconds:F0} ms");
        _lastUnderruns = underruns;
    }
    if (written < 0)
        throw new InvalidOperationException($"AudioTrack.Write failed with code {written}.");
    if (written < frames)
        throw new InvalidOperationException($"AudioTrack.Write short write: {written}/{frames} frames.");
}

public void Stop()
{
    _playing = false;
    int underruns = 0;
    if (OperatingSystem.IsAndroidVersionAtLeast(24))
    {
        try { underruns = _track?.UnderrunCount ?? 0; } catch { /* diagnostic sugar only */ }
    }
    try { _track?.Stop(); } catch { /* best-effort teardown */ }
    try { _track?.Release(); } catch { /* best-effort teardown */ }
    _track = null;
    Log.Info(Tag, $"[echo] headset stopped · underruns: {underruns}");
}

    public void Dispose() => Stop();
}
