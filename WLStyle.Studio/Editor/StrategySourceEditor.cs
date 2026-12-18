using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace WLStyle.Studio.Editor;

/// <summary>
/// Syntax-tree-only source editing for strategy files: class-name validation, renaming a class
/// (declaration, constructors and self-references) through syntax tokens, and matching a parsed
/// type name to a source file. No code is compiled, loaded or run here.
/// </summary>
public static class StrategySourceEditor
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
        "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
        "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
        "void", "volatile", "while"
    };

    /// <summary>A file name becomes a class name only as a valid, non-keyword C# identifier.</summary>
    public static bool IsValidClassName(string name)
    {
        if (string.IsNullOrEmpty(name) || Keywords.Contains(name))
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
    /// Renames one class to <paramref name="newName"/> through syntax tokens: the declaration,
    /// its constructors and every identifier/generic-name reference to the old name in the file
    /// (self-references and references from sibling types in the same file). Returns null when
    /// the file does not declare exactly one class with that simple name. Member declarations
    /// that merely share the class name are not renamed.
    /// </summary>
    public static string? RenameClass(string text, string oldName, string newName)
    {
        var root = CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
        var declarations = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Where(declaration => declaration.Identifier.ValueText == oldName)
            .ToArray();
        if (declarations.Length != 1)
        {
            return null;
        }
        var declaration = declarations[0];
        var tokens = new HashSet<SyntaxToken> { declaration.Identifier };
        foreach (var constructor in declaration.DescendantNodes().OfType<ConstructorDeclarationSyntax>())
        {
            if (constructor.Identifier.ValueText == oldName)
            {
                tokens.Add(constructor.Identifier);
            }
        }
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case IdentifierNameSyntax identifier when identifier.Identifier.ValueText == oldName:
                    tokens.Add(identifier.Identifier);
                    break;
                case GenericNameSyntax generic when generic.Identifier.ValueText == oldName:
                    tokens.Add(generic.Identifier);
                    break;
            }
        }
        var renamed = root.ReplaceTokens(tokens,
            (original, _) => SyntaxFactory.Identifier(original.LeadingTrivia, newName, original.TrailingTrivia));
        return renamed.ToFullString();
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
