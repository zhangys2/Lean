using System.Text.RegularExpressions;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// Bounded, browser-safe diagnostic taken from a failed child's captured output. Raw output never
/// leaves the process: at most <see cref="MaxLines"/> lines and <see cref="MaxChars"/> characters,
/// with ANSI/control characters removed, absolute paths and the home directory replaced by
/// <c>&lt;path&gt;</c>, and token/email-like values replaced by <c>&lt;redacted&gt;</c>. Stack-trace
/// lines are dropped, so a diagnostic is never a trace or an environment dump.
/// </summary>
public static partial class FailureDiagnostic
{
    public const int MaxLines = 3;
    public const int MaxChars = 400;

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
    private static partial Regex Ansi();

    [GeneratedRegex(@"\x1B\][^\x07]*(?:\x07|\x1B\\)")]
    private static partial Regex Osc();

    [GeneratedRegex(@"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]")]
    private static partial Regex Control();

    [GeneratedRegex(@"(?i)\b(?:token|secret|password|passwd|api[_-]?key|authorization|bearer)\b\s*[:=]\s*\S+")]
    private static partial Regex Secret();

    [GeneratedRegex(@"[^\s@]+@[^\s@]+\.[^\s@]+")]
    private static partial Regex Email();

    [GeneratedRegex(@"(?:[A-Za-z]:[\\/]|/)[^\s""'<>|]+")]
    private static partial Regex Path();

    [GeneratedRegex(@"^\s*(?:at\s|Traceback|File\s""|Caused by|Exception in thread)")]
    private static partial Regex Trace();

    /// <summary>Size cap applied when a stored value is read back from disk.</summary>
    public static string Clamp(string value) =>
        string.IsNullOrEmpty(value) ? null : value.Length > MaxChars ? value[..MaxChars] : value;

    /// <summary>Turn captured output into a bounded, scrubbed diagnostic (null when nothing is left).</summary>
    public static string Scrub(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }
        var text = Osc().Replace(raw, string.Empty);
        text = Ansi().Replace(text, string.Empty);
        text = Control().Replace(text, string.Empty);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !Trace().IsMatch(line))
            .TakeLast(MaxLines)
            .Select(ScrubLine)
            .Where(line => line.Length > 0);
        var result = string.Join("\n", lines);
        if (result.Length > MaxChars)
        {
            result = result[..MaxChars];
        }
        return result.Length == 0 ? null : result;
    }

    private static string ScrubLine(string line)
    {
        line = Secret().Replace(line, "<redacted>");
        line = Email().Replace(line, "<redacted>");
        return Path().Replace(line, "<path>");
    }
}