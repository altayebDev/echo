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

        services.AddSingleton<AudioPipeline>(sp =>
        {
            var source = new PortAudioSource(AudioFormat.Mono16Bit48k);
            var sink = new PortAudioSink(AudioFormat.Mono16Bit48k);
            return new AudioPipeline(source, sink, AudioFormat.Mono16Bit48k,
                stages: [sp.GetRequiredService<EqualizerStage>(), sp.GetRequiredService<GainStage>()]);
        });

        // Same instance, exposed under the port the ViewModel consumes.
        services.AddSingleton<IAudioEngine>(sp => sp.GetRequiredService<AudioPipeline>());

        // Headset detection for the EQ editor's feedback guard.
        services.AddSingleton<IHeadsetMonitor, DesktopHeadsetMonitor>();
    }
}
