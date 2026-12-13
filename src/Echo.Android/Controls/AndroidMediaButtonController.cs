using Android.Content;
using Android.Media.Session;
using Android.Util;
using Android.Views;
using Avalonia.Threading;
using Echo.Core.ViewModels;

namespace Echo.Android.Controls;

/// <summary>
/// Routes the Bluetooth headset's primary (multi-function) button to the
/// Home page's start/stop toggle by holding an active MediaSession.
///
/// How it works: the headset sends AVRCP PLAY/PAUSE; Android delivers those
/// as a KeyEvent to whichever MediaSession is active. We take the raw
/// KeyEvent in OnMediaButtonEvent, log every keycode we see (this is our
/// discovery channel for whether this headset's volume buttons ever reach
/// apps at all), and translate play/pause-family keys into
/// ListeningControls.ToggleListening on the UI thread.
///
/// Lifecycle: construct once in MainActivity.OnCreate, Activate() in OnResume
/// (a music app can steal media buttons while it is the latest active
/// session), Dispose in OnDestroy.
/// </summary>
public sealed class AndroidMediaButtonController : IDisposable
{
    private const string Tag = "echo";   // unified with AndroidAudioSource → one `adb logcat -s echo` filter
    private readonly MediaSession _session;
    private bool _disposed;

    public AndroidMediaButtonController(Context context)
    {
        _session = new MediaSession(context, "EchoListeningSession");
        _session.SetFlags(MediaSessionFlags.HandlesMediaButtons);

        // Android 12+ only routes media buttons to sessions it considers
        // media-capable; a playback state with actions is what qualifies us.
        // The Mono.Android binding marks the fluent setters as returning a
        // nullable Builder, so a chained call would dereference a possibly-null
        // receiver (CS8602 x2) — calling them on a named builder avoids that.
        var builder = new PlaybackState.Builder();
        builder.SetActions(PlaybackState.ActionPlayPause);
        builder.SetState(PlaybackStateCode.Stopped, 0, 0f);
        _session.SetPlaybackState(builder.Build());

        _session.SetCallback(new Callback());
        _session.Active = true;
        Log.Info(Tag, "[echo] media button session active");
    }

    /// <summary>Re-claims media button routing (call from MainActivity.OnResume).</summary>
    public void Activate() => _session.Active = true;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Active = false;
        _session.Release();
    }

    private sealed class Callback : MediaSession.Callback
    {
        public override bool OnMediaButtonEvent(Intent? mediaButtonIntent)
        {
            KeyEvent? key = ExtractKeyEvent(mediaButtonIntent);
            if (key is null)
                return base.OnMediaButtonEvent(mediaButtonIntent!);   // framework declares the parameter non-nullable

            // Discovery log: every keycode the device actually forwards to us.
            Log.Info(Tag, $"[echo] media button: {key.KeyCode} action={key.Action} repeat={key.RepeatCount}");

            if (key.Action != KeyEventActions.Up || key.RepeatCount > 0)
                return true;   // consumed, but act once per physical press

            switch (key.KeyCode)
            {
                case Keycode.MediaPlayPause:
                case Keycode.Headsethook:
                case Keycode.MediaPlay:
                case Keycode.MediaPause:
                    ToggleListening();
                    return true;

                // Volume keys: deliberately NOT handled. The system already maps
                // them to the media stream volume of the active output device,
                // which multiplies with the in-app GainStage. If the discovery log
                // shows they reach us and you want them to drive in-app gain
                // instead, this switch case is where that change goes.
                case Keycode.VolumeUp:
                case Keycode.VolumeDown:
                default:
                    return base.OnMediaButtonEvent(mediaButtonIntent!);   // same here
            }
        }

        private static KeyEvent? ExtractKeyEvent(Intent? intent)
        {
            if (intent is null) return null;

            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                var classifier = Java.Lang.Class.FromType(typeof(KeyEvent));
                return intent.GetParcelableExtra(Intent.ExtraKeyEvent, classifier) as KeyEvent;
            }

            // Legacy single-arg overload: provably only reached below API 33 (CA1422 guard).
            return intent.GetParcelableExtra(Intent.ExtraKeyEvent) as KeyEvent;
        }

        private static void ToggleListening()
        {
            // Media buttons arrive on a binder thread; the ViewModel must be
            // touched on the UI thread (Avalonia requirement).
            Dispatcher.UIThread.Post(() => ListeningControls.ToggleListening?.Invoke());
        }
    }
}
