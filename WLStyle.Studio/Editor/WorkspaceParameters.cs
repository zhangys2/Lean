using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace WLStyle.Studio.Editor;

/// <summary>One parameter read from the bound AddParameter(...) calls in workspace source.</summary>
public sealed record WorkspaceParameterInfo(
    string Name, string Type, string Default, decimal? Min, decimal? Max, decimal? Step,
    bool Editable, string? Reason);

/// <summary>
/// Result of scanning one compiled set for parameters. <see cref="StrategyTypeName"/> is the full
/// name of the one strategy class declared in the selected file that really derives from the
/// engine base — null when there is none, several, or the chain cannot be resolved, in which case
/// <see cref="Reason"/> says why and <see cref="Parameters"/> carries no editable rows.
/// <see cref="CapabilityVersion"/>/<see cref="CapabilityKeys"/> are the strategy's own
/// WLStudioCapabilities attribute declaration read from the same semantic model (null when the
/// strategy declares none), <see cref="CapabilityUnreadable"/> tells an attribute that is present
/// but whose declaration cannot be decoded apart from one that is absent, and
/// <see cref="ContractKnown"/> tells whether the engine reference
/// set exposes the attribute type at all — the endpoint turns these into setting capabilities
/// with the same mapping the catalog uses, and leaves the settings enabled when they cannot be
/// read.
/// </summary>
public sealed record WorkspaceParameterScan(
    string? StrategyTypeName, IReadOnlyList<WorkspaceParameterInfo> Parameters,
    IReadOnlyList<string> StrategyPartPaths, string? Reason,
    int? CapabilityVersion = null, IReadOnlyList<string>? CapabilityKeys = null,
    bool ContractKnown = false, bool CapabilityUnreadable = false);

/// <summary>
/// Reads AddParameter(...) calls from one in-memory Roslyn compilation (see
/// <see cref="StrategySemantics"/>); no strategy code is run or loaded, and the compilation is
/// never emitted. The real overload is
/// <c>AddParameter&lt;T&gt;(string name, T defaultValue, T minValue, T maxValue, T step)</c>
/// on WLStrategyBase (Algorithm.WLStyle/WLStrategyBase.cs). The strategy is the one non-abstract,
/// non-generic class declared in the selected file whose type symbol's base chain really reaches
/// <c>QuantConnect.Algorithm.WLStyle.WLStrategyBase</c> — partial classes, namespaces, usings,
/// aliases and interfaces need no rules of their own. A call counts only when its symbol is the
/// engine's <c>AddParameter&lt;T&gt;</c> called on the current instance; the type is the bound
/// <c>T</c> however it was spelled (<c>decimal</c>, <c>Decimal</c>, <c>System.Decimal</c>, an
/// alias), and the values are the compiler's constant values converted to <c>T</c>, so
/// <c>10L</c> for decimal and a <c>const</c> field work. A call is editable only when it always
/// runs during <c>Initialize</c>: directly in the body of an <c>Initialize</c> override in the
/// base chain, not inside a condition, loop, lambda, local function, <c>catch</c>, a
/// short-circuit right side (<c>&amp;&amp;</c>, <c>||</c>, <c>??</c>, <c>??=</c>, <c>?:</c>,
/// <c>?.</c>), or after a statement that can return early; everywhere else (constructors, field
/// initializers, helper methods) it is listed as "set in code". One row per exact name: duplicates
/// collapse into a single not-editable row, and names differing only by case are listed
/// separately, not editable, with a reason — the engine treats them as distinct parameters, so
/// they never block a run. When the source has compile errors, what still binds is listed; when
/// the base chain contains an error type, several strategies are declared, or the reference set is
/// missing, the scan returns a clear <see cref="WorkspaceParameterScan.Reason"/> and no editable
/// rows. Broken syntax never throws.
/// </summary>
public static class WorkspaceParameters
{
    public const string SetInCodeReason = "set in code";
    public const string DuplicateReason = "duplicate parameter name";
    public const string ConflictingDuplicateReason = "registered with different type or bounds";
    public const string UnsupportedTypeReason = "unsupported parameter type";
    public const string MixedTypesReason = "arguments have different types";
    public const string BoundRangeReason = "bound is outside the supported range";
    public const string MinAboveMaxReason = "minimum above maximum";
    public const string DefaultOutsideRangeReason = "default outside its range";
    public const string StepNotPositiveReason = "step not above zero";
    public const string CaseCollisionReason = "differs only by letter case from another parameter name";
    public const string BaseChainReason = StrategySemantics.UnresolvedBaseChainReason;
    public const string ScanFailedReason = "the source could not be analyzed";

