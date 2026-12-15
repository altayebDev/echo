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

        services.AddSingleton<AudioPipeline>(sp =>
            new AudioPipeline(
                sp.GetRequiredService<IMicrophoneSource>(),
                sp.GetRequiredService<IHeadsetSink>(),
                AudioFormat.Mono16Bit48k,
                stages:
                [
                    sp.GetRequiredService<AmbientClassifierStage>(),
                    sp.GetRequiredService<EqualizerStage>(),
                    sp.GetRequiredService<CompressorStage>(),
                    sp.GetRequiredService<GainStage>(),
                    sp.GetRequiredService<SoftLimiterStage>(),
                ]));

        // Same instance, exposed under the port the ViewModel consumes.
        services.AddSingleton<IAudioEngine>(sp => sp.GetRequiredService<AudioPipeline>());

        // Phase 4.4: mic → speaker round-trip measurement (Settings page).
        services.AddSingleton<ILatencyProbe>(sp => new LatencyProbe(
            sp.GetRequiredService<IMicrophoneSource>(),
            sp.GetRequiredService<IHeadsetSink>(),
            AudioFormat.Mono16Bit48k));

        // Headset detection for the EQ editor's feedback guard.
        services.AddSingleton<IHeadsetMonitor, DesktopHeadsetMonitor>();
    }
}
