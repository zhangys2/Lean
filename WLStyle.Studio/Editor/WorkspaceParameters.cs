using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace WLStyle.Studio.Editor;

/// <summary>One parameter read from literal AddParameter(...) calls in workspace source.</summary>
public sealed record WorkspaceParameterInfo(
    string Name, string Type, string Default, decimal? Min, decimal? Max, decimal? Step,
    bool Editable, string? Reason);

/// <summary>
/// Result of scanning one compiled set for parameters. <see cref="StrategyTypeName"/> is the
/// full name of the one strategy class declared in the selected file whose base chain reaches
/// WLStrategyBase inside the set; null when there is no such class or several, in which case
/// <see cref="Parameters"/> is empty.
/// </summary>
public sealed record WorkspaceParameterScan(
    string? StrategyTypeName, IReadOnlyList<WorkspaceParameterInfo> Parameters,
    IReadOnlyList<string> StrategyPartPaths);

/// <summary>
/// Reads AddParameter(...) calls from Roslyn syntax trees only; no strategy code is run or
/// loaded. The real overload is
/// <c>AddParameter&lt;T&gt;(string name, T defaultValue, T minValue, T maxValue, T step)</c>
/// on WLStrategyBase (Algorithm.WLStyle/WLStrategyBase.cs); T is inferred from the arguments,
/// so every numeric argument must be the same literal type and the type is derived the way the
/// engine derives it (int / double / decimal; anything else is not editable). Literals,
/// negative numbers, numeric suffixes, named arguments and omitted arguments are understood;
/// a call with any non-literal argument, or inside a loop, condition, lambda or local function,
/// is listed as "set in code" and is not editable. Duplicate names are not editable. Broken
/// syntax never throws: what cannot be read is simply not listed.
/// </summary>
public static class WorkspaceParameters
{
    public const string SetInCodeReason = "set in code";
    public const string DuplicateReason = "duplicate parameter name";
    public const string UnsupportedTypeReason = "unsupported parameter type";
    public const string MixedTypesReason = "arguments have different types";
    public const string MissingArgumentReason = "not all arguments are supplied";
    public const string UnknownArgumentReason = "unrecognized argument name";
    public const string BoundRangeReason = "bound is outside the supported range";

    private const string BaseTypeName = "WLStrategyBase";
    private const int MaxBaseDepth = 12;

    private static readonly string[] ArgumentNames =
        { "name", "defaultValue", "minValue", "maxValue", "step" };

    /// <summary>
    /// Scans the compiled set (selected file plus shared/**) for the strategy class declared in
    /// <paramref name="selectedPath"/> and its literal parameters. Never throws for bad source.
    /// </summary>
    public static WorkspaceParameterScan Scan(
        IReadOnlyDictionary<string, byte[]> sources, string selectedPath)
    {
        try
        {
            return ScanCore(sources, selectedPath);
        }
        catch (Exception)
        {
            // Fail closed: an unreadable set lists no parameters, never a 500.
            return new WorkspaceParameterScan(null, Array.Empty<WorkspaceParameterInfo>(),
                Array.Empty<string>());
        }
    }

