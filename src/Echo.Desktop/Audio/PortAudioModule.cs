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
        services.AddSingleton<AudioPipeline>(_ =>
        {
            var source = new PortAudioSource(AudioFormat.Mono16Bit48k);
            var sink = new PortAudioSink(AudioFormat.Mono16Bit48k);
            return new AudioPipeline(source, sink, AudioFormat.Mono16Bit48k);
        });

        // Same instance, exposed under the port the ViewModel consumes.
        services.AddSingleton<IAudioEngine>(sp => sp.GetRequiredService<AudioPipeline>());
    }
}
