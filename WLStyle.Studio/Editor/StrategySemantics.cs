using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace WLStyle.Studio.Editor;

/// <summary>The result of locating the strategy class declared in one file.</summary>
public sealed record StrategyClassFind(INamedTypeSymbol? Strategy, string? Reason);

/// <summary>
/// One semantic model for strategy source analysis: an in-memory <see cref="CSharpCompilation"/>
/// built from the given sources, used for binding only — never emitted, loaded or run. References
/// are the .NET reference set plus the run assembly references (<see cref="CompileOptions.RunAssemblyReferences"/>);
/// the metadata references are cached, not the sources. Language version, nullable context and
/// implicit usings match the project <see cref="CompileService"/> generates (net10.0,
/// <c>ImplicitUsings</c> enable, <c>Nullable</c> enable); the language version is the newest this
/// Roslyn version can parse (<see cref="LanguageVersion.Preview"/>), because the cached Roslyn
/// 4.8.0 predates the C# version the net10.0 SDK defaults to.
/// </summary>
public static class StrategySemantics
{
    /// <summary>The metadata name of the engine base every strategy derives from.</summary>
    public const string EngineBaseMetadataName = "QuantConnect.Algorithm.WLStyle.WLStrategyBase";

    /// <summary>Reason returned when the reference set cannot bind the engine base at all.</summary>
    public const string ReferencesMissingReason =
        "the engine reference set is not available, so strategy classes cannot be identified";

    /// <summary>Reason returned when the selected file declares several strategy classes.</summary>
    public const string SeveralStrategiesReason =
        "several strategy classes are declared in the file";

    /// <summary>Reason returned when a base chain contains an error type and cannot be resolved.</summary>
    public const string UnresolvedBaseChainReason =
        "a base class could not be resolved with certainty";

    private const string ImplicitUsingsPath = ".studio/__implicit_usings__.cs";

    // The implicit usings of the Microsoft.NET.Sdk project CompileService generates.
    private const string ImplicitUsingsText =
        "global using System;\n" +
        "global using System.Collections.Generic;\n" +
        "global using System.IO;\n" +
        "global using System.Linq;\n" +
        "global using System.Net.Http;\n" +
        "global using System.Threading;\n" +
        "global using System.Threading.Tasks;\n";

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    private static readonly Lazy<IReadOnlyList<MetadataReference>> DotNet =
        new(LoadDotNetReferences, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly ConcurrentDictionary<string, IReadOnlyList<MetadataReference>> ReferencesByPaths =
        new(StringComparer.Ordinal);

    /// <summary>The .NET reference set (the net10.0 targeting pack, else the running runtime's
    /// assemblies), located once and cached.</summary>
    public static IReadOnlyList<MetadataReference> DotNetReferences => DotNet.Value;

    /// <summary>
    /// The analysis reference set for the given assembly paths: the .NET reference set plus every
    /// path that exists and loads as metadata. Missing or unloadable files are skipped, so a
    /// missing reference set shows up as <see cref="ReferencesMissingReason"/> at analysis time,
    /// never as an exception. Cached by the path list.
    /// </summary>
    public static IReadOnlyList<MetadataReference> AnalysisReferences(IReadOnlyList<string> assemblyPaths)
    {
        ArgumentNullException.ThrowIfNull(assemblyPaths);
        var key = string.Join("\n", assemblyPaths);
        return ReferencesByPaths.GetOrAdd(key, _ => BuildReferences(assemblyPaths));
    }

    private static IReadOnlyList<MetadataReference> BuildReferences(IReadOnlyList<string> assemblyPaths)
    {
        var references = new List<MetadataReference>(DotNetReferences);
        foreach (var path in assemblyPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }
            try
            {
                references.Add(MetadataReference.CreateFromFile(path));
            }
            catch (Exception exception) when (exception is BadImageFormatException or IOException
                                               or UnauthorizedAccessException or ArgumentException)
            {
                // An unloadable reference is skipped; the analysis reports a missing set.
            }
        }
        return references;
    }

