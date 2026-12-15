using System;
using System.IO;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Echo.Desktop.Audio;

/// <summary>The desktop head's contribution to the composition root: where the ports
/// defined in Echo.Core finally meet real hardware.</summary>
public static class PortAudioModule
{
    public static void Register(IServiceCollection services)
    {
        // Shared instance: the pipeline reads Gain while processing samples,
        // HomeViewModel's slider writes it from the UI thread.
        services.AddSingleton<GainStage>();

        // Shared instance: the EQ page and EqProfileService drive band gains
        // and Q through Equalizer.SetBandGain / SetQ (thread-safe snapshots).
        services.AddSingleton<EqualizerStage>(sp => new EqualizerStage(AudioFormat.Mono16Bit48k.SampleRate));

        // Shared instance: Phase 5.2 per-band compression (WDRC), between the EQ
        // and the master gain — it must see the EQ-shaped signal but act
        // input-referred, before the master boost. Quiet bands keep their boost,
        // loud bands give some back; the limiter stays last as the safety net.
        services.AddSingleton<CompressorStage>(sp => new CompressorStage(AudioFormat.Mono16Bit48k.SampleRate));

        // Shared instance: Phase 4.4 safety limiter, LAST in the chain (after the
        // master boost) so it sees the signal the headset is about to receive.
        services.AddSingleton<SoftLimiterStage>(sp => new SoftLimiterStage(AudioFormat.Mono16Bit48k.SampleRate));

        // Shared instance: Phase 5.1 ambient scene classifier, FIRST in the chain —
        // analysis-only (bit-exact passthrough), it measures the RAW mic signal so
        // the scene decision hears the room, not the EQ/master-volume output.
        services.AddSingleton<AmbientClassifierStage>(sp =>
            new AmbientClassifierStage(AudioFormat.Mono16Bit48k.SampleRate));

        // Shared ports: the pipeline and the Settings latency probe both drive the
        // same PortAudio in/out pair (never simultaneously — the probe refuses to
        // run while the engine is not stopped).
        services.AddSingleton<IMicrophoneSource>(sp => new PortAudioSource(AudioFormat.Mono16Bit48k));
        services.AddSingleton<IHeadsetSink>(sp => new PortAudioSink(AudioFormat.Mono16Bit48k));

        // Phase 5.3: the second input — Windows WASAPI loopback. Keyed, because
        // the mic stays the default IMicrophoneSource the latency probe drives.
        services.AddKeyedSingleton<IMicrophoneSource>("systemAudio",
            (sp, _) => new WasapiLoopbackSource(AudioFormat.Mono16Bit48k));

        // One shared stage array: both pipelines run the identical chain on the
        // same singletons (they never run simultaneously — the selector stops
        // one before starting the other), and the selector resets the filter
        // state on a switch. Order matters: Classifier → EQ → Compressor →
        // Gain → Limiter (Phase 5.1/4.x/5.2 ordering notes on each stage).
        services.AddSingleton<IAudioStage[]>(sp =>
        {
            var classifier = sp.GetRequiredService<AmbientClassifierStage>();
            var eq = sp.GetRequiredService<EqualizerStage>();
            var compressor = sp.GetRequiredService<CompressorStage>();
            var gain = sp.GetRequiredService<GainStage>();
            var limiter = sp.GetRequiredService<SoftLimiterStage>();
            return new IAudioStage[] { classifier, eq, compressor, gain, limiter };
        });

        // Two pipelines over the same sink and stages: microphone capture, and
        // (Phase 5.3) the system-audio loopback. Pace lines go to the console —
        // the desktop head runs from a terminal, and the trial report needs them.
        services.AddKeyedSingleton<AudioPipeline>("microphone", (sp, _) => new AudioPipeline(
            sp.GetRequiredService<IMicrophoneSource>(),
            sp.GetRequiredService<IHeadsetSink>(),
            AudioFormat.Mono16Bit48k,
            stages: sp.GetRequiredService<IAudioStage[]>(),
            diagnosticLog: Console.WriteLine));

        services.AddKeyedSingleton<AudioPipeline>("systemAudio", (sp, _) => new AudioPipeline(
            sp.GetRequiredKeyedService<IMicrophoneSource>("systemAudio"),
            sp.GetRequiredService<IHeadsetSink>(),
            AudioFormat.Mono16Bit48k,
            stages: sp.GetRequiredService<IAudioStage[]>(),
            diagnosticLog: Console.WriteLine));

        // Phase 5.3: the input selector is the IAudioEngine the UI talks to —
        // it makes the two pipelines mutually exclusive, resets the shared
        // stages' filter state on a switch, and forwards engine state to the
        // ViewModels unchanged.
        services.AddSingleton<AudioInputSelector>(sp => new AudioInputSelector(
            sp.GetRequiredKeyedService<AudioPipeline>("microphone"),
            sp.GetRequiredKeyedService<AudioPipeline>("systemAudio"),
            sp.GetRequiredService<IAudioStage[]>()));

        services.AddSingleton<IAudioEngine>(sp => sp.GetRequiredService<AudioInputSelector>());

        // Phase 4.4: mic → speaker round-trip measurement (Settings page).
        services.AddSingleton<ILatencyProbe>(sp => new LatencyProbe(
            sp.GetRequiredService<IMicrophoneSource>(),
            sp.GetRequiredService<IHeadsetSink>(),
            AudioFormat.Mono16Bit48k));

        // Headset detection for the EQ editor's feedback guard.
        services.AddSingleton<IHeadsetMonitor, DesktopHeadsetMonitor>();
    }
}