    /// <summary>
    /// The Studio scorecard switch key (the engine's WLStrategyBase.StudioScoreCardKey). Reserved:
    /// Studio sends it with every workspace run, so a strategy knob of this name can never be set
    /// from a request — it is listed read-only with <see cref="ReservedScoreCardReason"/>.
    /// </summary>
    public const string ReservedScoreCardParameterName = "wl-scorecard";
    public const string ReservedScoreCardReason = "reserved by Studio; sent with every workspace run";

    /// <summary>The metadata name of the engine's capability attribute type.</summary>
    public const string CapabilityAttributeMetadataName =
        "QuantConnect.Algorithm.WLStyle.WLStudioCapabilitiesAttribute";

    /// <summary>
    /// Scans the compiled set (selected file plus shared/**) for the strategy class declared in
    /// <paramref name="selectedPath"/> and its parameters, binding against
    /// <paramref name="references"/>. Never throws for bad source. The parse symbols are those of
    /// <paramref name="configuration"/> (see <see cref="StrategySemantics.ParseOptionsFor"/>), so
    /// an #if block the real build compiles is visible to the scan.
    /// </summary>
    public static WorkspaceParameterScan Scan(
        IReadOnlyDictionary<string, byte[]> sources, string selectedPath,
        IReadOnlyList<MetadataReference> references, string configuration = "Release")
    {
        try
        {
            return ScanCore(sources, selectedPath, references, configuration);
        }
        catch (Exception)
        {
            // Fail closed: an unreadable set lists no parameters, never a 500.
            return new WorkspaceParameterScan(null, Array.Empty<WorkspaceParameterInfo>(),
                Array.Empty<string>(), ScanFailedReason);
        }
    }

    /// <summary>
    /// The full names of the non-abstract, non-generic classes declared in
    /// <paramref name="selectedPath"/> whose base chain really reaches the engine base. Never
    /// throws for bad source. Used by the built-in clone checks, so the list and the clone count
    /// runnable strategies the same way.
    /// </summary>
    public static IReadOnlyList<string> RunnableStrategyTypeNames(
        IReadOnlyDictionary<string, byte[]> sources, string selectedPath,
        IReadOnlyList<MetadataReference> references, string configuration = "Release")
    {
        try
        {
            var compilation = StrategySemantics.Compile(sources, references, configuration);
            var engineBase = StrategySemantics.EngineBase(compilation);
            if (engineBase == null)
            {
                return Array.Empty<string>();
            }
            var tree = compilation.SyntaxTrees.FirstOrDefault(candidate =>
                string.Equals(candidate.FilePath, selectedPath, StringComparison.Ordinal));
            if (tree == null)
            {
                return Array.Empty<string>();
            }
            var model = compilation.GetSemanticModel(tree);
            var names = new List<string>();
            var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol symbol
                    || symbol.TypeKind != TypeKind.Class || symbol.IsAbstract || symbol.Arity != 0
                    || !seen.Add(symbol))
                {
                    continue;
                }
                if (ReachesEngineBase(symbol, engineBase))
                {
                    names.Add(StrategySemantics.FullName(symbol));
                }
            }
            return names.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    private static bool ReachesEngineBase(INamedTypeSymbol symbol, INamedTypeSymbol engineBase)
    {
        var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        for (var current = symbol.BaseType; current != null; current = current.BaseType)
        {
            if (current.TypeKind == TypeKind.Error)
            {
                return false;
            }
            if (SymbolEqualityComparer.Default.Equals(current, engineBase))
            {
                return true;
            }
            if (current.SpecialType == SpecialType.System_Object || !visited.Add(current))
            {
                return false;
            }
        }
        return false;
    }