    private static IReadOnlyList<MetadataReference> LoadDotNetReferences()
    {
        var referenceDirectory = FindTargetingPackDirectory();
        if (referenceDirectory != null)
        {
            try
            {
                return Directory.GetFiles(referenceDirectory, "*.dll")
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
                    .ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Fall through to the runtime assemblies.
            }
        }
        // Fallback: the assemblies of the running runtime.
        var trusted = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(trusted))
        {
            return trusted.Split(Path.PathSeparator)
                .Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
                .ToArray();
        }
        return Array.Empty<MetadataReference>();
    }

    private static string? FindTargetingPackDirectory()
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (string.IsNullOrEmpty(dotnetRoot))
        {
            dotnetRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        }
        var packsRoot = Path.Combine(dotnetRoot, "packs", "Microsoft.NETCore.App.Ref");
        try
        {
            if (!Directory.Exists(packsRoot))
            {
                return null;
            }
            var version = Directory.GetDirectories(packsRoot)
                .OrderByDescending(path => path, StringComparer.Ordinal)
                .FirstOrDefault();
            if (version == null)
            {
                return null;
            }
            var referenceDirectory = Path.Combine(version, "ref", "net10.0");
            return Directory.Exists(referenceDirectory) ? referenceDirectory : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The engine base type symbol in this compilation, or null when the reference set
    /// does not contain it.</summary>
    public static INamedTypeSymbol? EngineBase(CSharpCompilation compilation) =>
        compilation.GetTypeByMetadataName(EngineBaseMetadataName);

    /// <summary>
    /// Builds one in-memory compilation from the given sources (path to exact bytes), for
    /// analysis only. The compilation is never emitted, loaded or run.
    /// </summary>
    public static CSharpCompilation Compile(
        IReadOnlyDictionary<string, byte[]> sources, IReadOnlyList<MetadataReference> references)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var texts = new List<KeyValuePair<string, string>>(sources.Count);
        foreach (var (path, bytes) in sources.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            texts.Add(new KeyValuePair<string, string>(path, SourceTextFormat.Detect(bytes).Decode(bytes)));
        }
        return Compile(texts, references);
    }

    /// <summary>
    /// Builds one in-memory compilation from the given sources (path to text), for analysis only.
    /// The compilation is never emitted, loaded or run.
    /// </summary>
    public static CSharpCompilation Compile(
        IReadOnlyList<KeyValuePair<string, string>> sources, IReadOnlyList<MetadataReference> references)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(references);
        var trees = new List<SyntaxTree>(sources.Count + 1);
        foreach (var (path, text) in sources)
        {
            trees.Add(CSharpSyntaxTree.ParseText(text, ParseOptions, path: path));
        }
        trees.Add(CSharpSyntaxTree.ParseText(ImplicitUsingsText, ParseOptions, path: ImplicitUsingsPath));
        return CSharpCompilation.Create(
            "WLStyle.Studio.Analysis",
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
    }

    /// <summary>
    /// Finds the strategy class declared in <paramref name="selectedPath"/>: the one
    /// non-abstract, non-generic class whose base chain really reaches the engine base. Partial
    /// classes, namespaces, usings, aliases and interfaces need no rules of their own — the type
    /// symbol's base chain decides. Returns a clear <see cref="StrategyClassFind.Reason"/> (and no
    /// strategy) when the reference set is missing, the file declares several strategies, or a base
    /// chain contains an error type.
    /// </summary>
    public static StrategyClassFind FindStrategyClass(CSharpCompilation compilation, string selectedPath)
    {
        var engineBase = EngineBase(compilation);
        if (engineBase == null)
        {
            return new StrategyClassFind(null, ReferencesMissingReason);
        }
        var tree = compilation.SyntaxTrees.FirstOrDefault(candidate =>
            string.Equals(candidate.FilePath, selectedPath, StringComparison.Ordinal));
        if (tree == null)
        {
            return new StrategyClassFind(null, null);
        }
        var model = compilation.GetSemanticModel(tree);
        var reaching = new List<INamedTypeSymbol>();
        var errored = 0;
        foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol symbol
                || symbol.TypeKind != TypeKind.Class || symbol.IsAbstract || symbol.Arity != 0)
            {
                continue;
            }
            switch (BaseChainState(symbol, engineBase))
            {
                case BaseChain.Reaches:
                    reaching.Add(symbol);
                    break;
                case BaseChain.Error:
                    errored++;
                    break;
            }
        }
        if (reaching.Count > 1)
        {
            return new StrategyClassFind(null, SeveralStrategiesReason);
        }
        if (errored > 0)
        {
            // An errored chain might also reach the engine base: uncertain, never guessed.
            return new StrategyClassFind(null, UnresolvedBaseChainReason);
        }
        return reaching.Count == 1
            ? new StrategyClassFind(reaching[0], null)
            : new StrategyClassFind(null, null);
    }

    private enum BaseChain { Reaches, DeadEnd, Error }

    private static BaseChain BaseChainState(INamedTypeSymbol symbol, INamedTypeSymbol engineBase)
    {
        var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        for (var current = symbol.BaseType; current != null; current = current.BaseType)
        {
            if (current.TypeKind == TypeKind.Error)
            {
                return BaseChain.Error;
            }
            if (SymbolEqualityComparer.Default.Equals(current, engineBase))
            {
                return BaseChain.Reaches;
            }
            if (current.SpecialType == SpecialType.System_Object || !visited.Add(current))
            {
                return BaseChain.DeadEnd;
            }
        }
        return BaseChain.DeadEnd;
    }

    /// <summary>The full name of a type symbol in the workspace convention: dotted namespace,
    /// nested types joined with '+'.</summary>
    public static string FullName(INamedTypeSymbol symbol)
    {
        var nested = new Stack<string>();
        for (INamedTypeSymbol? current = symbol; current != null; current = current.ContainingType)
        {
            nested.Push(current.Name);
        }
        var name = string.Join("+", nested);
        var ns = symbol.ContainingNamespace is { IsGlobalNamespace: false } namespaceSymbol
            ? namespaceSymbol.ToDisplayString()
            : string.Empty;
        return ns.Length == 0 ? name : ns + "." + name;
    }

    /// <summary>
    /// A compilation-independent key of a symbol for rename verification: the containing chain
    /// from the outermost symbol down, with the segment that is the renamed class (and its
    /// constructors/destructor) replaced by a placeholder, so the same symbol compares equal
    /// across the original and the renamed compilation while every other binding must match
    /// exactly.
    /// </summary>
    public static string SymbolKey(ISymbol symbol, ISymbol classSymbol)
    {
        var segments = new Stack<string>();
        for (ISymbol? current = symbol; current != null; current = current.ContainingSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(current, classSymbol))
            {
                segments.Push("§");
            }
            else if (current is IMethodSymbol method
                     && (method.MethodKind == MethodKind.Constructor || method.MethodKind == MethodKind.Destructor)
                     && SymbolEqualityComparer.Default.Equals(method.ContainingType, classSymbol))
            {
                segments.Push("§");
            }
            else if (current is IMethodSymbol methodSymbol)
            {
                segments.Push("method " + methodSymbol.Name + "(" + string.Join(",",
                    methodSymbol.Parameters.Select(parameter => TypeKey(parameter.Type, classSymbol))) + ")");
            }
            else
            {
                segments.Push(current.Kind + " " + current.Name);
            }
        }
        return string.Join(" / ", segments);
    }

    private static string TypeKey(ITypeSymbol type, ISymbol classSymbol)
    {
        if (SymbolEqualityComparer.Default.Equals(type, classSymbol))
        {
            return "§";
        }
        if (type is INamedTypeSymbol named)
        {
            var arguments = named.TypeArguments.Length == 0
                ? string.Empty
                : "(" + string.Join(",", named.TypeArguments.Select(argument => TypeKey(argument, classSymbol))) + ")";
            return named.Name + "<" + named.Arity.ToString(CultureInfo.InvariantCulture) + ">" + arguments;
        }
        return type.Kind + " " + type.Name;
    }
}
