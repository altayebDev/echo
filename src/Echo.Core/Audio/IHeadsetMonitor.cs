// src/Echo.Core/Audio/IHeadsetMonitor.cs
namespace Echo.Core.Audio;

/// <summary>Answers "are headphones (wired or Bluetooth) attached right now?".
/// The EQ editor's live preview refuses to run without them: the pipeline
/// feeds the microphone straight to the output, and an open speaker turns
/// that into an acoustic feedback howl. Platforms that cannot detect the
/// output kind return true (the editor still shows the safety hint).</summary>
public interface IHeadsetMonitor
{
    bool IsHeadsetConnected { get; }
}
