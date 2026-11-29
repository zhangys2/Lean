using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

public sealed record ParameterDescriptor(
    string Name, string Type, string DefaultValue, decimal? Min, decimal? Max, decimal? Step,
    string Availability, string? Reason);

public sealed record StrategyDescriptor(
    string TypeName,
    string DisplayName,
    IReadOnlyList<ParameterDescriptor> Parameters,
    bool ParametersApplicable,
    IReadOnlyList<SettingCapability> Capabilities,
    string MetadataAvailability,
    string? MetadataReason);

/// <summary>
/// Read-only catalog of WLStyle strategies in the configured build. Type names come from assembly
/// metadata (no assembly is loaded). Ranges/defaults come only from a build-bound P4 export sidecar;
/// when it is absent or invalid, Lean's own declared defaults are left untouched.
/// </summary>
public sealed class StrategyCatalog
{
    public const string BaseTypeName = "QuantConnect.Algorithm.WLStyle.WLStrategyBase";
    public const string MetadataAvailable = "available";
    public const string MetadataUnavailable = "metadata unavailable";

    // Declared AddParameter defaults in the public Phase 4 example strategies. These are values,
    // not ranges; a range is shown only when a valid, build-bound P4 export is present.
    private static readonly Dictionary<string, (string Name, string Default)[]> DeclaredDefaults =
        new(StringComparer.Ordinal)
        {
            ["QuantConnect.Algorithm.CSharp.WLStyle.WLParityDemo"] = new[]
            {
                ("riskPct", "2"), ("stopPct", "5"), ("lookback", "20")
            },
            ["QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle"] = new[]
            {
                ("Fast", "10"), ("Slow", "30")
            },
            ["QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ParameterExportRegressionAlgorithm"] = new[]
            {
                ("period", "2"), ("threshold", "0.2"), ("fixed", "0.25")
            }
        };

    // Values fixed inside the strategy sources. Null means "fixed, but the value is not published
    // by this catalog"; such a key rejects every non-default request until P5-G lands.
    private static readonly Dictionary<string, Dictionary<string, string>> FixedSettings =
        new(StringComparer.Ordinal)
        {
            ["QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ScoreCardRegressionAlgorithm"] = Fixed(
                "spy", "Minute", "2013-10-07", "2013-10-07", "100000", "1", "Quantity", "0", "0"),
            ["QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4SizingRegressionAlgorithm"] = Fixed(
                "spy", "Minute", "2013-10-07", "2013-10-11", "100000", "1", "Quantity", "0", "0"),
            ["QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle"] = Fixed(
                "spy", "Minute", "2013-10-07", "2013-10-11", "100000", "1", "Quantity", "0", "0"),
            ["QuantConnect.Algorithm.CSharp.WLStyle.WLParityDemo"] = Fixed(
                "iwm,qqq,spy", "Daily", "2010-01-01", "2020-12-31", "100000", "1", "Quantity", "0", "0")
        };

    private readonly RootedPathResolver _resolver;
    private readonly string _algorithmAssembly;
    private readonly string _metadataFileName;
    private readonly Lazy<IReadOnlyList<StrategyDescriptor>> _strategies;