    private static WorkspaceParameterScan ScanCore(
        IReadOnlyDictionary<string, byte[]> sources, string selectedPath)
    {
        var trees = new List<(string Path, CompilationUnitSyntax Root)>();
        foreach (var (path, bytes) in sources.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var text = SourceTextFormat.Detect(bytes).Decode(bytes);
            var tree = CSharpSyntaxTree.ParseText(text, path: path);
            trees.Add((path, tree.GetCompilationUnitRoot()));
        }

        var index = new ClassIndex(trees);
        var candidates = index.ClassesInFile(selectedPath)
            .Where(declaration => ReachesBase(index, declaration))
            .Select(declaration => index.FullName(declaration))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (candidates.Length != 1)
        {
            return new WorkspaceParameterScan(null, Array.Empty<WorkspaceParameterInfo>(),
                Array.Empty<string>());
        }

        var strategyTypeName = candidates[0];
        var declarations = new List<ClassDeclarationSyntax>();
        CollectWithBases(index, strategyTypeName, declarations);

        var calls = new List<(ClassDeclarationSyntax Owner, InvocationExpressionSyntax Invocation)>();
        foreach (var declaration in declarations)
        {
            foreach (var invocation in declaration.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (!IsAddParameterCall(invocation))
                {
                    continue;
                }
                // The call must belong to this class, not to a type nested inside it.
                var nearestType = invocation.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                if (!ReferenceEquals(nearestType, declaration))
                {
                    continue;
                }
                calls.Add((declaration, invocation));
            }
        }

        var parameters = new List<WorkspaceParameterInfo>();
        foreach (var (_, invocation) in calls)
        {
            if (ReadCall(invocation, out var info))
            {
                parameters.Add(info);
            }
        }

        // Duplicate names are never editable, whatever the declarations say.
        var duplicates = parameters.GroupBy(info => info.Name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (duplicates.Count != 0)
        {
            parameters = parameters.Select(info => duplicates.Contains(info.Name)
                    ? info with { Editable = false, Reason = DuplicateReason }
                    : info)
                .ToList();
        }

        parameters.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
        var partPaths = index.PartPathsOf(strategyTypeName);
        return new WorkspaceParameterScan(strategyTypeName, parameters, partPaths);
    }

    /// <summary>The strategy class parts plus every base class found inside the same set.</summary>
    private static void CollectWithBases(ClassIndex index, string typeName,
        List<ClassDeclarationSyntax> collected)
    {
        string? currentFullName = typeName;
        for (var depth = 0; depth < MaxBaseDepth && currentFullName != null; depth++)
        {
            if (!index.TryGetParts(currentFullName, out var parts) || parts == null)
            {
                return;
            }
            collected.AddRange(parts);
            var baseName = index.BaseName(parts[0]);
            if (baseName == null || baseName == BaseTypeName)
            {
                return;
            }
            var baseDeclaration = index.ResolveUnique(baseName);
            currentFullName = baseDeclaration == null ? null : index.FullName(baseDeclaration);
        }
    }

    private static bool ReachesBase(ClassIndex index, ClassDeclarationSyntax declaration)
    {
        ClassDeclarationSyntax? current = declaration;
        for (var depth = 0; depth < MaxBaseDepth && current != null; depth++)
        {
            var baseName = index.BaseName(current);
            if (baseName == null)
            {
                return false;
            }
            if (baseName == BaseTypeName)
            {
                return true;
            }
            current = index.ResolveUnique(baseName);
        }
        return false;
    }

    private static bool IsAddParameterCall(InvocationExpressionSyntax invocation)
    {
        return invocation.Expression switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText == "AddParameter",
            GenericNameSyntax generic => generic.Identifier.ValueText == "AddParameter",
            MemberAccessExpressionSyntax member => member.Name is IdentifierNameSyntax or GenericNameSyntax
                && member.Name.Identifier.ValueText == "AddParameter",
            _ => false
        };
    }

