// tests/Echo.Core.Tests/Audio/AudioInputSelectorTests.cs
using Echo.Core.Audio;
using Echo.Core.Audio.Dsp;
using Echo.Core.Audio.Pipeline;
using Xunit;

namespace Echo.Core.Tests.Audio;

/// <summary>
/// Phase 5.3: the desktop input selector. Two pipelines over the same shared
/// stages and sink must never run together — switching stops the active one,
/// clears the stages' filter memory (parameters survive), and starts the other
/// one immediately. On a head without loopback the switch is a safe no-op.
/// The tests drive REAL AudioPipeline instances over recording fakes, so the
/// start/stop order in the log is the actual call order.
/// </summary>
public sealed class AudioInputSelectorTests
{
    private sealed class RecordingSource(string name, List<string> log) : IMicrophoneSource
    {
        public AudioFormat Format => AudioFormat.Mono16Bit48k;
        public bool ThrowOnStart;
        public int StartCount, StopCount;

        public void Start()
        {
            log.Add($"{name}.Start");
            StartCount++;
            if (ThrowOnStart) throw new InvalidOperationException($"{name} device is busy");
        }

        public void Stop()
        {
            log.Add($"{name}.Stop");
            StopCount++;
        }

        // Silence at full burst rate: the pipeline's pre-roll fills instantly
        // and the loops idle through real audio-free bursts.
        public int Read(short[] buffer, int frames, int timeoutMs)
        {
            Array.Clear(buffer, 0, frames);
            return frames;
        }
    }

    private sealed class RecordingSink(string name, List<string> log) : IHeadsetSink
    {
        public AudioFormat Format => AudioFormat.Mono16Bit48k;
        public void Start() => log.Add($"{name}.Start");
        public void Stop() => log.Add($"{name}.Stop");
        public void Write(short[] buffer, int frames) { }
    }

    private sealed class CountingStage : IAudioStage, IResettableStage
    {
        public int ResetCount;
        public void ResetState() => ResetCount++;
        public int Process(short[] buffer, int frames) => frames;
    }

    private static AudioPipeline Pipeline(IMicrophoneSource source, IHeadsetSink sink, IAudioStage[] stages) =>
        new(source, sink, AudioFormat.Mono16Bit48k, stages: stages, burstFrames: 480);

    [Fact]
    public void Switch_while_stopped_steers_the_next_start()
    {
        var log = new List<string>();
        var mic = new RecordingSource("mic", log);
        var sys = new RecordingSource("sys", log);
        var sink = new RecordingSink("sink", log);
        var stage = new CountingStage();
        var selector = new AudioInputSelector(Pipeline(mic, sink, [stage]), Pipeline(sys, sink, [stage]), [stage]);

        Assert.True(selector.HasSystemAudio);
        Assert.Equal(AudioInputMode.Microphone, selector.Mode);
        Assert.Equal(0, stage.ResetCount);   // no reset while nothing is running

        selector.SwitchTo(AudioInputMode.SystemAudio);

        Assert.Equal(AudioInputMode.SystemAudio, selector.Mode);
        Assert.Empty(log);                   // a stopped switch starts nothing

        selector.Start();

        Assert.Contains("sys.Start", log);
        Assert.DoesNotContain("mic.Start", log);
        Assert.Equal(1, sys.StartCount);
        Assert.Equal(EngineState.Running, selector.State);

        selector.Stop();
    }

    [Fact]
    public void Switch_while_running_stops_the_active_pipeline_first()
    {
        var log = new List<string>();
        var mic = new RecordingSource("mic", log);
        var sys = new RecordingSource("sys", log);
        var sink = new RecordingSink("sink", log);
        var micPipeline = Pipeline(mic, sink, []);
        var sysPipeline = Pipeline(sys, sink, []);
        var selector = new AudioInputSelector(micPipeline, sysPipeline, []);

        selector.Start();                                   // microphone running
        Assert.Equal(EngineState.Running, selector.State);
        Assert.Equal(EngineState.Running, micPipeline.State);
        Assert.Equal(EngineState.Stopped, sysPipeline.State);

        selector.SwitchTo(AudioInputMode.SystemAudio);      // live switch

        // Mutual exclusion, in order: the mic stopped before the loopback started.
        int micStop = log.IndexOf("mic.Stop");
        int sysStart = log.IndexOf("sys.Start");
        Assert.True(micStop >= 0 && sysStart > micStop,
            $"expected mic.Stop before sys.Start, log: {string.Join(", ", log)}");

        Assert.Equal(AudioInputMode.SystemAudio, selector.Mode);
        Assert.Equal(EngineState.Running, selector.State);
        Assert.Equal(EngineState.Stopped, micPipeline.State);
        Assert.Equal(EngineState.Running, sysPipeline.State);

        selector.Stop();
    }

