using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Echo.Android.Audio;

/// <summary>The Android head's contribution to the composition root: where the ports
/// defined in Echo.Core finally meet real hardware.</summary>
public static class AndroidAudioModule
{
    public static void Register(IServiceCollection services)
    {
        // Shared instance: the pipeline reads Gain while processing samples,
        // HomeViewModel's slider writes it from the UI thread.
        services.AddSingleton<GainStage>();

        services.AddSingleton<AudioPipeline>(sp =>
        {
            var source = new AndroidAudioSource(AudioFormat.Mono16Bit48k);
            var sink = new AndroidAudioSink(AudioFormat.Mono16Bit48k);
            return new AudioPipeline(source, sink, AudioFormat.Mono16Bit48k,
                stages: [sp.GetRequiredService<GainStage>()]);
        });

        // Same instance, exposed under the port the ViewModel consumes.
        services.AddSingleton<IAudioEngine>(sp => sp.GetRequiredService<AudioPipeline>());
    }
}
