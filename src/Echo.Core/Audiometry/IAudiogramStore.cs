// src/Echo.Core/Audiometry/IAudiogramStore.cs
namespace Echo.Core.Audiometry;

public interface IAudiogramStore
{
    Audiogram Load(AudiogramKind kind);   // falls back to Seed() when missing/corrupt
    void Save(Audiogram audiogram);

    /// <summary>Raised after every successful Save (on the caller's thread —
    /// the UI thread in the app). The auto EQ profiles regenerate from it.</summary>
    event EventHandler? Changed;
}
