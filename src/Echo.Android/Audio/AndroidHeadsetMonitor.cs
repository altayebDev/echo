using Android.App;
using Android.Content;
using Android.Media;
using Echo.Core.Audio;

namespace Echo.Android.Audio;

/// <summary>
/// Android headset detection for the EQ editor's feedback guard: any output
/// device that is a headset (wired, USB or Bluetooth A2DP/SCO) counts as
/// "safe to preview". Uses AudioManager.GetDevices — the modern replacement
/// for the removed IsWiredHeadsetOn/IsBluetoothA2dpOn flags. A failure is
/// treated as "not connected" — the editor only uses this to decide whether
/// previewing is allowed.
/// </summary>
public sealed class AndroidHeadsetMonitor : IHeadsetMonitor
{
    public bool IsHeadsetConnected
    {
        get
        {
            var manager = Application.Context.GetSystemService(Context.AudioService) as AudioManager;
            if (manager is null) return false;

            try
            {
                AudioDeviceInfo[]? outputs = manager.GetDevices(GetDevicesTargets.Outputs);
                if (outputs is null) return false;

                foreach (AudioDeviceInfo device in outputs)
                {
                    // USB-C headsets report AudioDeviceType.UsbHeadset from
                    // Android 26 only; the version guard keeps CA1416 quiet on
                    // the minSdk 23 floor.
                    if (OperatingSystem.IsAndroidVersionAtLeast(26) &&
                        device.Type == AudioDeviceType.UsbHeadset)
                    {
                        return true;
                    }

                    switch (device.Type)
                    {
                        case AudioDeviceType.WiredHeadset:
                        case AudioDeviceType.WiredHeadphones:
                        case AudioDeviceType.BluetoothA2dp:
                        case AudioDeviceType.BluetoothSco:
                            return true;
                    }
                }
            }
            catch
            {
                // An unusual device or a future API change must never crash the
                // app — the editor then shows the default (blocked) behaviour.
            }

            return false;
        }
    }
}
