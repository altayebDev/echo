// src/Echo.Core/Audiometry/IAudiogramStore.cs
namespace Echo.Core.Audiometry;

/// <summary>Stores the patient audiogram (one JSON file per install). The
/// separate normal-hearing audiogram was removed in Patch 14: dB HL is
/// referenced to audiometric zero, so the patient's thresholds alone carry the
/// full prescription input.</summary>
public interface IAudiogramStore
{
    Audiogram Load();   // falls back to Seed() when missing/corrupt
    void Save(Audiogram audiogram);

    /// <summary>Raised after every successful Save (on the caller's thread —
    /// the UI thread in the app). The auto EQ profiles regenerate from it.</summary>
    event EventHandler? Changed;
}
