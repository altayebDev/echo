using PortAudioSharp;

namespace Echo.Desktop.Audio;

/// <summary>
/// PortAudio process-wide gateway. The CLR runs a static constructor exactly once and
/// thread-safely, lazily on first touch — precisely the "initialize the native library
/// once" semantics PortAudio requires. Terminate() is deliberately not called: the OS
/// reclaims everything at process exit, which is the only realistic shutdown in Phase 2.
/// </summary>
internal static class PortAudioRuntime
{
    static PortAudioRuntime()
    {
        PortAudio.Initialize();
    }

    public static void EnsureInitialized()
    {
        // Touching this member forces the type initializer above to run exactly once.
    }
}
