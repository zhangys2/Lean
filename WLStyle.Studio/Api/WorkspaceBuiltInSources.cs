using System.Text;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>
/// Resolves catalog built-ins to their source files in Algorithm.CSharp/WLStyle of the
/// configured Lean checkout and decides cloneability — the same code the clone endpoint uses,
/// so the strategies list advertises exactly what a clone would accept. Sources are matched by
/// parsed type name, never by a client-supplied path. A built-in whose source file declares
/// several runnable strategies is not cloneable: the single-file copy could never run.
/// </summary>
internal static class WorkspaceBuiltInSources
{
    public const long MaxBuiltInSourceBytes = 1_048_576;

    public const string SourceDirectoryUnavailable = "The built-in source directory is not available.";

    public sealed record Match(string? Text, string? OldName, bool Cloneable, string? Reason, bool NotFound);

    /// <summary>Cloneability of every catalog built-in, computed in one pass over the sources.</summary>
    public static IReadOnlyDictionary<string, Match> FindAll(RunCoordinator coordinator,
        RootedPathResolver resolver)
    {
        var results = new Dictionary<string, Match>(StringComparer.Ordinal);
        var catalog = coordinator.Catalog.List();

        string directory;
        try
        {
            directory = resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, "Algorithm.CSharp/WLStyle");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or ArgumentException or IOException)
        {
            return Unavailable(results, catalog);
        }
        if (!Directory.Exists(directory))
        {
            return Unavailable(results, catalog);
        }

        // One pass over the source files: parse each once, collect the declared type names and
        // the runnable-strategy count of the file.
        var declaredByFile = new List<(string FileName, string Text, IReadOnlyList<string> TypeNames, int Runnable)>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.TopDirectoryOnly)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            string full;
            try
            {
                full = resolver.Resolve(StudioRootPaths.NameOfLeanCheckout,
                    "Algorithm.CSharp/WLStyle/" + Path.GetFileName(file));
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or ArgumentException or IOException)
            {
                continue;
            }
            if (new FileInfo(full).Length > MaxBuiltInSourceBytes)
            {
                continue;
            }
            string text;
            try
            {
                text = File.ReadAllText(full);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            var typeNames = StrategySourceEditor.DeclaredTypeFullNames(text);
            var runnable = WorkspaceParameters.RunnableStrategyTypeNames(
                new Dictionary<string, byte[]> { [Path.GetFileName(file)] = Encoding.UTF8.GetBytes(text) },
                Path.GetFileName(file)).Count;
            declaredByFile.Add((Path.GetFileName(file), text, typeNames, runnable));
        }

        var catalogNames = catalog.Select(descriptor => descriptor.TypeName).ToHashSet(StringComparer.Ordinal);
        foreach (var typeName in catalogNames)
        {
            var declaring = declaredByFile.Where(file => file.TypeNames.Contains(typeName, StringComparer.Ordinal))
                .ToArray();
            if (declaring.Length == 0)
            {
                results[typeName] = new Match(null, null, false,
                    $"No built-in source file declares '{typeName}'.", NotFound: true);
                continue;
            }
            if (declaring.Length > 1)
            {
                results[typeName] = new Match(null, null, false,
                    $"Several built-in source files declare '{typeName}'; refusing to guess.", NotFound: false);
                continue;
            }
            var (fileName, text, _, runnable) = declaring[0];
            if (runnable > 1)
            {
                results[typeName] = new Match(text, null, false,
                    $"The source file '{fileName}' declares {runnable} runnable strategies; a single-file copy could never run.",
                    NotFound: false);
                continue;
            }
            var oldName = StrategySourceEditor.FindClassSimpleName(text, typeName);
            if (oldName == null)
            {
                results[typeName] = new Match(text, null, false,
                    $"'{typeName}' could not be located in its source.", NotFound: false);
                continue;
            }
            var refusal = StrategySourceEditor.ClassRenameRefusalReason(text, oldName);
            results[typeName] = refusal != null
                ? new Match(text, oldName, false, refusal, NotFound: false)
                : new Match(text, oldName, true, null, NotFound: false);
        }
        return results;
    }

    private static IReadOnlyDictionary<string, Match> Unavailable(Dictionary<string, Match> results,
        IReadOnlyList<StrategyDescriptor> catalog)
    {
        foreach (var descriptor in catalog)
        {
            results[descriptor.TypeName] = new Match(null, null, false, SourceDirectoryUnavailable, NotFound: true);
        }
        return results;
    }
}
