using Android;
using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Media.Session;
using Avalonia.Android;
using Echo.Android.Controls;

namespace Echo.Android;

[Activity(
    Label = "echo",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
    private const int MicPermissionRequestCode = 4201;

    private AndroidMediaButtonController? _mediaButtonController;   // created in OnResume (ctor needs this as Context)
    private MediaSession? _mediaSession;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);   // Avalonia view + DI composition run inside here
        RequestMicPermission();              // kept from the old OnCreate — the only app-specific line it had
    }

    protected override void OnResume()
    {
        base.OnResume();

        _mediaButtonController ??= new AndroidMediaButtonController(this);

        if (_mediaSession is null)
        {
            var session = new MediaSession(this, "echo");

            // Android 12+ only routes media buttons to sessions it considers
            // media-capable; a playback state with actions is what qualifies us.
            session.SetPlaybackState(new PlaybackState.Builder()
                .SetActions(PlaybackState.ActionPlayPause)
                .SetState(PlaybackStateCode.Stopped, 0, 0f)
                .Build());

            session.SetCallback(_mediaButtonController!);   // '!' — assigned just above
            _mediaSession = session;
        }

        _mediaSession.Active = true;
    }

    protected override void OnDestroy()
    {
        if (_mediaSession is not null)
        {
            _mediaSession.Active = false;
            _mediaSession.SetCallback(null);
            _mediaSession.Release();
            _mediaSession.Dispose();
            _mediaSession = null;
        }

        base.OnDestroy();
    }

    private void RequestMicPermission()
    {
        if (CheckSelfPermission(Manifest.Permission.RecordAudio) == Permission.Granted)
            return;

        RequestPermissions(new[] { Manifest.Permission.RecordAudio }, MicPermissionRequestCode);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);

        if (requestCode != MicPermissionRequestCode)
            return;

        Console.WriteLine(grantResults.Length > 0 && grantResults[0] == Permission.Granted
            ? "[echo] mic permission granted"
            : "[echo] mic permission DENIED — Start() will fail until granted");
    }
}
