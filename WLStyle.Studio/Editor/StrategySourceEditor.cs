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
    /// Renames one class to <paramref name="newName"/> through syntax tokens: the declaration,
    /// its constructors and every reference to the old name in the file — except references
    /// after a dot whose left side is not the class's own namespace or enclosing type (those
    /// bind to something else and are left untouched, so the rename cannot change meaning).
    /// Returns null, with <paramref name="reason"/>, when the rename is refused: the file does
    /// not declare exactly one class with that simple name, the old name is also declared in
    /// the file as anything else (member, local, parameter, other type), or the new name is
    /// already used as an identifier in the file.
    /// </summary>
    public static string? RenameClass(string text, string oldName, string newName) =>
        RenameClass(text, oldName, newName, out _);

    /// <inheritdoc cref="RenameClass(string, string, string)"/>
    public static string? RenameClass(string text, string oldName, string newName, out string? reason)
    {
        reason = null;
        var root = CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
        var declarations = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Where(declaration => declaration.Identifier.ValueText == oldName)
            .ToArray();
        if (declarations.Length != 1)
        {
            reason = $"the file does not declare exactly one class named '{oldName}'";
            return null;
        }
        var declaration = declarations[0];
        var refusal = ClassRenameRefusalReason(root, declaration, oldName);
        if (refusal != null)
        {
            reason = refusal;
            return null;
        }
        if (root.DescendantTokens().Any(token => token.IsKind(SyntaxKind.IdentifierToken)
                                                && token.ValueText == newName))
        {
            reason = $"'{newName}' is already used as an identifier in the file";
            return null;
        }

        // References after a dot are renamed only when the left side is the class's own
        // namespace or enclosing type; anything else binds to a different declaration.
        var selfPrefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ns in declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>())
        {
            var text2 = DotText(ns.Name);
            if (text2 != null)
            {
                selfPrefixes.Add(text2);
                var dot = text2.LastIndexOf('.');
                selfPrefixes.Add(dot < 0 ? text2 : text2[(dot + 1)..]);
            }
        }
        foreach (var type in declaration.Ancestors().OfType<TypeDeclarationSyntax>())
        {
            selfPrefixes.Add(type.Identifier.ValueText);
        }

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
            SyntaxToken token;
            switch (node)
            {
                case IdentifierNameSyntax identifier when identifier.Identifier.ValueText == oldName:
                    token = identifier.Identifier;
                    break;
                case GenericNameSyntax generic when generic.Identifier.ValueText == oldName:
                    token = generic.Identifier;
                    break;
                default:
                    continue;
            }
            if (TryGetDotLeft(node, out var leftText))
            {
                if (leftText != null && selfPrefixes.Contains(leftText))
                {
                    tokens.Add(token);
                }
                // Otherwise the reference binds to something else: leave it untouched.
            }
            else
            {
                tokens.Add(token);
            }
        }
        var renamed = root.ReplaceTokens(tokens,
            (original, _) => SyntaxFactory.Identifier(original.LeadingTrivia, newName, original.TrailingTrivia));
        return renamed.ToFullString();
    }

    /// <summary>
    /// Why the old name cannot be safely renamed in this file, or null when it can: the old name
    /// is also declared in the file as anything else — another type, a member, a local, a
    /// parameter — so renaming its references would change what they bind to.
    /// </summary>
    public static string? ClassRenameRefusalReason(string text, string oldName)
    {
        var root = CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
        var declarations = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Where(declaration => declaration.Identifier.ValueText == oldName)
            .ToArray();
        if (declarations.Length != 1)
        {
            return $"the file does not declare exactly one class named '{oldName}'";
        }
        return ClassRenameRefusalReason(root, declarations[0], oldName);
    }

    private static string? ClassRenameRefusalReason(CompilationUnitSyntax root,
        ClassDeclarationSyntax declaration, string oldName)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                // Other types with the same name (the one class declaration is the rename target).
                case TypeDeclarationSyntax type when !ReferenceEquals(type, declaration)
                    && type.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as a type in the file";
                case EnumDeclarationSyntax enumDeclaration
                    when enumDeclaration.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as a type in the file";
                case DelegateDeclarationSyntax delegateDeclaration
                    when delegateDeclaration.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as a type in the file";
                // Members.
                case MethodDeclarationSyntax method when method.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as a method in the file";
                case PropertyDeclarationSyntax property when property.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as a property in the file";
                case EventDeclarationSyntax eventDeclaration
                    when eventDeclaration.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as an event in the file";
                case EnumMemberDeclarationSyntax enumMember
                    when enumMember.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as an enum member in the file";
                // Fields, locals, using/fixed/for variables all declare through a variable.
                case VariableDeclaratorSyntax variable when variable.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as a variable in the file";
                // Local functions declare a name too.
                case LocalFunctionStatementSyntax localFunction
                    when localFunction.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as a local function in the file";
                // Parameters (methods, constructors, lambdas, indexers, catch clauses).
                case ParameterSyntax parameter when parameter.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as a parameter in the file";
                case CatchDeclarationSyntax catchDeclaration
                    when catchDeclaration.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as a catch variable in the file";
                case ForEachStatementSyntax forEach when forEach.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as a loop variable in the file";
                case TypeParameterSyntax typeParameter
                    when typeParameter.Identifier.ValueText == oldName:
                    return $"'{oldName}' is also declared as a type parameter in the file";
            }
        }
        return null;
    }

    /// <summary>
    /// True when the node is the name after a dot (member access, qualified name or alias
    /// qualified name); the left side's rightmost identifier text is returned.
    /// </summary>
    private static bool TryGetDotLeft(SyntaxNode node, out string? leftText)
    {
        leftText = null;
        switch (node.Parent)
        {
            case MemberAccessExpressionSyntax member when ReferenceEquals(member.Name, node):
                leftText = RightmostIdentifierText(member.Expression);
                return true;
            case QualifiedNameSyntax qualified when ReferenceEquals(qualified.Right, node):
                leftText = RightmostIdentifierText(qualified.Left);
                return true;
            case AliasQualifiedNameSyntax alias when ReferenceEquals(alias.Name, node):
                leftText = alias.Alias.Identifier.ValueText;
                return true;
            default:
                return false;
            }
    }

    private static string? RightmostIdentifierText(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        GenericNameSyntax generic => generic.Identifier.ValueText,
        MemberAccessExpressionSyntax member => RightmostIdentifierText(member.Name),
        _ => null
    };

    private static string? RightmostIdentifierText(TypeSyntax type) => type switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        GenericNameSyntax generic => generic.Identifier.ValueText,
        QualifiedNameSyntax qualified => RightmostIdentifierText(qualified.Right),
        AliasQualifiedNameSyntax alias => RightmostIdentifierText(alias.Name),
        _ => null
    };

    private static string? DotText(TypeSyntax type) => type switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        GenericNameSyntax generic => generic.Identifier.ValueText,
        PredefinedTypeSyntax predefined => predefined.Keyword.ValueText,
        QualifiedNameSyntax qualified => DotText(qualified.Left) is { } left
            && DotText(qualified.Right) is { } right
            ? left + "." + right
            : null,
        AliasQualifiedNameSyntax alias => DotText(alias.Name),
        _ => null
    };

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
