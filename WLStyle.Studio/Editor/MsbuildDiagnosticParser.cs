using System.Text.RegularExpressions;

namespace WLStyle.Studio.Editor;

/// <summary>
/// Parses the human-readable MSBuild/Roslyn output of `dotnet build` into the
/// structured diagnostic contract. No assembly is loaded or inspected.
/// </summary>
public static partial class MsbuildDiagnosticParser
{
    [GeneratedRegex(
        @"^\s*(?<file>.+?)\((?<line>\d+),(?<col>\d+)(?:,(?<endLine>\d+),(?<endCol>\d+))?\):\s*(?<severity>error|warning|info)\s+(?<code>[A-Za-z][A-Za-z0-9_]*)\s*:\s*(?<message>.*?)\s*(?:\[[^\]]*\])?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex LocationDiagnostic();

    [GeneratedRegex(
        @"^\s*(?<file>.+?)\s*:\s*(?<severity>error|warning)\s+(?<code>[A-Za-z][A-Za-z0-9_]*)\s*:\s*(?<message>.*?)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex ProjectDiagnostic();

    public static IReadOnlyList<CompileDiagnosticDto> Parse(string output)
    {
        var diagnostics = new List<CompileDiagnosticDto>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var match = LocationDiagnostic().Match(line);
            var hasLocation = match.Success;
            if (!hasLocation)
            {
                match = ProjectDiagnostic().Match(line);
            }

            if (!match.Success)
            {
                continue;
            }

            var lineNumber = ParseInt(match.Groups["line"].Value);
            var column = ParseInt(match.Groups["col"].Value);
            var endLine = ParseInt(match.Groups["endLine"].Value, lineNumber);
            var endColumn = ParseInt(match.Groups["endCol"].Value, hasLocation ? column + 1 : 0);

            var diagnostic = new CompileDiagnosticDto(
                match.Groups["file"].Value.Trim(),
                lineNumber,
                column,
                endLine,
                endColumn,
                match.Groups["severity"].Value.ToLowerInvariant(),
                match.Groups["code"].Value,
                match.Groups["message"].Value.Trim());

            var key = string.Join('\u001f', diagnostic.File, diagnostic.Line, diagnostic.Column,
                diagnostic.Code, diagnostic.Message);
            if (seen.Add(key))
            {
                diagnostics.Add(diagnostic);
            }
        }

        return diagnostics;
    }

    private static int ParseInt(string value, int fallback = 0) =>
        int.TryParse(value, out var parsed) ? parsed : fallback;
}
