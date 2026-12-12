// src/Echo.Core/Audiometry/Audiogram.cs
using System.Globalization;

namespace Echo.Core.Audiometry;

public enum AudiogramKind { Patient, Normal }

public sealed record FrequencyThresholds(int Hz, int LeftDb, int RightDb);

public sealed record Audiogram(
    AudiogramKind Kind,
    DateTimeOffset SavedAt,
    IReadOnlyList<FrequencyThresholds> Rows)
{
    // Fixed set — Phase 4 maps these 1:1 onto the 7 EQ bands. Never grow or reorder.
    public static readonly int[] Frequencies = { 250, 500, 1000, 2000, 4000, 6000, 8000 };
    public const int MinDb = -10;
    public const int MaxDb = 120;
    public const int StepDb = 5;

    // Invariant on purpose: chart and table labels must show Western digits
    // ("250", "1000", "4k") on every device locale — CA1305.
    public static string Label(int hz) =>
        hz >= 1000 ? (hz / 1000).ToString(CultureInfo.InvariantCulture) + "k"
                   : hz.ToString(CultureInfo.InvariantCulture);

    public static Audiogram Seed(AudiogramKind kind) => new(
        kind, DateTimeOffset.UtcNow, new[]
        {
            new FrequencyThresholds(250,  10, 10),
            new FrequencyThresholds(500,  10, 10),
            new FrequencyThresholds(1000, 15, 15),
            new FrequencyThresholds(2000, 10, 10),
            new FrequencyThresholds(4000, 15, 15),
            new FrequencyThresholds(6000, 20, 20),
            new FrequencyThresholds(8000, 25, 25),
        });
}