    private static WorkspaceParameterScan ScanCore(
        IReadOnlyDictionary<string, byte[]> sources, string selectedPath,
        IReadOnlyList<MetadataReference> references, string configuration)
    {
        var compilation = StrategySemantics.Compile(sources, references, configuration);
        var find = StrategySemantics.FindStrategyClass(compilation, selectedPath);
        if (find.Reason != null)
        {
            return new WorkspaceParameterScan(null, Array.Empty<WorkspaceParameterInfo>(),
                Array.Empty<string>(), find.Reason);
        }
        var strategy = find.Strategy;
        if (strategy == null)
        {
            return new WorkspaceParameterScan(null, Array.Empty<WorkspaceParameterInfo>(),
                Array.Empty<string>(), StrategySemantics.NoStrategyReason);
        }
        var engineBase = StrategySemantics.EngineBase(compilation)!;

        // The strategy class plus its base classes declared in the compiled set, up to the
        // engine base (which lives in the referenced engine assembly, not in the sources).
        var chain = new List<INamedTypeSymbol> { strategy };
        for (var current = strategy.BaseType;
             current != null && !SymbolEqualityComparer.Default.Equals(current, engineBase);
             current = current.BaseType)
        {
            if (current.TypeKind == TypeKind.Error)
            {
                break; // cannot happen after a clean find; fail closed
            }
            if (!current.Locations.Any(location => location.IsInSource))
            {
                break; // a metadata base: everything above it is engine assembly too
            }
            chain.Add(current);
        }

        var rows = new List<WorkspaceParameterInfo>();
        foreach (var type in chain)
        {
            foreach (var syntaxReference in type.DeclaringSyntaxReferences)
            {
                if (syntaxReference.GetSyntax() is not ClassDeclarationSyntax declaration)
                {
                    continue;
                }
                var model = compilation.GetSemanticModel(declaration.SyntaxTree);
                foreach (var invocation in declaration.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (TryReadCall(model, invocation, chain, engineBase, out var row))
                    {
                        rows.Add(row);
                    }
                }
            }
        }

        // One row per exact name: exact duplicates collapse into a single not-editable row;
        // duplicates with a different type, default or bounds carry the reason the engine
        // refuses them with (WLStrategyBase.AddParameter throws InvalidOperationException).
        var grouped = rows.GroupBy(info => info.Name, StringComparer.Ordinal)
            .Select(group =>
            {
                var list = group.ToList();
                if (list.Count == 1)
                {
                    return list[0];
                }
                var first = list[0];
                var conflicting = list.Any(info =>
                    !string.Equals(info.Type, first.Type, StringComparison.Ordinal)
                    || !string.Equals(info.Default, first.Default, StringComparison.Ordinal)
                    || info.Min != first.Min || info.Max != first.Max || info.Step != first.Step);
                return first with
                {
                    Editable = false,
                    Reason = conflicting ? ConflictingDuplicateReason : DuplicateReason
                };
            })
            .ToList();

        // Names differing only by letter case are separate parameters in the engine: list both,
        // not editable, with a reason. They never block a run.
        var caseColliding = grouped.GroupBy(info => info.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(info => info.Name).Distinct(StringComparer.Ordinal).Count() > 1)
            .SelectMany(group => group)
            .ToHashSet();
        for (var i = 0; i < grouped.Count; i++)
        {
            if (grouped[i].Editable && caseColliding.Contains(grouped[i]))
            {
                grouped[i] = grouped[i] with { Editable = false, Reason = CaseCollisionReason };
            }
        }

        // The scorecard switch is reserved: Studio sends it with every workspace run, so a strategy
        // knob of this name is listed read-only and a request carrying it is refused at the gate.
        for (var i = 0; i < grouped.Count; i++)
        {
            if (string.Equals(grouped[i].Name, ReservedScoreCardParameterName, StringComparison.OrdinalIgnoreCase))
            {
                grouped[i] = grouped[i] with { Editable = false, Reason = ReservedScoreCardReason };
            }
        }

        grouped.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
        var partPaths = strategy.DeclaringSyntaxReferences
            .Select(reference => reference.SyntaxTree.FilePath)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        // The strategy's own capability declaration, read from the same semantic model: the
        // WLStudioCapabilities attribute on the strategy class or one of its in-set base classes
        // (the attribute is inherited, so the most derived declaration wins). The version check
        // against the contract the catalog expects happens at the endpoint, which owns that
        // constant; an unreadable declaration stays null here.
        var contractKnown = compilation.GetTypeByMetadataName(CapabilityAttributeMetadataName) != null;
        var (capabilityVersion, capabilityKeys, capabilityUnreadable) = ReadCapabilityDeclaration(chain);
        return new WorkspaceParameterScan(StrategySemantics.FullName(strategy), grouped, partPaths, null,
            capabilityVersion, capabilityKeys, contractKnown, capabilityUnreadable);
    }

