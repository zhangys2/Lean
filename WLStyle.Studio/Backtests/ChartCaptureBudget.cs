using System.Globalization;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// The chart-capture limits Studio sends with every capture run.
/// </summary>
/// <remarks>
/// The engine defaults are sized for a hand-run experiment (2000 bars, 4000 indicator values), and a
/// five-day minute capture with five series already needs about 9750 indicator values: the artifact
/// then reports a dropped count for <c>indicators</c> and the Studio chart stops its indicator lines
/// part of the way in. Studio therefore states its own limits, sized from what it asked the engine to
/// capture: the whole bar range, every indicator series, and the trade markers.
/// <para>
/// The budgets are byte-driven. A measured artifact spends about 240 bytes per bar, 130 bytes per
/// indicator value (Lean writes full decimal expansions) and 380 bytes per marker, so
/// <see cref="MaxBars"/> bars with all six families (ten series) and <see cref="MaxMarkers"/> markers
/// come to roughly 6.5 MB per symbol, which the reader's 64 MiB limit and a browser page load both
/// carry comfortably. Bar counts above the cap are bucketed by the engine, not truncated.
/// </para>
/// </remarks>
public static class ChartCaptureBudget
{
    /// <summary>Bars one symbol's artifact keeps; a longer range is bucketed into this many.</summary>
    public const int MaxBars = 4000;

    /// <summary>Trade markers one symbol's artifact keeps.</summary>
    public const int MaxMarkers = 1000;

    public const int BytesPerBar = 240;
    public const int BytesPerIndicatorValue = 130;
    public const int BytesPerMarker = 380;

    /// <summary>Most chart symbols a capture may name; also the engine's documented default.</summary>
    public const int MaxSymbols = 8;

    private const int MiB = 1024 * 1024;
    private const int MaxBytesCeiling = 64 * MiB;
    private const int MaxRunBytesCeiling = 256 * MiB;
    private const int MaxRunPointsCeiling = 1_000_000;

    /// <summary>Series an indicator family plots; MACD plots three, Bollinger Bands three.</summary>
    private static readonly Dictionary<string, int> SeriesPerIndicator = new(StringComparer.Ordinal)
    {
        ["SMA"] = 1,
        ["EMA"] = 1,
        ["BB"] = 3,
        ["RSI"] = 1,
        ["MACD"] = 3,
        ["ATR"] = 1
    };

    /// <summary>Every Studio chart override the config writer accepts.</summary>
    public static readonly string[] Keys =
    {
        "wl-charts", "wl-charts-symbols", "wl-charts-indicators",
        "wl-charts-max-bars", "wl-charts-max-markers", "wl-charts-max-indicators",
        "wl-charts-max-points", "wl-charts-max-symbols", "wl-charts-max-bytes",
        "wl-charts-max-run-points", "wl-charts-max-run-bytes"
    };

    public static bool IsKey(string name) => name != null && Array.IndexOf(Keys, name) >= 0;

    /// <summary>Indicator series the requested families plot; unknown names plot nothing.</summary>
    public static int SeriesCount(IEnumerable<string> indicators)
    {
        var count = 0;
        foreach (var name in indicators ?? Array.Empty<string>())
        {
            if (name != null && SeriesPerIndicator.TryGetValue(name, out var series))
            {
                count += series;
            }
        }
        return count;
    }

    /// <summary>Indicator values the whole bar range needs: one per series, per bucket.</summary>
    public static int MaxIndicatorValues(IEnumerable<string> indicators) => MaxBars * SeriesCount(indicators);

    /// <summary>Points one artifact needs: bars, markers and indicator values.</summary>
    public static int MaxPoints(IEnumerable<string> indicators) =>
        MaxBars + MaxMarkers + MaxIndicatorValues(indicators);

    /// <summary>Byte ceiling for one artifact, rounded up to whole MiB.</summary>
    public static int MaxBytes(IEnumerable<string> indicators)
    {
        var needed = (long)MaxBars * BytesPerBar
            + (long)MaxIndicatorValues(indicators) * BytesPerIndicatorValue
            + (long)MaxMarkers * BytesPerMarker;
        var rounded = (int)Math.Min(MaxBytesCeiling,
            Math.Ceiling((double)Math.Max(needed, 256) / MiB) * MiB);
        return Math.Max(256, rounded);
    }

    /// <summary>
    /// The chart overrides for one run: the per-artifact ceilings plus the run totals across the
    /// symbols, all clamped to the ranges the engine accepts.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Parameters(int symbolCount, IEnumerable<string> indicators)
    {
        var symbols = Math.Clamp(symbolCount, 1, MaxSymbols);
        var maxPoints = MaxPoints(indicators);
        var maxBytes = MaxBytes(indicators);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["wl-charts-max-bars"] = Text(MaxBars),
            ["wl-charts-max-markers"] = Text(MaxMarkers),
            ["wl-charts-max-indicators"] = Text(MaxIndicatorValues(indicators)),
            ["wl-charts-max-points"] = Text(maxPoints),
            ["wl-charts-max-symbols"] = Text(symbols),
            ["wl-charts-max-bytes"] = Text(maxBytes),
            ["wl-charts-max-run-points"] = Text((long)symbols * maxPoints > MaxRunPointsCeiling
                ? MaxRunPointsCeiling : (int)((long)symbols * maxPoints)),
            ["wl-charts-max-run-bytes"] = Text((long)symbols * maxBytes > MaxRunBytesCeiling
                ? MaxRunBytesCeiling : (int)((long)symbols * maxBytes))
        };
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}
