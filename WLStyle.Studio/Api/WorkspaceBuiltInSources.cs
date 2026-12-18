using System.Collections.Concurrent;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>
/// Resolves catalog built-ins to their source files in Algorithm.CSharp/WLStyle of the
/// configured Lean checkout and decides cloneability — the same semantic routine the clone
/// endpoint uses (a probe rename of the file's strategy class, recompiled in memory), so the
/// strategies list advertises what a clone would accept; a particular target name can still be
/// refused (for example when it collides with an identifier already used in the source). Sources
/// are matched by parsed type name, never by a client-supplied path. A built-in whose source file
/// declares several runnable strategies is not cloneable: the single-file copy could never run.
/// Per-file results are cached by file content hash (plus the reference set), so the strategies
/// list stays fast after the first call.
/// </summary>
internal static class WorkspaceBuiltInSources
{
    public const long MaxBuiltInSourceBytes = 1_048_576;

    public const string SourceDirectoryUnavailable = "The built-in source directory is not available.";

    public sealed record Match(string? Text, string? OldName, string? FileName, bool Cloneable,
        string? Reason, bool NotFound);

    /// <summary>The cached per-file analysis: everything derived from the file content and the
    /// reference set.</summary>
    private sealed record FileAnalysis(
        IReadOnlyList<string> TypeNames,
        IReadOnlyDictionary<string, string> SimpleNames,
        int RunnableCount,
        bool ProbeCloneable,
        string? ProbeReason);

    private static readonly ConcurrentDictionary<string, FileAnalysis> Cache =
        new(StringComparer.Ordinal);

    /// <summary>Cloneability of every catalog built-in, computed in one pass over the sources.</summary>
    public static IReadOnlyDictionary<string, Match> FindAll(RunCoordinator coordinator,
        RootedPathResolver resolver, IReadOnlyList<string> referencePaths, string configuration)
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

        var references = StrategySemantics.AnalysisReferences(referencePaths);
        var referencesKey = string.Join("\n", referencePaths);

        // One pass over the source files: read each once, analyze each once (cached by content
        // hash), collect the declared type names and the runnable-strategy count of the file.
        var analyses = new List<(string FileName, string Text, FileAnalysis Analysis)>();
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
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(full);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            var fileName = Path.GetFileName(file);
            var text = Encoding.UTF8.GetString(bytes);
            var key = configuration + "\n" + referencesKey + "\n" + fileName + "\n" + SourceHash.Compute(bytes);
            var analysis = Cache.GetOrAdd(key, _ => Analyze(fileName, text, references, configuration));
            analyses.Add((fileName, text, analysis));
        }

        var catalogNames = catalog.Select(descriptor => descriptor.TypeName).ToHashSet(StringComparer.Ordinal);
        foreach (var typeName in catalogNames)
        {
            var declaring = analyses.Where(file => file.Analysis.TypeNames.Contains(typeName, StringComparer.Ordinal))
                .ToArray();
            if (declaring.Length == 0)
            {
                results[typeName] = new Match(null, null, null, false,
                    $"No built-in source file declares '{typeName}'.", NotFound: true);
                continue;
            }
            if (declaring.Length > 1)
            {
                results[typeName] = new Match(null, null, null, false,
                    $"Several built-in source files declare '{typeName}'; refusing to guess.", NotFound: false);
                continue;
            }
            var (fileName, text, analysis) = declaring[0];
            if (analysis.RunnableCount > 1)
            {
                results[typeName] = new Match(text, null, fileName, false,
                    $"The source file '{fileName}' declares {analysis.RunnableCount} runnable strategies; a single-file copy could never run.",
                    NotFound: false);
                continue;
            }
            if (!analysis.SimpleNames.TryGetValue(typeName, out var oldName))
            {
                results[typeName] = new Match(text, null, fileName, false,
                    $"'{typeName}' could not be located in its source.", NotFound: false);
                continue;
            }
            results[typeName] = analysis.ProbeCloneable
                ? new Match(text, oldName, fileName, true, null, NotFound: false)
                : new Match(text, oldName, fileName, false, analysis.ProbeReason, NotFound: false);
        }
        return results;
    }

    /// <summary>
    /// The per-file analysis: declared type names, the runnable-strategy count, and the probe
    /// rename — the same semantic routine the clone uses, run with a target name that does not
    /// appear in the file, so "cloneable" means the class can be renamed and the result
    /// recompiles with no new errors and no changed bindings.
    /// </summary>
    private static FileAnalysis Analyze(string fileName, string text,
        IReadOnlyList<MetadataReference> references, string configuration)
    {
        var sources = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [fileName] = Encoding.UTF8.GetBytes(text)
        };
        // The declared type names are syntax-only and always computed, so a built-in whose
        // semantic analysis fails is still matched to its file and reported not cloneable with
        // a reason — never a 500 for the whole list.
        var typeNames = StrategySourceEditor.DeclaredTypeFullNames(text);
        var simpleNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var typeName in typeNames)
        {
            var simpleName = StrategySourceEditor.FindClassSimpleName(text, typeName);
            if (simpleName != null)
            {
                simpleNames[typeName] = simpleName;
            }
        }
        try
        {
            var runnable = WorkspaceParameters.RunnableStrategyTypeNames(sources, fileName, references,
                configuration).Count;
            var probeName = ProbeName(text);
            var renamed = StrategySourceEditor.RenameStrategyClass(sources, fileName, probeName,
                references, out var probeReason, configuration);
            return new FileAnalysis(typeNames, simpleNames, runnable, renamed != null, probeReason);
        }
        catch (Exception)
        {
            // An unexpected analysis failure: not cloneable, with a reason.
            return new FileAnalysis(typeNames, simpleNames, 0, false, WorkspaceParameters.ScanFailedReason);
        }
    }

    /// <summary>The first probe class name that does not appear as an identifier in the file.</summary>
    private static string ProbeName(string text)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in CSharpSyntaxTree.ParseText(text).GetRoot().DescendantTokens())
        {
            if (token.IsKind(SyntaxKind.IdentifierToken))
            {
                used.Add(token.ValueText);
            }
        }
        for (var i = 0; ; i++)
        {
            var candidate = i == 0 ? "WLStyleCloneProbe" : "WLStyleCloneProbe" + i;
            if (!used.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private static IReadOnlyDictionary<string, Match> Unavailable(Dictionary<string, Match> results,
        IReadOnlyList<StrategyDescriptor> catalog)
    {
        foreach (var descriptor in catalog)
        {
            results[descriptor.TypeName] = new Match(null, null, null, false, SourceDirectoryUnavailable, NotFound: true);
        }
        return results;
    }
}
