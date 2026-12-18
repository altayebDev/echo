using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Echo.Core.Audiometry;
using Echo.Core.Audio;
using Echo.Core.Audio.Pipeline;
using Echo.Core.Composition;
using Echo.Core.Settings;
using Echo.Core.ViewModels;
using Echo.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Echo;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // The shared composition root (Echo.Core) - both heads contribute their
        // platform adapters through EchoComposition.PlatformConfiguration.
        IServiceProvider services = EchoComposition.BuildServiceProvider();

        // Phase 4.3: seed the auto EQ profiles on first run and put the active
        // profile's gains on the pipeline EQ before the first page appears.
        // Phase 5.4: the EQ boost ceiling rides along (read from settings
        // inside ApplyActiveToEngine, clamped defensively at the store).
        services.GetRequiredService<EqProfileService>().Initialize();

        // Phase 5.1: ambient auto-switching - after the autos exist, so the
        // service can always find its Everyday/Party targets.
        services.GetRequiredService<AmbientAutoSwitchService>().Initialize();

        // Phase 5.4: restore what persisted, once, head-agnostic. The volume
        // (and its ceiling) restore inside HomeViewModel's construction; the
        // EQ ceiling applies with every profile push. These three are the
        // leftovers: compression on/off, classifier sensitivity, last input.
        IAppSettings settings = services.GetRequiredService<IAppSettings>();
        services.GetRequiredService<CompressorStage>().Enabled = settings.CompressionEnabled;
        services.GetRequiredService<AmbientClassifierStage>().SensitivityOffsetDb =
            settings.AmbientSensitivityOffsetDb;

        // Patch 38: the signal-chain switches restore the same way — flip the
        // live stages before the first page appears. GetService (not
        // Required): the desktop head registers a limiter but no howl guard
        // and no auto-duck, so two of the three singletons legitimately do
        // not exist there; the setting stays persisted for the next Android
        // session and the desktop toggle hides itself in Settings.
        if (services.GetService<FeedbackSuppressorStage>() is { } guard)
            guard.Enabled = settings.HowlGuardEnabled;
        if (services.GetService<HowlAutoDuck>() is { } duck)
            duck.Enabled = settings.HowlAutoDuckEnabled;
        if (services.GetService<SoftLimiterStage>() is { } limiter)
            limiter.Enabled = settings.LimiterEnabled;

        AudioInputSelector selector = services.GetRequiredService<AudioInputSelector>();
        if (settings.LastInputMode == AudioInputMode.SystemAudio)
        {
            // Same gate a manual switch passes: system audio needs a headset.
            // Without one the input stays the microphone (the persisted mode
            // is kept — the next launch with headphones restores it again).
            IHeadsetMonitor? headset = services.GetService<IHeadsetMonitor>();
            if (headset?.IsHeadsetConnected ?? true) selector.SwitchTo(AudioInputMode.SystemAudio);
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow
            {
                DataContext = services.GetRequiredService<ShellViewModel>(),
            };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime single)
        {
            single.MainView = new ShellView
            {
                DataContext = services.GetRequiredService<ShellViewModel>(),
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