    /// <summary>
    /// Reads the WLStudioCapabilities attribute declaration from the strategy class chain (most
    /// derived first). Returns (null, null, false) when no class in the chain declares it;
    /// (null, null, true) when a class declares it but the declaration cannot be decoded as the
    /// engine's (int, string[]) — present but unreadable, which the endpoint turns into
    /// `capabilities: null` instead of a not-declared mapping; never throws for bad source.
    /// </summary>
    private static (int? Version, IReadOnlyList<string>? Keys, bool Unreadable) ReadCapabilityDeclaration(
        List<INamedTypeSymbol> chain)
    {
        foreach (var type in chain)
        {
            foreach (var attribute in type.GetAttributes())
            {
                var attributeClass = attribute.AttributeClass;
                if (attributeClass == null
                    || !string.Equals(attributeClass.Name, "WLStudioCapabilitiesAttribute", StringComparison.Ordinal)
                    || attributeClass.ContainingNamespace == null
                    || !string.Equals(attributeClass.ContainingNamespace.ToDisplayString(),
                        "QuantConnect.Algorithm.WLStyle", StringComparison.Ordinal))
                {
                    continue;
                }
                // The attribute is present. It is readable only when its arguments decode as the
                // engine's (int version, params string[] keys); anything else — a wrong shape, an
                // argument the compiler could not bind, a decode failure — is unreadable, not absent.
                try
                {
                    var arguments = attribute.ConstructorArguments;
                    if (arguments.Length < 2
                        || arguments[0].Kind == TypedConstantKind.Error
                        || arguments[0].Value is not int version
                        || arguments[1].Kind != TypedConstantKind.Array)
                    {
                        return (null, null, true);
                    }
                    var keys = arguments[1].Values
                        .Select(value => value.Value as string)
                        .Where(value => value != null)
                        .Cast<string>()
                        .ToArray();
                    return (version, keys, false);
                }
                catch (Exception)
                {
                    return (null, null, true);
                }
            }
        }
        return (null, null, false);
    }

    /// <summary>
    /// Reads one invocation as an engine AddParameter call. True only when the call's symbol is
    /// the engine's AddParameter&lt;T&gt;, it is called on the current instance, and it sits in one
    /// of the chain classes (not in a nested type).
    /// </summary>
    private static bool TryReadCall(SemanticModel model, InvocationExpressionSyntax invocation,
        List<INamedTypeSymbol> chain, INamedTypeSymbol engineBase, out WorkspaceParameterInfo info)
    {
        info = null!;
        if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
            || !IsEngineAddParameter(method, engineBase)
            || !IsOnCurrentInstance(invocation))
        {
            return false;
        }
        // The call must belong to a chain class, not to a type nested inside it.
        var enclosingDeclaration = invocation.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        if (enclosingDeclaration == null
            || model.GetDeclaredSymbol(enclosingDeclaration) is not INamedTypeSymbol enclosing
            || !chain.Any(type => SymbolEqualityComparer.Default.Equals(type, enclosing)))
        {
            return false;
        }