    [Fact]
    public void Filter_state_resets_on_switch_but_parameters_survive()
    {
        var log = new List<string>();
        var mic = new RecordingSource("mic", log);
        var sys = new RecordingSource("sys", log);
        var sink = new RecordingSink("sink", log);

        // A real stage: prescription-driven EQ — parameters are deliberate
        // state, filter memory is not.
        var eqStage = new EqualizerStage(48_000);
        eqStage.Equalizer.SetBandGain(2, -6f);

        var counting = new CountingStage();
        var selector = new AudioInputSelector(
            Pipeline(mic, sink, [eqStage, counting]),
            Pipeline(sys, sink, [eqStage, counting]),
            [eqStage, counting]);

        selector.Start();
        Assert.Equal(0, counting.ResetCount);              // plain running resets nothing

        selector.SwitchTo(AudioInputMode.SystemAudio);

        Assert.Equal(1, counting.ResetCount);              // exactly one reset, on the switch
        Assert.Equal(-6f, eqStage.Equalizer.GetBandGain(2), 5);   // the prescription survives

        selector.Stop();
    }

    [Fact]
    public void State_and_errors_forward_to_the_active_pipeline()
    {
        var log = new List<string>();
        var mic = new RecordingSource("mic", log) { ThrowOnStart = true };
        var sys = new RecordingSource("sys", log);
        var sink = new RecordingSink("sink", log);
        var selector = new AudioInputSelector(Pipeline(mic, sink, []), Pipeline(sys, sink, []), []);

        selector.Start();                                  // mic pipeline cannot open its device

        Assert.Equal(EngineState.Failed, selector.State);
        Assert.NotNull(selector.LastError);
        Assert.Contains("busy", selector.LastError!.Message);

        selector.SwitchTo(AudioInputMode.SystemAudio);     // the other pipeline is healthy
        Assert.Equal(EngineState.Stopped, selector.State);
        Assert.Null(selector.LastError);
    }

    [Fact]
    public void A_head_without_loopback_keeps_the_microphone()
    {
        var log = new List<string>();
        var mic = new RecordingSource("mic", log);
        var sink = new RecordingSink("sink", log);
        var selector = new AudioInputSelector(Pipeline(mic, sink, []), systemAudio: null, []);

        Assert.False(selector.HasSystemAudio);

        Assert.Equal(AudioInputMode.Microphone, selector.SwitchTo(AudioInputMode.SystemAudio));

        Assert.Equal(AudioInputMode.Microphone, selector.Mode);
        Assert.Empty(log);
    }

    [Fact]
    public void Switching_to_the_same_mode_is_a_no_op()
    {
        var log = new List<string>();
        var mic = new RecordingSource("mic", log);
        var sys = new RecordingSource("sys", log);
        var sink = new RecordingSink("sink", log);
        var selector = new AudioInputSelector(Pipeline(mic, sink, []), Pipeline(sys, sink, []), []);

        selector.Start();
        Assert.Equal(AudioInputMode.Microphone, selector.SwitchTo(AudioInputMode.Microphone));
        Assert.Equal(AudioInputMode.SystemAudio, selector.SwitchTo(AudioInputMode.SystemAudio));
        Assert.Equal(AudioInputMode.SystemAudio, selector.SwitchTo(AudioInputMode.SystemAudio));

        Assert.Equal(1, mic.StartCount);
        Assert.Equal(1, mic.StopCount);
        Assert.Equal(1, sys.StartCount);
        Assert.Equal(0, sys.StopCount);

        selector.Stop();
    }

    [Fact]
    public void Mode_changed_fires_once_per_applied_switch()
    {
        var modes = new List<AudioInputMode>();
        var mic = new RecordingSource("mic", []);
        var sys = new RecordingSource("sys", []);
        var sink = new RecordingSink("sink", []);
        var selector = new AudioInputSelector(Pipeline(mic, sink, []), Pipeline(sys, sink, []), []);
        selector.ModeChanged += (_, mode) => modes.Add(mode);

        selector.SwitchTo(AudioInputMode.SystemAudio);
        selector.SwitchTo(AudioInputMode.SystemAudio);     // no-op: no event
        selector.SwitchTo(AudioInputMode.Microphone);

        Assert.Equal([AudioInputMode.SystemAudio, AudioInputMode.Microphone], modes);
    }
}
