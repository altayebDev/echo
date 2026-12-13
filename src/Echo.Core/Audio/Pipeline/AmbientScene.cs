// src/Echo.Core/Audio/Pipeline/AmbientScene.cs
namespace Echo.Core.Audio.Pipeline;

/// <summary>The two listening scenes the Phase 5.1 classifier distinguishes.
/// Quiet → the Everyday profile; Loud → the Party profile. A richer taxonomy
/// (speech-in-noise, music) can grow later without changing the switching
/// machinery — only this enum and the profile mapping would widen.</summary>
public enum AmbientScene { Quiet, Loud }

/// <summary>Raised by <see cref="AmbientClassifierStage"/> when the scene
/// decision changes. <see cref="LevelDb"/> is the window-mean level that
/// drove the decision — useful for UI status and on-device threshold tuning.</summary>
public sealed record AmbientSceneChange(AmbientScene NewScene, float LevelDb);