        // Map the arguments onto the bound method's parameters (named arguments take their named
        // slot; positional arguments fill the remaining slots in declaration order).
        var parameters = method.Parameters;
        var supplied = new ExpressionSyntax?[parameters.Length];
        var positionalSlot = 0;
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            int slot;
            if (argument.NameColon is { } nameColon)
            {
                slot = -1;
                for (var i = 0; i < parameters.Length; i++)
                {
                    if (string.Equals(parameters[i].Name, nameColon.Name.Identifier.ValueText, StringComparison.Ordinal))
                    {
                        slot = i;
                        break;
                    }
                }
                if (slot < 0)
                {
                    return false; // cannot happen for a bound call
                }
            }
            else
            {
                slot = positionalSlot++;
            }
            if (slot >= supplied.Length || supplied[slot] != null)
            {
                return false; // cannot happen for a bound call
            }
            supplied[slot] = argument.Expression;
        }
        if (supplied.Any(expression => expression == null))
        {
            return false; // a bound call supplies every required parameter
        }

        // The name must be a constant string; otherwise the call cannot be listed at all.
        var nameConstant = model.GetConstantValue(supplied[0]!);
        if (!nameConstant.HasValue || nameConstant.Value is not string name || name.Length == 0)
        {
            return false;
        }

        // The type is the bound T, however it was spelled.
        var typeArgument = method.TypeArguments[0];
        var supported = typeArgument.SpecialType is SpecialType.System_Int32
            or SpecialType.System_Double or SpecialType.System_Decimal;
        var typeText = typeArgument.SpecialType switch
        {
            SpecialType.System_Int32 => "int",
            SpecialType.System_Double => "double",
            SpecialType.System_Decimal => "decimal",
            _ => "?"
        };

        var setInCode = !AlwaysRunsDuringInitialize(model, invocation, chain);
        if (!supported)
        {
            info = new WorkspaceParameterInfo(name, typeText, "?", null, null, null, false,
                setInCode ? SetInCodeReason : UnsupportedTypeReason);
            return true;
        }

        // The values are the compiler's constant values converted to T.
        var constants = new object?[4];
        var allConstant = true;
        for (var i = 0; i < 4; i++)
        {
            var constant = model.GetConstantValue(supplied[i + 1]!);
            if (!constant.HasValue)
            {
                allConstant = false;
                break;
            }
            constants[i] = constant.Value;
        }
        if (!allConstant)
        {
            info = new WorkspaceParameterInfo(name, typeText, "?", null, null, null, false, SetInCodeReason);
            return true;
        }

        object?[] converted;
        try
        {
            converted = constants.Select(constant => ConvertTo(constant!, typeArgument.SpecialType)).ToArray();
        }
        catch (Exception exception) when (exception is InvalidCastException or FormatException or OverflowException)
        {
            // Defensive: a bound call with constant arguments always converts; never guess.
            info = new WorkspaceParameterInfo(name, typeText, "?", null, null, null, false,
                setInCode ? SetInCodeReason : MixedTypesReason);
            return true;
        }

        var defaultText = Render(converted[0]!, typeArgument.SpecialType);
        var defaultBound = TryBound(converted[0]!, typeArgument.SpecialType);
        var min = TryBound(converted[1]!, typeArgument.SpecialType);
        var max = TryBound(converted[2]!, typeArgument.SpecialType);
        var step = TryBound(converted[3]!, typeArgument.SpecialType);
        if (defaultBound == null || min == null || max == null || step == null)
        {
            info = new WorkspaceParameterInfo(name, typeText, defaultText, null, null, null, false,
                setInCode ? SetInCodeReason : BoundRangeReason);
            return true;
        }

        // Rows the engine would reject are not editable, with the reason — in the engine's own
        // check order (WLStrategyBase.AddParameter): minimum above maximum, default outside its
        // range, step not above zero. This does not block a run in Studio.
        var defaultValue = defaultBound.Value;
        var minValue = min.Value;
        var maxValue = max.Value;
        var stepValue = step.Value;
        string? engineReason = null;
        if (minValue > maxValue)
        {
            engineReason = MinAboveMaxReason;
        }
        else if (defaultValue < minValue || defaultValue > maxValue)
        {
            engineReason = DefaultOutsideRangeReason;
        }
        else if (stepValue <= 0)
        {
            engineReason = StepNotPositiveReason;
        }

        info = new WorkspaceParameterInfo(name, typeText, defaultText, min, max, step,
            !setInCode && engineReason == null, setInCode ? SetInCodeReason : engineReason);
        return true;
    }

    private static bool IsEngineAddParameter(IMethodSymbol method, INamedTypeSymbol engineBase) =>
        method.Name == "AddParameter"
        && method.MethodKind == MethodKind.Ordinary
        && method.IsGenericMethod
        && method.TypeArguments.Length == 1
        && method.Parameters.Length == 5
        && SymbolEqualityComparer.Default.Equals(method.ContainingType, engineBase);

    /// <summary>True when the call is on the current instance: bare, <c>this.</c>, <c>base.</c>
    /// or <c>this?.</c> — a call on another object is not the strategy's own registration.</summary>
    private static bool IsOnCurrentInstance(InvocationExpressionSyntax invocation)
    {
        switch (invocation.Expression)
        {
            case IdentifierNameSyntax:
            case GenericNameSyntax:
                return true;
            case MemberAccessExpressionSyntax member:
                return member.Expression is ThisExpressionSyntax or BaseExpressionSyntax;
            case MemberBindingExpressionSyntax:
                return invocation.Parent is ConditionalAccessExpressionSyntax conditional
                    && conditional.Expression is ThisExpressionSyntax;
            default:
                return false;
        }
    }

    private static object ConvertTo(object value, SpecialType type) => type switch
    {
        SpecialType.System_Int32 => Convert.ToInt32(value, CultureInfo.InvariantCulture),
        SpecialType.System_Double => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        SpecialType.System_Decimal => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
        _ => value
    };

    private static string Render(object value, SpecialType type) => type switch
    {
        SpecialType.System_Int32 => ((int)value).ToString(CultureInfo.InvariantCulture),
        SpecialType.System_Double => ((double)value).ToString("R", CultureInfo.InvariantCulture),
        SpecialType.System_Decimal => ((decimal)value).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "?"
    };

    /// <summary>Min/max/step as the decimal the engine compares against; null when unrepresentable.</summary>
    private static decimal? TryBound(object value, SpecialType type)
    {
        switch (type)
        {
            case SpecialType.System_Int32:
                return (int)value;
            case SpecialType.System_Decimal:
                return (decimal)value;
            case SpecialType.System_Double:
                var real = (double)value;
                // Mirror BacktestValidation.TryParseEngineValue: finite and within decimal reach.
                if (!double.IsFinite(real) || Math.Abs(real) > 7.9e27)
                {
                    return null;
                }
                try
                {
                    return (decimal)real;
                }
                catch (OverflowException)
                {
                    return null;
                }
            default:
                return null;
        }
    }

    /// <summary>
    /// True when the call always runs during Initialize: it sits directly in the body of an
    /// Initialize override declared in one of the chain classes, at a position that always runs
    /// (see <see cref="AlwaysRunsInMethod"/>), AND every Initialize override below it in the chain
    /// calls <c>base.Initialize(...)</c> at a position that always runs — only the most derived
    /// Initialize runs, so a base class's calls register only when every override below passes
    /// through. Otherwise the call is listed "set in code".
    /// </summary>
    private static bool AlwaysRunsDuringInitialize(SemanticModel model,
        InvocationExpressionSyntax invocation, List<INamedTypeSymbol> chain)
    {
        var methodDeclaration = invocation.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        if (methodDeclaration == null)
        {
            return false; // constructors, field initializers, destructors, operators
        }
        if (model.GetDeclaredSymbol(methodDeclaration) is not IMethodSymbol methodSymbol
            || methodSymbol.Name != "Initialize" || !methodSymbol.IsOverride
            || methodSymbol.ContainingType == null
            || !chain.Any(type => SymbolEqualityComparer.Default.Equals(type, methodSymbol.ContainingType)))
        {
            return false; // helper methods and other members are "set in code"
        }
        if (!AlwaysRunsInMethod(model, invocation, methodDeclaration))
        {
            return false;
        }

        // Only the most derived Initialize runs: a call in a base class Initialize runs only when
        // every override below it calls base.Initialize(...) at a position that always runs.
        var containingIndex = chain.FindIndex(type =>
            SymbolEqualityComparer.Default.Equals(type, methodSymbol.ContainingType));
        for (var below = 0; below < containingIndex; below++)
        {
            foreach (var syntaxReference in chain[below].DeclaringSyntaxReferences)
            {
                if (syntaxReference.GetSyntax() is not TypeDeclarationSyntax typeDeclaration)
                {
                    continue;
                }
                foreach (var overrideDeclaration in typeDeclaration.DescendantNodes()
                             .OfType<MethodDeclarationSyntax>())
                {
                    var overrideModel = model.Compilation.GetSemanticModel(overrideDeclaration.SyntaxTree);
                    if (overrideModel.GetDeclaredSymbol(overrideDeclaration) is not IMethodSymbol overrideSymbol
                        || overrideSymbol.Name != "Initialize" || !overrideSymbol.IsOverride
                        || !SymbolEqualityComparer.Default.Equals(overrideSymbol.ContainingType, chain[below]))
                    {
                        continue; // no Initialize override of this class: dispatch passes through
                    }
                    if (!CallsBaseInitializeAlways(overrideModel, overrideDeclaration, overrideSymbol))
                    {
                        return false;
                    }
                }
            }
        }
        return true;
    }

    /// <summary>
    /// True when the override calls <c>base.Initialize(...)</c> — binding to the very method the
    /// override overrides — at a position that always runs by the same rule as for parameter
    /// calls.
    /// </summary>
    private static bool CallsBaseInitializeAlways(SemanticModel model,
        MethodDeclarationSyntax methodDeclaration, IMethodSymbol overrideSymbol)
    {
        foreach (var invocation in methodDeclaration.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax member
                || member.Expression is not BaseExpressionSyntax
                || member.Name.Identifier.ValueText != "Initialize")
            {
                continue;
            }
            if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol called
                || !SymbolEqualityComparer.Default.Equals(called, overrideSymbol.OverriddenMethod))
            {
                continue; // another overload: dispatch of the overridden slot does not pass through it
            }
            if (AlwaysRunsInMethod(model, invocation, methodDeclaration))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when the invocation sits at a position that always runs within
    /// <paramref name="methodDeclaration"/>: not inside a condition, loop, lambda, local function,
    /// catch, query, a short-circuit right side (&amp;&amp;, ||, ??, ??=, ?:, ?.), and not after a
    /// statement that can return early.
    /// </summary>
    private static bool AlwaysRunsInMethod(SemanticModel model,
        InvocationExpressionSyntax invocation, MethodDeclarationSyntax methodDeclaration)
    {
        foreach (var ancestor in invocation.Ancestors())
        {
            if (ReferenceEquals(ancestor, methodDeclaration))
            {
                break;
            }
            switch (ancestor)
            {
                case IfStatementSyntax:
                case SwitchStatementSyntax:
                case ForStatementSyntax:
                case CommonForEachStatementSyntax:
                case WhileStatementSyntax:
                case DoStatementSyntax:
                case AnonymousFunctionExpressionSyntax:
                case LocalFunctionStatementSyntax:
                case CatchClauseSyntax:
                case ConditionalExpressionSyntax:
                case SwitchExpressionSyntax:
                case QueryExpressionSyntax:
                case WhenClauseSyntax:
                case ConditionalAccessExpressionSyntax:
                    return false;
                case BinaryExpressionSyntax binary
                    when binary.IsKind(SyntaxKind.LogicalAndExpression)
                         || binary.IsKind(SyntaxKind.LogicalOrExpression)
                         || binary.IsKind(SyntaxKind.CoalesceExpression):
                    if (binary.Right.Span.Contains(invocation.Span))
                    {
                        return false;
                    }
                    break;
                case AssignmentExpressionSyntax assignment
                    when assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression):
                    if (assignment.Right.Span.Contains(invocation.Span))
                    {
                        return false;
                    }
                    break;
            }
        }

        // After a statement that can return early, the call does not always run.
        SyntaxNode node = invocation;
        foreach (var ancestor in invocation.Ancestors())
        {
            if (ReferenceEquals(ancestor, methodDeclaration))
            {
                break;
            }
            if (ancestor is BlockSyntax block && node is StatementSyntax statement)
            {
                var index = block.Statements.IndexOf(statement);
                for (var i = 0; i < index; i++)
                {
                    if (CanReturnEarly(block.Statements[i]))
                    {
                        return false;
                    }
                }
            }
            node = ancestor;
        }
        return true;
    }

    /// <summary>True when the statement may leave the enclosing method before completing normally
    /// (return, throw statement or throw expression, yield break, goto) — not counting returns
    /// inside lambdas or local functions, which do not exit the outer method.</summary>
    private static bool CanReturnEarly(SyntaxNode node)
    {
        switch (node)
        {
            case ReturnStatementSyntax:
            case ThrowStatementSyntax:
            case ThrowExpressionSyntax:
            case GotoStatementSyntax:
                return true;
            case YieldStatementSyntax yieldStatement
                when yieldStatement.IsKind(SyntaxKind.YieldBreakStatement):
                return true;
            case AnonymousFunctionExpressionSyntax:
            case LocalFunctionStatementSyntax:
                return false;
        }
        foreach (var child in node.ChildNodes())
        {
            if (CanReturnEarly(child))
            {
                return true;
            }
        }
        return false;
    }
}
