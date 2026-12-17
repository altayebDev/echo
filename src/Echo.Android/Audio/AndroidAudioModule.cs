using Android.Util;
using Echo.Core.Audiometry.HearingTest;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Echo.Android.Audio;

/// <summary>The Android head's contribution to the composition root: where the ports
/// defined in Echo.Core finally meet real hardware.</summary>
public static class AndroidAudioModule
{
    private const string Tag = "echo";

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

        // Shared instance: Phase 5.1 howl guard, between the master gain and the
        // limiter — it must see the boosted signal that drives the speaker (that
        // is what howls), and pull its notches out before the limiter wastes
        // headroom on them. Patch 12: its plant/release events surface in
        // logcat — until now the event had no subscriber and the guard was
        // invisible in the field.
        services.AddSingleton<FeedbackSuppressorStage>(sp =>
        {
            var guard = new FeedbackSuppressorStage(AudioFormat.Mono16Bit48k.SampleRate);
            guard.GuardChanged += (_, e) => Log.Info(Tag,
                $"[echo] howl guard: notch {(e.Released ? "released" : "planted")} @ {e.FrequencyHz:F0} Hz · active notches {guard.ActiveNotchCount}");
            return guard;
        });

        // Shared instance: Patch 32 (5.5 howl auto-duck) — the belt-and-braces
        // behind the guard. The thirteenth report showed the notch bank riding
        // five of six on this headset, wired and SCO alike; when that crowding
        // holds while the limiter rides its ceiling, this controller ramps the
        // master gain down 3 dB a second to a −12 dB floor and the Home chip
        // names it. The engine-state lambda keeps the poll cheap (the selector
        // singleton already exists) and releases the duck on every stop.
        services.AddSingleton<HowlAutoDuck>(sp => new HowlAutoDuck(
            sp.GetRequiredService<FeedbackSuppressorStage>(),
            sp.GetRequiredService<SoftLimiterStage>(),
            sp.GetRequiredService<GainStage>(),
            engineState: () => sp.GetRequiredService<IAudioEngine>().State,
            log: msg => Log.Info(Tag, msg)));

        // Shared ports: the pipeline and the Settings latency probe both drive the
        // same AudioRecord/AudioTrack pair (never simultaneously — the probe
        // refuses to run while the engine is not stopped). Patch 26: the source
        // reads the phone-mic preference from settings on every Start — the
        // capture device is pinned per Start, not frozen at construction.
        services.AddSingleton<IMicrophoneSource>(sp => new AndroidAudioSource(
            AudioFormat.Mono16Bit48k,
            sp.GetRequiredService<IAppSettings>()));
        // Pipeline sink (patch 13): queues the prime target (~60 ms of real audio)
        // before Play(), so the mixer starts on a fed buffer. Play() on an empty
        // track underruns within one mixer period, and the written-vs-played
        // deficit the underruns create is what the headroom controller can never
        // repay — the patch 12 logcat showed the resulting lockstep for a whole
        // session (816 000 frames written vs ~1.09 M played, 525 underruns).
        services.AddSingleton<IHeadsetSink>(sp =>
            new AndroidAudioSink(AudioFormat.Mono16Bit48k, AudioPipeline.DefaultPrimeFrames));

        // The keyed factory's second slot is the service key itself — the
        // desktop head fills it as (sp, _); a one-parameter lambda does not
        // convert to Func<IServiceProvider, object?, AudioPipeline> (CS1593,
        // found by the first on-device build of 5.3).
        services.AddKeyedSingleton<AudioPipeline>("microphone", (sp, _) =>
            new AudioPipeline(
                sp.GetRequiredService<IMicrophoneSource>(),
                sp.GetRequiredService<IHeadsetSink>(),
                AudioFormat.Mono16Bit48k,
                stages: sp.GetRequiredService<IAudioStage[]>(),
                // Patch 12: pace lines and stop-time metrics in logcat — without
                // them a starved sink is indistinguishable from a slow stage.
                diagnosticLog: msg => Log.Info(Tag, msg)));

        // Phase 5.3: the input selector is the IAudioEngine the UI talks to on
        // both heads. Android has no system-audio capture (WASAPI is Windows-
        // only), so the selector is built without a loopback pipeline:
        // HasSystemAudio stays false, the Home input card hides itself, and
        // SwitchTo(SystemAudio) is a safe no-op — the microphone remains the
        // one and only input.
        services.AddSingleton<IAudioStage[]>(sp =>
        {
            var classifier = sp.GetRequiredService<AmbientClassifierStage>();
            var eq = sp.GetRequiredService<EqualizerStage>();
            var compressor = sp.GetRequiredService<CompressorStage>();
            var gain = sp.GetRequiredService<GainStage>();
            var guard = sp.GetRequiredService<FeedbackSuppressorStage>();
            var limiter = sp.GetRequiredService<SoftLimiterStage>();
            return new IAudioStage[] { classifier, eq, compressor, gain, guard, limiter };
        });

        services.AddSingleton<AudioInputSelector>(sp => new AudioInputSelector(
            sp.GetRequiredKeyedService<AudioPipeline>("microphone"),
            systemAudio: null,
            sp.GetRequiredService<IAudioStage[]>()));

        services.AddSingleton<IAudioEngine>(sp => sp.GetRequiredService<AudioInputSelector>());

        // Phase 4.4: mic → speaker round-trip measurement (Settings page). The
        // probe owns a dedicated sink instance (patch 13): it drives its Write
        // calls as the measurement clock and wants the mixer running from the
        // very first burst — playAfterFrames: 0. The engine is stopped while the
        // probe runs, so the two sinks never contend for the device.
        services.AddSingleton<ILatencyProbe>(sp => new LatencyProbe(
            sp.GetRequiredService<IMicrophoneSource>(),
            new AndroidAudioSink(AudioFormat.Mono16Bit48k, playAfterFrames: 0),
            AudioFormat.Mono16Bit48k));

        // Headset detection for the EQ editor's feedback guard.
        services.AddSingleton<IHeadsetMonitor, AndroidHeadsetMonitor>();

        // Patch 35: the hearing test's stimulus path — a private AudioTrack
        // beside the pipeline sink (the engine loop is untouched; the two mix
        // at the system level). The session VM rides on the player: where a
        // tone player exists the audiogram page's measure card exists, and the
        // desktop head registers neither — its container falls back to the
        // optional parameter's default null and the card hides itself.
        services.AddSingleton<ITonePlayer, AndroidTonePlayer>();
        services.AddSingleton<HearingTestViewModel>();
    }
}