    private static bool ReadCall(InvocationExpressionSyntax invocation, out WorkspaceParameterInfo info)
    {
        info = null!;
        var arguments = invocation.ArgumentList.Arguments;

        // The name must be a literal string; otherwise the call cannot be listed at all.
        ExpressionSyntax? nameExpression = null;
        foreach (var argument in arguments)
        {
            if (argument.NameColon == null && nameExpression == null)
            {
                nameExpression = argument.Expression;
                break;
            }
            if (argument.NameColon is { } colon
                && colon.Name.Identifier.ValueText == ArgumentNames[0])
            {
                nameExpression = argument.Expression;
                break;
            }
        }
        if (nameExpression == null || !TryReadStringLiteral(nameExpression, out var name) || name.Length == 0)
        {
            return false;
        }

        // Named arguments take their named slot; positional arguments fill the remaining
        // slots in declaration order (the C# rule, so mixed calls map correctly).
        var supplied = new ExpressionSyntax?[ArgumentNames.Length];
        var positionalSlot = 0;
        foreach (var argument in arguments)
        {
            int slot;
            if (argument.NameColon is { } nameColon)
            {
                slot = Array.IndexOf(ArgumentNames, nameColon.Name.Identifier.ValueText);
                if (slot < 0)
                {
                    info = new WorkspaceParameterInfo(name, "?", "?", null, null, null, false,
                        UnknownArgumentReason);
                    return true;
                }
            }
            else
            {
                while (positionalSlot < supplied.Length && supplied[positionalSlot] != null)
                {
                    positionalSlot++;
                }
                slot = positionalSlot;
                positionalSlot++;
            }
            if (slot >= supplied.Length || supplied[slot] != null)
            {
                info = new WorkspaceParameterInfo(name, "?", "?", null, null, null, false,
                    UnknownArgumentReason);
                return true;
            }
            supplied[slot] = argument.Expression;
        }

        var setInCode = IsSetInCode(invocation);
        if (supplied.Skip(1).Any(expression => expression == null))
        {
            info = new WorkspaceParameterInfo(name, "?", "?", null, null, null, false,
                setInCode ? SetInCodeReason : MissingArgumentReason);
            return true;
        }

        var literals = new LiteralValue?[4];
        for (var i = 0; i < 4; i++)
        {
            if (!TryReadNumericLiteral(supplied[i + 1]!, out var literal))
            {
                info = new WorkspaceParameterInfo(name, "?", "?", null, null, null, false,
                    SetInCodeReason);
                return true;
            }
            literals[i] = literal;
        }

        var kinds = literals.Select(literal => literal!.Kind).Distinct().ToArray();
        if (kinds.Length != 1)
        {
            info = new WorkspaceParameterInfo(name, "?", "?", null, null, null, false,
                setInCode ? SetInCodeReason : MixedTypesReason);
            return true;
        }
        var kind = kinds[0];
        if (kind is not (LiteralKind.Int or LiteralKind.Double or LiteralKind.Decimal))
        {
            info = new WorkspaceParameterInfo(name, TypeText(kind), "?", null, null, null, false,
                setInCode ? SetInCodeReason : UnsupportedTypeReason);
            return true;
        }

        if (!TryBound(literals[1]!, out var min) || !TryBound(literals[2]!, out var max)
            || !TryBound(literals[3]!, out var step))
        {
            info = new WorkspaceParameterInfo(name, TypeText(kind), DefaultText(literals[0]!),
                null, null, null, false, setInCode ? SetInCodeReason : BoundRangeReason);
            return true;
        }

        info = new WorkspaceParameterInfo(name, TypeText(kind), DefaultText(literals[0]!),
            min, max, step, !setInCode, setInCode ? SetInCodeReason : null);
        return true;
    }

    /// <summary>Loops, conditions, lambdas and local functions between the call and its class.</summary>
    private static bool IsSetInCode(InvocationExpressionSyntax invocation)
    {
        foreach (var ancestor in invocation.Ancestors())
        {
            if (ancestor is TypeDeclarationSyntax)
            {
                return false;
            }
            if (ancestor is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax
                or DoStatementSyntax or IfStatementSyntax or SwitchStatementSyntax
                or ConditionalExpressionSyntax or SwitchExpressionSyntax
                or AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryReadStringLiteral(ExpressionSyntax expression, out string value)
    {
        value = string.Empty;
        expression = Unwrap(expression);
        if (expression is LiteralExpressionSyntax literal
            && literal.Token.Kind() == SyntaxKind.StringLiteralToken)
        {
            value = literal.Token.ValueText;
            return true;
        }
        return false;
    }

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    expression = parenthesized.Expression;
                    continue;
                case PrefixUnaryExpressionSyntax unary
                    when unary.IsKind(SyntaxKind.UnaryMinusExpression)
                         || unary.IsKind(SyntaxKind.UnaryPlusExpression):
                    expression = unary.Operand;
                    continue;
                default:
                    return expression;
            }
        }
    }

