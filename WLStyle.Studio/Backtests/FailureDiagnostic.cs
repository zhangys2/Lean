using System.Globalization;
using System.Text.RegularExpressions;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// Narrow, validated engine diagnostic. Only a small allowlist of known WLStyle/Lean rejection
/// messages is ever published, and the published value is fixed Studio text plus validated typed
/// arguments (dates) — never a slice of the captured output. Anything unrecognized yields null, so
/// the generic <c>engine-error</c> (with the full output still in the run folder) stands.
/// </summary>
public static partial class FailureDiagnostic
{
    /// <summary>Published/stored value is fixed text plus two dates; far below any wire bound.</summary>
    public const int MaxChars = 160;

    // Source: Algorithm.WLStyle/WLStrategyBase.StudioOverrides.cs:576-581 (ValidateEffectiveWindow):
    // "'wl-end' value {end} cannot extend past the engine's allowed end date {allowed}."
    [GeneratedRegex(@"'wl-end' value (?<value>[0-9]{4}-[0-9]{2}-[0-9]{2}) cannot extend past the engine's allowed end date (?<allowed>[0-9]{4}-[0-9]{2}-[0-9]{2})\.")]
    private static partial Regex EngineEndPastAllowed();

    // The published Studio text: fixed wording plus the two validated dates.
    [GeneratedRegex(@"\AThe engine rejected the end date (?<value>[0-9]{4}-[0-9]{2}-[0-9]{2}): it is past the allowed end date (?<allowed>[0-9]{4}-[0-9]{2}-[0-9]{2})\.\z")]
    private static partial Regex PublishedEndPastAllowed();

    /// <summary>Classify captured output; returns the fixed published text, or null when unrecognized.</summary>
    public static string Classify(string output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return null;
        }
        foreach (var line in output.Split('\n'))
        {
            var match = EngineEndPastAllowed().Match(line);
            if (!match.Success)
            {
                continue;
            }
            var value = match.Groups["value"].Value;
            var allowed = match.Groups["allowed"].Value;
            if (ValidDate(value) && ValidDate(allowed))
            {
                return $"The engine rejected the end date {value}: it is past the allowed end date {allowed}.";
            }
        }
        return null;
    }

    /// <summary>
    /// Validate a stored value at the read boundary. Anything that is not exactly the allowlist
    /// shape (or is oversized) is rejected outright rather than sliced.
    /// </summary>
    public static string Validate(string stored)
    {
        if (string.IsNullOrEmpty(stored) || stored.Length > MaxChars)
        {
            return null;
        }
        var match = PublishedEndPastAllowed().Match(stored);
        return match.Success && ValidDate(match.Groups["value"].Value) && ValidDate(match.Groups["allowed"].Value) ? stored : null;
    }

    private static bool ValidDate(string value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
