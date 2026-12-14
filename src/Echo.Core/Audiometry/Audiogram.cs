// src/Echo.Core/Audiometry/Audiogram.cs
using System.Globalization;
using System.Linq;

namespace Echo.Core.Audiometry;

public sealed record FrequencyThresholds(int Hz, int LeftDb, int RightDb);

public sealed record Audiogram(
    DateTimeOffset SavedAt,
    IReadOnlyList<FrequencyThresholds> Rows)
{
    // Fixed set — Phase 4 maps these 1:1 onto the 9 EQ bands. Never grow or reorder.
    // 125 Hz and 3 kHz are the standard-audiometry extras: measured and stored like
    // any other row, but hidden in the UI until the user opts in (page menu or
    // Settings) — most home sessions never touch them, so their rows stay at the
    // seed value and the prescription treats 0 as "never measured" (Patch 14).
    public static readonly int[] Frequencies = { 125, 250, 500, 1000, 2000, 3000, 4000, 6000, 8000 };

    /// <summary>Frequencies hidden in the UI unless the user opts in.</summary>
    public static readonly int[] ExtendedFrequencies = { 125, 3000 };

    public static bool IsExtended(int hz) => Array.IndexOf(ExtendedFrequencies, hz) >= 0;

    /// <summary>The frequencies the chart/table show under the given preference.
    /// Hidden ones stay in the model (and keep feeding the EQ); they are a pure
    /// display concern.</summary>
    public static IReadOnlyList<int> VisibleFrequencies(bool showExtended) =>
        showExtended ? Frequencies : Frequencies.Where(hz => !IsExtended(hz)).ToArray();

    public const int MinDb = -10;
    public const int MaxDb = 120;
    public const int StepDb = 5;

    // Invariant on purpose: chart and table labels must show Western digits
    // ("250", "1k", "4k") on every device locale — CA1305.
    public static string Label(int hz) =>
        hz >= 1000 ? (hz / 1000).ToString(CultureInfo.InvariantCulture) + "k"
                   : hz.ToString(CultureInfo.InvariantCulture);

    // The seed is 0 dB HL on every band — audiometric zero. Two roles, one
    // value: dB HL is referenced to the average normal-hearing threshold, so
    // zero IS the normal-hearing reference line, and a fresh install has no
    // measured data at all. Prescription reads a 0 row as "never measured" and
    // fills it from the measured neighbours, so the seed curve prescribes
    // exactly 0 dB on every band until the user actually measures.
    public static Audiogram Seed() => new(
        DateTimeOffset.UtcNow, new[]
        {
            new FrequencyThresholds(125,  0, 0),
            new FrequencyThresholds(250,  0, 0),
            new FrequencyThresholds(500,  0, 0),
            new FrequencyThresholds(1000, 0, 0),
            new FrequencyThresholds(2000, 0, 0),
            new FrequencyThresholds(3000, 0, 0),
            new FrequencyThresholds(4000, 0, 0),
            new FrequencyThresholds(6000, 0, 0),
            new FrequencyThresholds(8000, 0, 0),
        });
}
