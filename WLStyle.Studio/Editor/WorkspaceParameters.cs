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
/// WLStrategyBase with certainty inside the set — or whose chain cannot be resolved with
/// certainty, in which case its own parameters are listed not editable with a reason. Null when
/// there is no such class or several, in which case <see cref="Parameters"/> is empty.
/// </summary>
public sealed record WorkspaceParameterScan(
    string? StrategyTypeName, IReadOnlyList<WorkspaceParameterInfo> Parameters,
    IReadOnlyList<string> StrategyPartPaths);

/// <summary>
/// Reads AddParameter(...) calls from Roslyn syntax trees only; no strategy code is run or
/// loaded. The real overload is
/// <c>AddParameter&lt;T&gt;(string name, T defaultValue, T minValue, T maxValue, T step)</c>
/// on WLStrategyBase (Algorithm.WLStyle/WLStrategyBase.cs). An explicit type argument
/// (<c>AddParameter&lt;decimal&gt;(...)</c>) sets the type — int, decimal or double; anything
/// else is not editable. Without one, T is inferred the way C# infers it: int with double is
/// double, int with decimal is decimal, double with decimal does not compile and is not
/// editable; any other literal type (float, long, uint, ...) is not editable. Only bare
/// <c>AddParameter(...)</c>, <c>this.AddParameter(...)</c> and <c>base.AddParameter(...)</c>
/// calls count. Literals, negative numbers, numeric suffixes, named arguments and omitted
/// arguments are understood; a call with any non-literal argument, inside a loop, condition,
/// lambda, local function or catch, or on the right of &amp;&amp;, || or ??, is listed as
/// "set in code" and is not editable. One row per exact name: duplicates collapse into a single
/// not-editable row, and names differing only by case are listed separately, not editable, with
/// a reason — the engine treats them as distinct parameters, so they never block a run. Base
/// classes are resolved by full type name across all partial parts, respecting namespaces and
/// the file's using lines; a chain that cannot be resolved with certainty lists the strategy's
/// own parameters as not editable with a reason instead of guessing from a same-named class.
/// Broken syntax never throws: what cannot be read is simply not listed.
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
    public const string CaseCollisionReason = "differs only by letter case from another parameter name";
    public const string BaseChainReason = "a base class could not be resolved with certainty";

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

    /// <summary>
    /// The full names of the classes declared in <paramref name="selectedPath"/> whose base chain
    /// reaches WLStrategyBase with certainty (namespace-aware lookup inside the set; the engine
    /// base itself lives outside the set). Never throws for bad source. Used by the scan and by
    /// the built-in clone checks, so both count runnable strategies the same way.
    /// </summary>
    public static IReadOnlyList<string> RunnableStrategyTypeNames(
        IReadOnlyDictionary<string, byte[]> sources, string selectedPath)
    {
        try
        {
            var index = new ClassIndex(ParseTrees(sources));
            return index.ClassesInFile(selectedPath)
                .Where(declaration => WalkChain(index, declaration).State == ChainState.Reaches)
                .Select(declaration => index.FullName(declaration))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    private static List<(string Path, CompilationUnitSyntax Root)> ParseTrees(
        IReadOnlyDictionary<string, byte[]> sources)
    {
        var trees = new List<(string Path, CompilationUnitSyntax Root)>();
        foreach (var (path, bytes) in sources.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var text = SourceTextFormat.Detect(bytes).Decode(bytes);
            var tree = CSharpSyntaxTree.ParseText(text, path: path);
            trees.Add((path, tree.GetCompilationUnitRoot()));
        }
        return trees;
    }

    private static WorkspaceParameterScan ScanCore(
        IReadOnlyDictionary<string, byte[]> sources, string selectedPath)
    {
        var index = new ClassIndex(ParseTrees(sources));
        var walks = index.ClassesInFile(selectedPath)
            .Select(declaration => (Declaration: declaration, FullName: index.FullName(declaration),
                Walk: WalkChain(index, declaration)))
            .ToArray();

        string? strategyTypeName;
        List<ClassDeclarationSyntax> declarations;
        string? forcedReason = null;
        var reaching = walks.Where(walk => walk.Walk.State == ChainState.Reaches)
            .Select(walk => walk.FullName)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (reaching.Length == 1)
        {
            strategyTypeName = reaching[0];
            var chain = walks.First(walk => walk.FullName == strategyTypeName
                    && walk.Walk.State == ChainState.Reaches)
                .Walk.Chain;
            declarations = chain.SelectMany(fullName => index.PartsOf(fullName)).ToList();
        }
        else if (reaching.Length == 0)
        {
            var unknown = walks.Where(walk => walk.Walk.State == ChainState.Unknown)
                .Select(walk => walk.FullName)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (unknown.Length != 1)
            {
                return new WorkspaceParameterScan(null, Array.Empty<WorkspaceParameterInfo>(),
                    Array.Empty<string>());
            }
            // The chain cannot be resolved with certainty: the class is listed as the strategy,
            // but its own parameters are not editable rather than guessed from a same-named class.
            strategyTypeName = unknown[0];
            declarations = index.PartsOf(strategyTypeName).ToList();
            forcedReason = BaseChainReason;
        }
        else
        {
            return new WorkspaceParameterScan(null, Array.Empty<WorkspaceParameterInfo>(),
                Array.Empty<string>());
        }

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

        // One row per exact name: exact duplicates collapse into a single not-editable row.
        var rows = parameters.GroupBy(info => info.Name, StringComparer.Ordinal)
            .Select(group =>
            {
                var list = group.ToList();
                return list.Count > 1
                    ? list[0] with { Editable = false, Reason = DuplicateReason }
                    : list[0];
            })
            .ToList();

        // Names differing only by letter case are separate parameters in the engine: list both,
        // not editable, with a reason. They never block a run.
        var caseColliding = rows.GroupBy(info => info.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(info => info.Name).Distinct(StringComparer.Ordinal).Count() > 1)
            .SelectMany(group => group)
            .ToHashSet();
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Editable && caseColliding.Contains(rows[i]))
            {
                rows[i] = rows[i] with { Editable = false, Reason = CaseCollisionReason };
            }
        }

        if (forcedReason != null)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].Editable)
                {
                    rows[i] = rows[i] with { Editable = false, Reason = forcedReason };
                }
            }
        }

        rows.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
        var partPaths = index.PartPathsOf(strategyTypeName);
        return new WorkspaceParameterScan(strategyTypeName, rows, partPaths);
    }

    private enum ChainState { Reaches, DeadEnd, Unknown }

    private sealed record ChainWalk(ChainState State, IReadOnlyList<string> Chain);

    /// <summary>
    /// Walks the base chain of one class by full type name across all partial parts. Reaches:
    /// every link resolved inside the set and the chain ends at WLStrategyBase (which lives
    /// outside the set). DeadEnd: proven not to reach it. Unknown: a link could not be resolved
    /// with certainty.
    /// </summary>
    private static ChainWalk WalkChain(ClassIndex index, ClassDeclarationSyntax start)
    {
        var chain = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? currentFullName = index.FullName(start);
        for (var depth = 0; depth < MaxBaseDepth; depth++)
        {
            if (currentFullName == null || !visited.Add(currentFullName))
            {
                return new ChainWalk(ChainState.DeadEnd, chain); // a cycle provably never reaches the base
            }
            chain.Add(currentFullName);
            var (baseType, basePart, conflicting) = index.BaseTypeOf(currentFullName);
            if (conflicting)
            {
                return new ChainWalk(ChainState.Unknown, chain);
            }
            if (baseType == null || basePart == null)
            {
                return new ChainWalk(ChainState.DeadEnd, chain); // no base list on any part
            }
            var resolved = index.ResolveBase(baseType, basePart);
            if (resolved == null)
            {
                // The engine base lives outside the compiled set; any other unresolvable base
                // leaves the chain uncertain.
                return new ChainWalk(
                    RightmostName(baseType) == BaseTypeName ? ChainState.Reaches : ChainState.Unknown,
                    chain);
            }
            if (!index.TryGetParts(resolved, out var parts) || parts == null || parts.Count == 0)
            {
                return new ChainWalk(ChainState.Unknown, chain);
            }
            currentFullName = resolved;
        }
        return new ChainWalk(ChainState.Unknown, chain); // depth exceeded: uncertain
    }

    private static bool IsAddParameterCall(InvocationExpressionSyntax invocation)
    {
        switch (invocation.Expression)
        {
            case IdentifierNameSyntax identifier:
                return identifier.Identifier.ValueText == "AddParameter";
            case GenericNameSyntax generic:
                return generic.Identifier.ValueText == "AddParameter";
            case MemberAccessExpressionSyntax member:
                // Only this.AddParameter(...) and base.AddParameter(...) count; a call on
                // another object (other.AddParameter(...)) is not the strategy's own registration.
                return member.Expression is ThisExpressionSyntax or BaseExpressionSyntax
                    && member.Name.Identifier.ValueText == "AddParameter";
            default:
                return false;
        }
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

        // The parameter type: an explicit type argument wins; otherwise C# inference over the
        // four literals, exactly as the engine's generic overload infers T.
        LiteralKind kind;
        if (TryGetExplicitTypeArgument(invocation, out var explicitType))
        {
            switch (explicitType)
            {
                case "int": kind = LiteralKind.Int; break;
                case "decimal": kind = LiteralKind.Decimal; break;
                case "double": kind = LiteralKind.Double; break;
                default:
                    info = new WorkspaceParameterInfo(name, "?", "?", null, null, null, false,
                        setInCode ? SetInCodeReason : UnsupportedTypeReason);
                    return true;
            }
            foreach (var literal in literals)
            {
                if (!ConvertsTo(literal!.Kind, kind))
                {
                    // The call would not compile: no implicit conversion to the explicit type.
                    info = new WorkspaceParameterInfo(name, TypeText(kind), "?", null, null, null, false,
                        setInCode ? SetInCodeReason : MixedTypesReason);
                    return true;
                }
            }
        }
        else
        {
            var kinds = literals.Select(literal => literal!.Kind).ToArray();
            if (kinds.Any(k => k == LiteralKind.Other))
            {
                var allSame = kinds.Distinct().Count() == 1;
                info = new WorkspaceParameterInfo(name, "?", "?", null, null, null, false,
                    setInCode ? SetInCodeReason
                        : allSame ? UnsupportedTypeReason : MixedTypesReason);
                return true;
            }
            var hasDouble = kinds.Any(k => k == LiteralKind.Double);
            var hasDecimal = kinds.Any(k => k == LiteralKind.Decimal);
            if (hasDouble && hasDecimal)
            {
                // double and decimal do not convert to each other: inference fails to compile.
                info = new WorkspaceParameterInfo(name, "?", "?", null, null, null, false,
                    setInCode ? SetInCodeReason : MixedTypesReason);
                return true;
            }
            kind = hasDouble ? LiteralKind.Double
                : hasDecimal ? LiteralKind.Decimal
                : LiteralKind.Int;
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

    /// <summary>The explicit type argument of AddParameter&lt;T&gt;(...), when present.</summary>
    private static bool TryGetExplicitTypeArgument(InvocationExpressionSyntax invocation, out string? typeText)
    {
        typeText = null;
        GenericNameSyntax? generic = invocation.Expression switch
        {
            GenericNameSyntax direct => direct,
            MemberAccessExpressionSyntax { Name: GenericNameSyntax member } => member,
            _ => null
        };
        if (generic == null || generic.TypeArgumentList.Arguments.Count != 1)
        {
            return false;
        }
        // "?" marks an argument this reader cannot name (nullable, aliased, ...): explicit but
        // unsupported, so the call is listed not editable instead of being inferred.
        typeText = DotText(generic.TypeArgumentList.Arguments[0]) ?? "?";
        return true;
    }

    /// <summary>C# implicit numeric conversions among the supported literal kinds.</summary>
    private static bool ConvertsTo(LiteralKind from, LiteralKind to) =>
        from == to || (from == LiteralKind.Int && to is LiteralKind.Decimal or LiteralKind.Double);

    /// <summary>
    /// Loops, conditions, lambdas, local functions, catch clauses, and the right side of &amp;&amp;,
    /// || or ?? between the call and its class: the call may not run, so it is "set in code".
    /// </summary>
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
                or AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax
                or CatchClauseSyntax)
            {
                return true;
            }
            if (ancestor is BinaryExpressionSyntax binary
                && (binary.IsKind(SyntaxKind.LogicalAndExpression)
                    || binary.IsKind(SyntaxKind.LogicalOrExpression)
                    || binary.IsKind(SyntaxKind.CoalesceExpression))
                && binary.Right.Span.Contains(invocation.Span))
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

    /// <summary>The dotted text of a type syntax, dropping generic type arguments; null when unnameable.</summary>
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

    private static string? RightmostName(TypeSyntax type) => type switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        GenericNameSyntax generic => generic.Identifier.ValueText,
        QualifiedNameSyntax qualified => RightmostName(qualified.Right),
        AliasQualifiedNameSyntax alias => RightmostName(alias.Name),
        _ => null
    };

    /// <summary>Classes of the compiled set, indexed for partial parts and base-chain walks.</summary>
    private sealed class ClassIndex
    {
        private readonly Dictionary<string, List<ClassDeclarationSyntax>> _partsByFullName = new(StringComparer.Ordinal);
        private readonly Dictionary<ClassDeclarationSyntax, string> _fullNames = new();
        private readonly Dictionary<ClassDeclarationSyntax, string> _fileByDecl = new();
        private readonly Dictionary<string, List<ClassDeclarationSyntax>> _byFile = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CompilationUnitSyntax> _rootsByFile = new(StringComparer.Ordinal);
        private readonly Dictionary<string, FileUsings> _usingsByFile = new(StringComparer.Ordinal);

        public ClassIndex(List<(string Path, CompilationUnitSyntax Root)> trees)
        {
            foreach (var (path, root) in trees)
            {
                _rootsByFile[path] = root;
                foreach (var declaration in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    var fullName = ComputeFullName(declaration);
                    _fullNames[declaration] = fullName;
                    if (!_partsByFullName.TryGetValue(fullName, out var parts))
                    {
                        _partsByFullName[fullName] = parts = new List<ClassDeclarationSyntax>();
                    }
                    parts.Add(declaration);
                    if (!_byFile.TryGetValue(path, out var fileParts))
                    {
                        _byFile[path] = fileParts = new List<ClassDeclarationSyntax>();
                    }
                    fileParts.Add(declaration);
                    _fileByDecl[declaration] = path;
                }
            }
        }

        public string FullName(ClassDeclarationSyntax declaration) => _fullNames[declaration];

        public IReadOnlyList<ClassDeclarationSyntax> PartsOf(string fullName) =>
            _partsByFullName.TryGetValue(fullName, out var parts) && parts != null
                ? parts
                : Array.Empty<ClassDeclarationSyntax>();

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

        /// <summary>
        /// The base type of a full type name, taken across all partial parts (the base list may
        /// sit on any part), with the part that declares it. Conflicting base lists across parts
        /// are flagged so the walk treats the chain as uncertain.
        /// </summary>
        public (TypeSyntax? BaseType, ClassDeclarationSyntax? Part, bool Conflicting) BaseTypeOf(string fullName)
        {
            if (!_partsByFullName.TryGetValue(fullName, out var parts) || parts == null)
            {
                return (null, null, false);
            }
            TypeSyntax? found = null;
            ClassDeclarationSyntax? foundPart = null;
            var conflicting = false;
            foreach (var part in parts)
            {
                var baseType = part.BaseList is { Types.Count: > 0 } baseList
                    ? baseList.Types[0].Type
                    : null;
                if (baseType == null)
                {
                    continue;
                }
                if (found == null)
                {
                    found = baseType;
                    foundPart = part;
                }
                else if (!string.Equals(found.ToString(), baseType.ToString(), StringComparison.Ordinal))
                {
                    conflicting = true;
                }
            }
            return (found, foundPart, conflicting);
        }

        /// <summary>
        /// Resolves a base type syntax to a full name inside the set. A qualified name must match
        /// exactly; an unqualified one is looked up through the referencing part's own and
        /// enclosing namespaces and the file's using lines. Null when absent or ambiguous.
        /// </summary>
        public string? ResolveBase(TypeSyntax baseType, ClassDeclarationSyntax referencing)
        {
            switch (baseType)
            {
                case QualifiedNameSyntax qualified:
                    return MatchFullName(DotText(qualified));
                case AliasQualifiedNameSyntax alias:
                    // global::X matches like a qualified name; any other alias is not resolved.
                    return alias.Alias.Identifier.ValueText == "global"
                        ? MatchFullName(DotText(alias.Name))
                        : null;
                case IdentifierNameSyntax identifier:
                    return ResolveUnqualified(identifier.Identifier.ValueText, referencing);
                case GenericNameSyntax generic:
                    return ResolveUnqualified(generic.Identifier.ValueText, referencing);
                default:
                    return null;
            }
        }

        private string? ResolveUnqualified(string name, ClassDeclarationSyntax referencing)
        {
            var candidates = new HashSet<string>(StringComparer.Ordinal);
            // The referencing part's own and enclosing namespaces, innermost full name first,
            // then each outer prefix, then the global namespace.
            var levels = referencing.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
                .Select(ns => DotText(ns.Name))
                .Where(text => text != null)
                .ToList(); // innermost first
            var full = string.Join(".", levels.AsEnumerable().Reverse());
            var prefix = full;
            while (prefix.Length > 0)
            {
                candidates.Add(prefix + "." + name);
                var dot = prefix.LastIndexOf('.');
                prefix = dot < 0 ? string.Empty : prefix[..dot];
            }
            candidates.Add(name);
            // The file's using lines: plain namespace imports and aliases.
            var usings = UsingsOf(referencing);
            foreach (var imported in usings.Namespaces)
            {
                candidates.Add(imported + "." + name);
            }
            if (usings.Aliases.TryGetValue(name, out var aliasTarget))
            {
                candidates.Add(aliasTarget);
            }

            var matches = candidates
                .Select(MatchFullName)
                .Where(match => match != null)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        /// <summary>Exact full-name match; nested types also match their dotted form.</summary>
        private string? MatchFullName(string? dotted)
        {
            if (dotted == null)
            {
                return null;
            }
            string? match = null;
            foreach (var fullName in _partsByFullName.Keys)
            {
                if (string.Equals(fullName, dotted, StringComparison.Ordinal)
                    || string.Equals(fullName.Replace('+', '.'), dotted, StringComparison.Ordinal))
                {
                    if (match != null && !string.Equals(match, fullName, StringComparison.Ordinal))
                    {
                        return null; // ambiguous
                    }
                    match = fullName;
                }
            }
            return match;
        }

        private FileUsings UsingsOf(ClassDeclarationSyntax referencing)
        {
            var path = _fileByDecl[referencing];
            if (_usingsByFile.TryGetValue(path, out var cached))
            {
                return cached;
            }
            var usings = new FileUsings();
            void Collect(SyntaxList<UsingDirectiveSyntax> directives)
            {
                foreach (var directive in directives)
                {
                    if (directive.Name == null)
                    {
                        continue;
                    }
                    if (directive.Alias != null)
                    {
                        var target = DotText(directive.Name);
                        if (target != null)
                        {
                            usings.Aliases[directive.Alias.Name.Identifier.ValueText] = target;
                        }
                    }
                    else if (directive.StaticKeyword.IsKind(SyntaxKind.None))
                    {
                        var imported = DotText(directive.Name);
                        if (imported != null)
                        {
                            usings.Namespaces.Add(imported);
                        }
                    }
                }
            }
            if (_rootsByFile.TryGetValue(path, out var root))
            {
                Collect(root.Usings);
            }
            foreach (var ns in referencing.Ancestors().OfType<BaseNamespaceDeclarationSyntax>())
            {
                Collect(ns.Usings);
            }
            _usingsByFile[path] = usings;
            return usings;
        }

        private sealed class FileUsings
        {
            public List<string> Namespaces { get; } = new();
            public Dictionary<string, string> Aliases { get; } = new(StringComparer.Ordinal);
        }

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
    }
}
