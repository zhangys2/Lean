using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace WLStyle.Studio.Editor;

/// <summary>
/// Source editing for strategy files: class-name validation, renaming a strategy class through
/// the semantic model (exactly the tokens whose symbol is the strategy class — declaration,
/// constructors, destructor and every reference, including <c>global::</c> and <c>nameof</c>),
/// verified by recompiling the renamed text in memory, and matching a parsed type name to a
/// source file. No code is compiled to disk, loaded or run; the in-memory compilations are
/// analysis only (see <see cref="StrategySemantics"/>).
/// </summary>
public static class StrategySourceEditor
{
    /// <summary>A file name becomes a class name only as a valid, non-keyword C# identifier.</summary>
    public static bool IsValidClassName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }
        // Reserved and contextual keywords (record, file, required, scoped, partial, var,
        // nint, ...) are refused through Roslyn's own tables, not a hand-written list.
        if (SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None
            || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None)
        {
            return false;
        }
        // "dynamic", "nint" and "nuint" bind specially but are in neither of this Roslyn
        // version's keyword tables, so they are refused explicitly.
        if (string.Equals(name, "dynamic", StringComparison.Ordinal)
            || string.Equals(name, "nint", StringComparison.Ordinal)
            || string.Equals(name, "nuint", StringComparison.Ordinal))
        {
            return false;
        }
        // A class named like the engine base would shadow it and break every strategy.
        if (string.Equals(name, "WLStrategyBase", StringComparison.Ordinal))
        {
            return false;
        }
        if (!(char.IsLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }
        return name.All(character => char.IsLetterOrDigit(character) || character == '_');
    }

    /// <summary>The class name a target path implies: the file name without extension.</summary>
    public static string ClassNameForPath(string path) =>
        Path.GetFileNameWithoutExtension(path.Replace('\\', '/'));

    /// <summary>
    /// Renames the strategy class declared in <paramref name="selectedPath"/> to
    /// <paramref name="newName"/>: exactly the tokens whose symbol is the strategy class are
    /// renamed — the declaration, its constructors, its destructor and every reference,
    /// including <c>global::</c>-qualified and <c>nameof</c> references. Nothing else changes:
    /// an identifier that binds to something else (a member of another type, a pattern variable,
    /// an object-initializer name, a foreign dot reference) keeps its meaning.
    ///
    /// The renamed text is then recompiled in memory with the same sources and references, and
    /// the rename is refused (null, with <paramref name="reason"/>) when the renamed compilation
    /// has errors the original did not have, or when any remaining identifier binds to a different
    /// symbol than before, apart from the class itself. This one check replaces lists of forbidden
    /// declarations: a particular target name can still be refused (for example when it collides
    /// with an identifier already used in the file). A strategy whose partial parts span several
    /// files is refused rather than copied broken.
    /// </summary>
    public static string? RenameStrategyClass(
        IReadOnlyDictionary<string, byte[]> sources, string selectedPath, string newName,
        IReadOnlyList<MetadataReference> references, out string? reason,
        string configuration = "Release")
    {
        ArgumentNullException.ThrowIfNull(sources);
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, bytes) in sources)
        {
            texts[path] = SourceTextFormat.Detect(bytes).Decode(bytes);
        }
        return RenameStrategyClassTexts(texts, selectedPath, newName, references, out reason, configuration);
    }

    /// <summary>The text-based core of <see cref="RenameStrategyClass"/>.</summary>
    internal static string? RenameStrategyClassTexts(
        IReadOnlyDictionary<string, string> texts, string selectedPath, string newName,
        IReadOnlyList<MetadataReference> references, out string? reason,
        string configuration = "Release")
    {
        try
        {
            return RenameStrategyClassCore(texts, selectedPath, newName, references, out reason, configuration);
        }
        catch (Exception)
        {
            // Fail closed: an unexpected analysis failure refuses the rename with a reason,
            // never a 500 (the strategies list shows cloneable: false with the same reason).
            reason = WorkspaceParameters.ScanFailedReason;
            return null;
        }
    }

    private static string? RenameStrategyClassCore(
        IReadOnlyDictionary<string, string> texts, string selectedPath, string newName,
        IReadOnlyList<MetadataReference> references, out string? reason, string configuration)
    {
        reason = null;
        var sources = texts.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new KeyValuePair<string, string>(pair.Key, pair.Value))
            .ToList();
        var compilation = StrategySemantics.Compile(sources, references, configuration);
        var find = StrategySemantics.FindStrategyClass(compilation, selectedPath);
        if (find.Reason != null)
        {
            reason = find.Reason;
            return null;
        }
        var strategy = find.Strategy;
        if (strategy == null)
        {
            reason = StrategySemantics.NoStrategyReason;
            return null;
        }
        var partPaths = strategy.DeclaringSyntaxReferences
            .Select(reference => reference.SyntaxTree.FilePath)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        if (partPaths.Length > 1)
        {
            reason = $"'{selectedPath}' is one part of a partial strategy class spanning several files; " +
                     "clone the file that declares the whole class";
            return null;
        }
        var oldName = strategy.Name;
        if (string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            return texts[selectedPath]; // nothing to rename
        }

        var tree = compilation.SyntaxTrees.First(candidate =>
            string.Equals(candidate.FilePath, selectedPath, StringComparison.Ordinal));
        var model = compilation.GetSemanticModel(tree);
        var tokens = new HashSet<SyntaxToken>();
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            switch (node)
            {
                case ClassDeclarationSyntax declaration
                    when SymbolEqualityComparer.Default.Equals(model.GetDeclaredSymbol(declaration), strategy):
                    tokens.Add(declaration.Identifier);
                    break;
                case ConstructorDeclarationSyntax constructor
                    when IsClassMember(model.GetDeclaredSymbol(constructor), strategy):
                    tokens.Add(constructor.Identifier);
                    break;
                case DestructorDeclarationSyntax destructor
                    when IsClassMember(model.GetDeclaredSymbol(destructor), strategy):
                    tokens.Add(destructor.Identifier);
                    break;
                case IdentifierNameSyntax identifier
                    when SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier).Symbol, strategy):
                    tokens.Add(identifier.Identifier);
                    break;
                case GenericNameSyntax generic
                    when SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(generic).Symbol, strategy):
                    tokens.Add(generic.Identifier);
                    break;
            }
        }
        if (tokens.Count == 0)
        {
            reason = $"the strategy class '{oldName}' could not be located in '{selectedPath}'";
            return null;
        }
        var renamedRoot = tree.GetRoot().ReplaceTokens(tokens,
            (original, _) => SyntaxFactory.Identifier(original.LeadingTrivia, newName, original.TrailingTrivia));
        var renamedText = renamedRoot.ToFullString();

        // Recompile the renamed text in memory with the same sources and references and verify.
        var renamedSources = sources
            .Select(pair => new KeyValuePair<string, string>(pair.Key,
                string.Equals(pair.Key, selectedPath, StringComparison.Ordinal) ? renamedText : pair.Value))
            .ToList();
        var renamedCompilation = StrategySemantics.Compile(renamedSources, references, configuration);
        if (!VerifyRename(compilation, renamedCompilation, selectedPath, strategy, oldName, newName, out reason))
        {
            return null;
        }
        return renamedText;
    }

    private static bool IsClassMember(ISymbol? symbol, INamedTypeSymbol strategy) =>
        symbol is IMethodSymbol method
        && (method.MethodKind == MethodKind.Constructor || method.MethodKind == MethodKind.Destructor)
        && SymbolEqualityComparer.Default.Equals(method.ContainingType, strategy);

    /// <summary>
    /// The rename check: the renamed compilation must have no errors the original did not have,
    /// and every remaining identifier must bind to the same symbol as before, apart from the
    /// class itself (compared through <see cref="StrategySemantics.SymbolKey"/>, which is
    /// compilation-independent and normalizes the renamed class segment).
    /// </summary>
    private static bool VerifyRename(CSharpCompilation original, CSharpCompilation renamed,
        string selectedPath, INamedTypeSymbol strategy, string oldName, string newName, out string? reason)
    {
        reason = null;
        var originalErrors = ErrorKeys(original, oldName, newName);
        foreach (var (id, message) in ErrorKeys(renamed, oldName, newName))
        {
            if (!originalErrors.Remove((id, message)))
            {
                reason = $"the rename introduces a compile error ({id}): {message}";
                return false;
            }
        }

        var renamedFind = StrategySemantics.FindStrategyClass(renamed, selectedPath);
        if (renamedFind.Strategy == null)
        {
            reason = "the renamed file no longer declares exactly one strategy class";
            return false;
        }
        var renamedStrategy = renamedFind.Strategy;

        var originalTree = original.SyntaxTrees.First(candidate =>
            string.Equals(candidate.FilePath, selectedPath, StringComparison.Ordinal));
        var renamedTree = renamed.SyntaxTrees.First(candidate =>
            string.Equals(candidate.FilePath, selectedPath, StringComparison.Ordinal));
        var originalModel = original.GetSemanticModel(originalTree);
        var renamedModel = renamed.GetSemanticModel(renamedTree);
        var originalNodes = originalTree.GetRoot().DescendantNodes().ToArray();
        var renamedNodes = renamedTree.GetRoot().DescendantNodes().ToArray();
        if (originalNodes.Length != renamedNodes.Length)
        {
            reason = "the rename changed the structure of the file";
            return false;
        }
        for (var i = 0; i < originalNodes.Length; i++)
        {
            if (originalNodes[i].RawKind != renamedNodes[i].RawKind)
            {
                reason = "the rename changed the structure of the file";
                return false;
            }
            if (originalNodes[i] is not IdentifierNameSyntax and not GenericNameSyntax)
            {
                continue;
            }
            var originalSymbol = originalModel.GetSymbolInfo(originalNodes[i]).Symbol;
            var renamedSymbol = renamedModel.GetSymbolInfo(renamedNodes[i]).Symbol;
            if (originalSymbol == null && renamedSymbol == null)
            {
                continue;
            }
            if (originalSymbol == null || renamedSymbol == null)
            {
                reason = $"'{originalNodes[i]}' binds to a different symbol after the rename";
                return false;
            }
            if (!string.Equals(StrategySemantics.SymbolKey(originalSymbol, strategy),
                    StrategySemantics.SymbolKey(renamedSymbol, renamedStrategy), StringComparison.Ordinal))
            {
                reason = $"'{originalNodes[i]}' binds to a different symbol after the rename";
                return false;
            }
        }
        return true;
    }

    /// <summary>The multiset of error keys (id, message with both class names normalized away)
    /// of one compilation, so errors that merely mention the renamed class — in either spelling,
    /// including references deliberately left untouched — cancel out between the two
    /// compilations.</summary>
    private static List<(string Id, string Message)> ErrorKeys(CSharpCompilation compilation,
        string oldName, string newName)
    {
        var pattern = new Regex(
            $@"(?<![A-Za-z0-9_])(?:{Regex.Escape(oldName)}|{Regex.Escape(newName)})(?![A-Za-z0-9_])",
            RegexOptions.CultureInvariant);
        return compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => (diagnostic.Id,
                pattern.Replace(diagnostic.GetMessage(CultureInfo.InvariantCulture), "§")))
            .ToList();
    }

    /// <summary>True when the source declares a type with exactly this full name.</summary>
    public static bool DeclaresType(string text, string fullTypeName) =>
        FindClassSimpleName(text, fullTypeName) != null;

    /// <summary>The simple name of the type declared with this full name, or null.</summary>
    public static string? FindClassSimpleName(string text, string fullTypeName)
    {
        var root = CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
        foreach (var declaration in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (string.Equals(FullName(declaration), fullTypeName, StringComparison.Ordinal))
            {
                return declaration.Identifier.ValueText;
            }
        }
        return null;
    }

    /// <summary>All full type names declared in the source (classes, records, structs, interfaces).</summary>
    public static IReadOnlyList<string> DeclaredTypeFullNames(string text)
    {
        var root = CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
        return root.DescendantNodes().OfType<TypeDeclarationSyntax>()
            .Select(FullName)
            .ToArray();
    }

    private static string FullName(TypeDeclarationSyntax declaration)
    {
        var nested = new Stack<string>();
        for (TypeDeclarationSyntax? current = declaration; current != null; current = current.Parent as TypeDeclarationSyntax)
        {
            nested.Push(current.Identifier.ValueText);
        }
        var name = string.Join("+", nested);
        var ns = string.Join(".", declaration.Ancestors()
            .OfType<BaseNamespaceDeclarationSyntax>()
            .Select(item => item.Name.ToString())
            .Reverse());
        return ns.Length == 0 ? name : ns + "." + name;
    }
}
