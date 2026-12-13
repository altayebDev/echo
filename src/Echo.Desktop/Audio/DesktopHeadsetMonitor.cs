using System.Runtime.InteropServices;
using Echo.Core.Audio;

namespace Echo.Desktop.Audio;

/// <summary>
/// Desktop headset detection for the EQ editor's feedback guard. There is no
/// portable way to ask a desktop OS "is the current output a headphone?", so
/// this monitor reports connected — the guard's intent (never route the mic
/// into open speakers) is then enforced by the editor's hint text instead of
/// a hard block. A per-OS probe can replace this in Phase 5 without touching
/// any consumer.
/// </summary>
public sealed class DesktopHeadsetMonitor : IHeadsetMonitor
{
    public bool IsHeadsetConnected => true;
}