    private static bool TryReadNumericLiteral(ExpressionSyntax expression, out LiteralValue value)
    {
        value = default;
        var negative = false;
        while (true)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    expression = parenthesized.Expression;
                    continue;
                case PrefixUnaryExpressionSyntax unary
                    when unary.IsKind(SyntaxKind.UnaryMinusExpression)
                         || unary.IsKind(SyntaxKind.UnaryPlusExpression):
                    negative = unary.IsKind(SyntaxKind.UnaryMinusExpression) ? !negative : negative;
                    expression = unary.Operand;
                    continue;
                case LiteralExpressionSyntax literal
                    when literal.Token.Kind() == SyntaxKind.NumericLiteralToken:
                    return TryParseNumericToken(literal.Token.Text, negative, out value);
                default:
                    return false;
            }
        }
    }

    private enum LiteralKind { Int, Double, Decimal, Other }

    private sealed record LiteralValue(LiteralKind Kind, decimal Decimal, double Double, string Text);

    private static bool TryParseNumericToken(string text, bool negative, out LiteralValue value)
    {
        value = default;
        var cleaned = text.Replace("_", string.Empty);
        LiteralKind kind;
        string number;
        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            || cleaned.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            // Hex and binary literals are integers; their digits may contain 'e'/'E'.
            var digits = cleaned[2..].TrimEnd('u', 'U', 'l', 'L');
            var hasSuffix = digits.Length != cleaned.Length - 2;
            kind = hasSuffix ? LiteralKind.Other : LiteralKind.Int;
            number = cleaned[..2] + digits;
        }
        else
        {
            var suffix = cleaned[^1];
            if (suffix is 'm' or 'M')
            {
                kind = LiteralKind.Decimal;
                number = cleaned[..^1];
            }
            else if (suffix is 'f' or 'F' or 'd' or 'D')
            {
                // float is not a supported engine parameter type; keep it distinct so the call
                // is listed as not editable instead of being guessed into a double.
                kind = suffix is 'f' or 'F' ? LiteralKind.Other : LiteralKind.Double;
                number = cleaned[..^1];
            }
            else if (cleaned.Contains('.') || cleaned.Contains('e') || cleaned.Contains('E'))
            {
                kind = LiteralKind.Double;
                number = cleaned;
            }
            else if (suffix is 'u' or 'U' or 'l' or 'L')
            {
                // uint/long/ulong literals infer a type the engine does not support.
                kind = LiteralKind.Other;
                number = cleaned.TrimEnd('u', 'U', 'l', 'L');
            }
            else
            {
                kind = LiteralKind.Int;
                number = cleaned;
            }
        }

        var sign = negative ? -1 : 1;
        switch (kind)
        {
            case LiteralKind.Int:
                if (!TryParseInteger(number, out var integer) || integer < int.MinValue || integer > int.MaxValue)
                {
                    kind = LiteralKind.Other;
                    value = new LiteralValue(kind, 0m, 0d, text);
                    return true;
                }
                value = new LiteralValue(kind, sign * integer, sign * integer,
                    (sign * integer).ToString(System.Globalization.CultureInfo.InvariantCulture));
                return true;
            case LiteralKind.Double:
                if (!double.TryParse(number, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var real)
                    || !double.IsFinite(real))
                {
                    return false;
                }
                real *= sign;
                value = new LiteralValue(kind, 0m, real,
                    real.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return true;
            case LiteralKind.Decimal:
                if (!decimal.TryParse(number, System.Globalization.NumberStyles.Number,
                        System.Globalization.CultureInfo.InvariantCulture, out var dec))
                {
                    return false;
                }
                dec *= sign;
                value = new LiteralValue(kind, dec, (double)dec,
                    dec.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return true;
            default:
                value = new LiteralValue(LiteralKind.Other, 0m, 0d, text);
                return true;
        }
    }

    private static bool TryParseInteger(string number, out long value)
    {
        value = 0;
        try
        {
            if (number.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                value = Convert.ToInt64(number[2..], 16);
                return true;
            }
            if (number.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
            {
                value = Convert.ToInt64(number[2..], 2);
                return true;
            }
            return long.TryParse(number, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out value);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Min/max/step as the decimal the engine compares against; null when unrepresentable.</summary>
    private static bool TryBound(LiteralValue literal, out decimal? bound)
    {
        bound = null;
        switch (literal.Kind)
        {
            case LiteralKind.Int:
            case LiteralKind.Decimal:
                bound = literal.Decimal;
                return true;
            case LiteralKind.Double:
                // Mirror BacktestValidation.TryParseEngineValue: finite and within decimal reach.
                if (Math.Abs(literal.Double) > 7.9e27)
                {
                    return false;
                }
                try
                {
                    bound = (decimal)literal.Double;
                    return true;
                }
                catch (OverflowException)
                {
                    return false;
                }
            default:
                return false;
        }
    }

    private static string DefaultText(LiteralValue literal) => literal.Text;

    private static string TypeText(LiteralKind kind) => kind switch
    {
        LiteralKind.Int => "int",
        LiteralKind.Double => "double",
        LiteralKind.Decimal => "decimal",
        _ => "?"
    };

    /// <summary>Classes of the compiled set, indexed for partial parts and base-chain walks.</summary>
    private sealed class ClassIndex
    {
        private readonly Dictionary<string, List<ClassDeclarationSyntax>> _partsByFullName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ClassDeclarationSyntax>> _bySimpleName = new(StringComparer.Ordinal);
        private readonly Dictionary<ClassDeclarationSyntax, string> _fullNames = new();
        private readonly Dictionary<ClassDeclarationSyntax, string?> _baseNames = new();
        private readonly Dictionary<string, List<ClassDeclarationSyntax>> _byFile = new(StringComparer.Ordinal);
        private readonly Dictionary<ClassDeclarationSyntax, string> _fileByDecl = new();

        public ClassIndex(List<(string Path, CompilationUnitSyntax Root)> trees)
        {
            foreach (var (path, root) in trees)
            {
                foreach (var declaration in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    var fullName = ComputeFullName(declaration);
                    _fullNames[declaration] = fullName;
                    if (!_partsByFullName.TryGetValue(fullName, out var parts))
                    {
                        _partsByFullName[fullName] = parts = new List<ClassDeclarationSyntax>();
                    }
                    parts.Add(declaration);
                    var simple = declaration.Identifier.ValueText;
                    if (!_bySimpleName.TryGetValue(simple, out var simpleParts))
                    {
                        _bySimpleName[simple] = simpleParts = new List<ClassDeclarationSyntax>();
                    }
                    simpleParts.Add(declaration);
                    if (!_byFile.TryGetValue(path, out var fileParts))
                    {
                        _byFile[path] = fileParts = new List<ClassDeclarationSyntax>();
                    }
                    fileParts.Add(declaration);
                    _fileByDecl[declaration] = path;
                    _baseNames[declaration] = BaseNameOf(declaration);
                }
            }
        }

        public string FullName(ClassDeclarationSyntax declaration) => _fullNames[declaration];

        /// <summary>The files that declare this full type name (partial parts), sorted.</summary>
        public IReadOnlyList<string> PartPathsOf(string fullName) =>
            _partsByFullName.TryGetValue(fullName, out var parts) && parts != null
                ? parts.Select(part => _fileByDecl[part]).Distinct(StringComparer.Ordinal)
                    .OrderBy(path => path, StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();

        public IReadOnlyList<ClassDeclarationSyntax> ClassesInFile(string path) =>
            _byFile.TryGetValue(path, out var parts) ? parts : Array.Empty<ClassDeclarationSyntax>();

        public bool TryGetParts(string fullName, out List<ClassDeclarationSyntax>? parts) =>
            _partsByFullName.TryGetValue(fullName, out parts);

        public string? BaseName(ClassDeclarationSyntax declaration) => _baseNames[declaration];

        /// <summary>The one class with this simple name, or null when absent or ambiguous.</summary>
        public ClassDeclarationSyntax? ResolveUnique(string simpleName) =>
            _bySimpleName.TryGetValue(simpleName, out var parts) && parts.Count == 1 ? parts[0] : null;

        private static string ComputeFullName(ClassDeclarationSyntax declaration)
        {
            var nested = new Stack<string>();
            for (var current = declaration; current != null; current = current.Parent as ClassDeclarationSyntax)
            {
                nested.Push(current.Identifier.ValueText);
            }
            var name = string.Join("+", nested);
            // Ancestors() enumerates innermost first; namespaces compose outermost first.
            var ns = string.Join(".", declaration.Ancestors()
                .OfType<BaseNamespaceDeclarationSyntax>()
                .Select(item => item.Name.ToString())
                .Reverse());
            return ns.Length == 0 ? name : ns + "." + name;
        }

        private static string? BaseNameOf(ClassDeclarationSyntax declaration)
        {
            var baseList = declaration.BaseList;
            if (baseList == null || baseList.Types.Count == 0)
            {
                return null;
            }
            return RightmostName(baseList.Types[0].Type);
        }

        private static string? RightmostName(TypeSyntax type) => type switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            GenericNameSyntax generic => generic.Identifier.ValueText,
            QualifiedNameSyntax qualified => RightmostName(qualified.Right),
            AliasQualifiedNameSyntax alias => RightmostName(alias.Name),
            _ => null
        };
    }
}
