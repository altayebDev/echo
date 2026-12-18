using Android;
using Android.App;
using Android.Content.PM;
using Android.OS;
using Avalonia.Android;
using Echo.Android.Controls;

namespace Echo.Android;

[Activity(
    Label = "echo",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@mipmap/icon",   // Patch 38: the adaptive launcher icon (roundIcon same)
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
    private const int MicPermissionRequestCode = 4201;
    private AndroidMediaButtonController? _mediaButtons;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);   // Avalonia view + DI composition run inside here
        RequestMicPermission();              // kept from the old OnCreate — the only app-specific line it had

        _mediaButtons = new AndroidMediaButtonController(this);   // creates + activates its MediaSession
    }

    protected override void OnResume()
    {
        base.OnResume();
        _mediaButtons?.Activate();   // re-claim routing: a music app may have become the latest active session
    }

    protected override void OnDestroy()
    {
        _mediaButtons?.Dispose();
        _mediaButtons = null;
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
