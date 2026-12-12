// src/Echo.Core/Audiometry/IEditingWindow.cs
namespace Echo.Core.Audiometry;

public interface IEditingWindow
{
    bool CanEditNormal { get; }
    DateTimeOffset? UntilUtc { get; }
    void EnableFor(TimeSpan duration);    // Settings calls EnableFor(TimeSpan.FromHours(24))
    void Disable();                       // Settings toggle-off: close the window immediately
}