    public StrategyCatalog(StudioRootPaths roots, RootedPathResolver resolver, BacktestRunOptions options)
    {
        ArgumentNullException.ThrowIfNull(roots);
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        ArgumentNullException.ThrowIfNull(options);
        _algorithmAssembly = resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, options.AlgorithmAssembly);
        _metadataFileName = options.MetadataFileName;
        _strategies = new Lazy<IReadOnlyList<StrategyDescriptor>>(Load, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public IReadOnlyList<StrategyDescriptor> List() => _strategies.Value;

    public StrategyDescriptor Find(string typeName) => string.IsNullOrWhiteSpace(typeName)
        ? null
        : List().FirstOrDefault(strategy => string.Equals(strategy.TypeName, typeName, StringComparison.Ordinal));

    /// <summary>Exact launched assembly hash, used to bind discovery metadata and manifest identity.</summary>
    public string BuildDigest(string path)
    {
        if (!File.Exists(path))
        {
            return "unavailable";
        }
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    public static IReadOnlyList<string> ReadStrategyTypeNames(string assemblyPath)
    {
        if (!File.Exists(assemblyPath))
        {
            return Array.Empty<string>();
        }
        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        if (!peReader.HasMetadata)
        {
            return Array.Empty<string>();
        }
        var reader = peReader.GetMetadataReader();
        var baseNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var publicTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handle in reader.TypeDefinitions)
        {
            var definition = reader.GetTypeDefinition(handle);
            var fullName = FullName(reader, definition);
            if (fullName.Length == 0 || fullName.Contains('+', StringComparison.Ordinal))
            {
                continue;
            }
            var visibility = definition.Attributes & TypeAttributes.VisibilityMask;
            if (visibility == TypeAttributes.Public && (definition.Attributes & TypeAttributes.Abstract) == 0)
            {
                publicTypes.Add(fullName);
            }
            var baseName = DescribeBase(reader, definition.BaseType);
            if (baseName.Length != 0)
            {
                baseNames[fullName] = baseName;
            }
        }

        var matches = new List<string>();
        foreach (var typeName in publicTypes)
        {
            var current = typeName;
            for (var depth = 0; depth < 12 && current.Length != 0; depth++)
            {
                if (string.Equals(current, BaseTypeName, StringComparison.Ordinal))
                {
                    matches.Add(typeName);
                    break;
                }
                if (!baseNames.TryGetValue(current, out var next)) break;
                current = next;
            }
        }
        // Launcher resolves by short name: exclude types whose short name is ambiguous.
        var ambiguous = matches.GroupBy(name => name.Split('.').Last(), StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        return matches.Where(name => !ambiguous.Contains(name.Split('.').Last()))
            .OrderBy(name => name, StringComparer.Ordinal).ToArray();
    }

    private IReadOnlyList<StrategyDescriptor> Load()
    {
        var digest = BuildDigest(_algorithmAssembly);
        var result = new List<StrategyDescriptor>();
        foreach (var typeName in ReadStrategyTypeNames(_algorithmAssembly))
        {
            var (parameters, applicable, availability, reason) = ReadParameters(typeName, digest);
            var shortName = typeName[(typeName.LastIndexOf('.') + 1)..];
            FixedSettings.TryGetValue(typeName, out var fixedValues);
            var capabilities = SettingKeys.All.Select(key => new SettingCapability(
                key, false,
                fixedValues?.TryGetValue(key, out var value) == true ? value : null,
                "fixed by strategy")).ToArray();
            result.Add(new StrategyDescriptor(
                typeName, shortName, parameters, applicable, capabilities, availability, reason));
        }
        return result;
    }

    private (IReadOnlyList<ParameterDescriptor>, bool, string, string?) ReadParameters(string typeName, string buildDigest)
    {
        var declared = DeclaredDefaults.TryGetValue(typeName, out var values)
            ? values
            : Array.Empty<(string Name, string Default)>();
        string metadataPath;
        try
        {
            metadataPath = _resolver.Resolve(StudioRootPaths.NameOfStrategyWorkspace,
                $"{typeName}.{_metadataFileName}");
        }
        catch (UnauthorizedAccessException)
        {
            return (FromDeclared(declared), false, MetadataUnavailable, "Metadata path rejected by root resolver.");
        }
        if (!File.Exists(metadataPath))
        {
            return (FromDeclared(declared), false, MetadataUnavailable, "P4 parameter export metadata not present.");
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(metadataPath));
            var ranges = ReadValidRanges(document.RootElement, typeName, buildDigest);
            if (ranges.Count == 0)
            {
                return (FromDeclared(declared), false, MetadataUnavailable,
                    "P4 parameter export metadata is invalid or not bound to this build.");
            }
            var descriptors = ranges.Select(range =>
            {
                var declaration = declared.FirstOrDefault(value =>
                    string.Equals(value.Name, range.Name, StringComparison.Ordinal));
                return new ParameterDescriptor(range.Name, range.Type,
                    declaration.Default ?? range.Default, range.Min, range.Max, range.Step,
                    MetadataAvailable, null);
            }).ToArray();
            var missing = declared.Where(value => !ranges.Any(range =>
                    string.Equals(range.Name, value.Name, StringComparison.Ordinal)))
                .Select(value => new ParameterDescriptor(
                    value.Name, InferType(value.Default), value.Default, null, null, null,
                    MetadataUnavailable, "No verified export for this declaration."));
            return (descriptors.Concat(missing).ToArray(), true, MetadataAvailable, null);
        }
        catch (JsonException)
        {
            return (FromDeclared(declared), false, MetadataUnavailable, "P4 parameter export metadata is malformed.");
        }
    }

    private static IReadOnlyList<(string Name, string Type, string Default, decimal Min, decimal Max, decimal Step)>
        ReadValidRanges(JsonElement root, string typeName, string buildDigest)
    {
        if (root.ValueKind != JsonValueKind.Object) return Array.Empty<(string, string, string, decimal, decimal, decimal)>();
        JsonElement parameters = default;
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, "parameters", StringComparison.Ordinal)) parameters = property.Value;
            if (string.Equals(property.Name, "strategy", StringComparison.Ordinal)
                && (property.Value.ValueKind != JsonValueKind.String
                    || !string.Equals(property.Value.GetString(), typeName, StringComparison.Ordinal)))
            {
                return Array.Empty<(string, string, string, decimal, decimal, decimal)>();
            }
            if (string.Equals(property.Name, "buildHash", StringComparison.Ordinal)
                && (property.Value.ValueKind != JsonValueKind.String
                    || !string.Equals(property.Value.GetString(), buildDigest, StringComparison.Ordinal)))
            {
                return Array.Empty<(string, string, string, decimal, decimal, decimal)>();
            }
        }
        if (parameters.ValueKind != JsonValueKind.Array) return Array.Empty<(string, string, string, decimal, decimal, decimal)>();
        var result = new List<(string, string, string, decimal, decimal, decimal)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in parameters.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !TryString(item, "name", out var name)
                || !TryString(item, "type", out var type)
                || type is not ("int" or "double" or "decimal")
                || !TryDecimal(item, "min", out var min)
                || !TryDecimal(item, "max", out var max)
                || !TryDecimal(item, "step", out var step)
                || step <= 0m || min > max || !seen.Add(name))
            {
                return Array.Empty<(string, string, string, decimal, decimal, decimal)>();
            }
            var defaultText = TryDecimal(item, "default", out var fallback) ? fallback.ToString(CultureInfo.InvariantCulture)
                : min.ToString(CultureInfo.InvariantCulture);
            result.Add((name, type, defaultText, min, max, step));
        }
        return result;
    }

    private static string InferType(string text) => text.Contains('.', StringComparison.Ordinal) ? "double" : "int";

    private static bool TryString(JsonElement parent, string name, out string value)
    {
        value = string.Empty;
        foreach (var property in parent.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.Ordinal)) continue;
            if (property.Value.ValueKind == JsonValueKind.String) value = property.Value.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(value);
        }
        return false;
    }

    private static bool TryDecimal(JsonElement parent, string name, out decimal value)
    {
        value = default;
        foreach (var property in parent.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.Ordinal)) continue;
            if (property.Value.ValueKind == JsonValueKind.Number) return property.Value.TryGetDecimal(out value);
            if (property.Value.ValueKind == JsonValueKind.String)
                return decimal.TryParse(property.Value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            return false;
        }
        return false;
    }

    private static ParameterDescriptor[] FromDeclared((string Name, string Default)[] declared) =>
        declared.Select(value => new ParameterDescriptor(
            value.Name, InferType(value.Default), value.Default, null, null, null,
            MetadataUnavailable, "P4 parameter export metadata is invalid or absent.")).ToArray();

    private static Dictionary<string, string> Fixed(string symbols, string resolution, string start,
        string end, string cash, string margin, string sizer, string commission, string slippage) =>
        new(StringComparer.Ordinal)
        {
            [SettingKeys.Symbols] = symbols,
            [SettingKeys.Resolution] = resolution,
            [SettingKeys.Start] = start,
            [SettingKeys.End] = end,
            [SettingKeys.Cash] = cash,
            [SettingKeys.Margin] = margin,
            [SettingKeys.Sizer] = sizer,
            [SettingKeys.Commission] = commission,
            [SettingKeys.Slippage] = slippage
        };

    private static string FullName(MetadataReader reader, TypeDefinition definition)
    {
        var name = reader.GetString(definition.Name);
        var declaring = definition.GetDeclaringType();
        if (!declaring.IsNil)
        {
            var parent = FullName(reader, reader.GetTypeDefinition(declaring));
            return parent.Length == 0 ? name : parent + "+" + name;
        }
        var ns = reader.GetString(definition.Namespace);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }

    private static string DescribeBase(MetadataReader reader, EntityHandle handle)
    {
        if (handle.IsNil) return string.Empty;
        if (handle.Kind == HandleKind.TypeReference)
        {
            var reference = reader.GetTypeReference((TypeReferenceHandle)handle);
            var ns = reader.GetString(reference.Namespace);
            var name = reader.GetString(reference.Name);
            return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
        }
        if (handle.Kind == HandleKind.TypeDefinition)
            return FullName(reader, reader.GetTypeDefinition((TypeDefinitionHandle)handle));
        return string.Empty;
    }
}
