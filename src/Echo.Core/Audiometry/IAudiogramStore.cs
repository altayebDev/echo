// src/Echo.Core/Audiometry/IAudiogramStore.cs
namespace Echo.Core.Audiometry;

public interface IAudiogramStore
{
    Audiogram Load(AudiogramKind kind);   // falls back to Seed() when missing/corrupt
    void Save(Audiogram audiogram);
}
