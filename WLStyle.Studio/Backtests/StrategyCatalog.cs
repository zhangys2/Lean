using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

public sealed record ParameterDescriptor(
    string Name,
    string DefaultValue,
    decimal? Min,
    decimal? Max,
    decimal? Step,
    string Availability,
    string? Reason);

public sealed record StrategyDescriptor(
    string TypeName,
    string DisplayName,
    IReadOnlyList<ParameterDescriptor> Parameters,
    string MetadataAvailability,
    string? MetadataReason);

/// <summary>
/// Read-only catalog of WLStyle strategies in the configured Lean build. Type names are read from
/// assembly metadata with <see cref="PEReader"/>; no strategy assembly is loaded or executed in
/// the web process. Ranges come only from a valid P4 parameter-export fragment in the strategy
/// workspace; otherwise the declared default is shown and the metadata is labelled unavailable.
/// </summary>
public sealed class StrategyCatalog
{
    public const string BaseTypeName = "QuantConnect.Algorithm.WLStyle.WLStrategyBase";
    public const string MetadataAvailable = "available";
    public const string MetadataUnavailable = "metadata unavailable";

    // Declared AddParameter defaults in the public Phase 4 example strategies. These are values,
    // not ranges: a range is shown only when the P4 export metadata is valid.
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
        : List().FirstOrDefault(strategy =>
            string.Equals(strategy.TypeName, typeName, StringComparison.Ordinal));

    /// <summary>Pure metadata scan, also used by tests with a generated fixture assembly path.</summary>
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
            if (fullName.Length == 0)
            {
                continue;
            }
            var visibility = definition.Attributes & TypeAttributes.VisibilityMask;
            if (visibility is TypeAttributes.Public or TypeAttributes.NestedPublic
                && (definition.Attributes & TypeAttributes.Abstract) == 0)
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
                if (!baseNames.TryGetValue(current, out var next))
                {
                    break;
                }
                current = next;
            }
        }
        return matches.OrderBy(name => name, StringComparer.Ordinal).ToArray();
    }

    private IReadOnlyList<StrategyDescriptor> Load()
    {
        var result = new List<StrategyDescriptor>();
        foreach (var typeName in ReadStrategyTypeNames(_algorithmAssembly))
        {
            var (parameters, availability, reason) = ReadParameters(typeName);
            var shortName = typeName[(typeName.LastIndexOf('.') + 1)..];
            result.Add(new StrategyDescriptor(typeName, shortName, parameters, availability, reason));
        }
        return result;
    }

    private (IReadOnlyList<ParameterDescriptor>, string, string?) ReadParameters(string typeName)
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
            return (FromDeclared(declared), MetadataUnavailable, "Metadata path rejected by root resolver.");
        }
        if (!File.Exists(metadataPath))
        {
            return (FromDeclared(declared), MetadataUnavailable, "P4 parameter export metadata not present.");
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(metadataPath));
            var ranges = ReadValidRanges(document.RootElement);
            if (ranges.Count == 0)
            {
                return (FromDeclared(declared), MetadataUnavailable, "P4 parameter export metadata is invalid.");
            }
            var descriptors = ranges.Select(range =>
            {
                var defaultValue = declared.FirstOrDefault(value =>
                        string.Equals(value.Name, range.Name, StringComparison.OrdinalIgnoreCase)).Default
                    ?? range.Min.ToString(CultureInfo.InvariantCulture);
                return new ParameterDescriptor(
                    range.Name, defaultValue, range.Min, range.Max, range.Step,
                    MetadataAvailable, null);
            }).ToArray();
            // Keep declared parameters that have no exported range visible as unavailable, never silently dropped.
            var missing = declared.Where(value => !ranges.Any(range =>
                    string.Equals(range.Name, value.Name, StringComparison.OrdinalIgnoreCase)))
                .Select(value => new ParameterDescriptor(
                    value.Name, value.Default, null, null, null,
                    MetadataUnavailable, "No exported range for this declared parameter."));
            return (descriptors.Concat(missing).ToArray(), MetadataAvailable, null);
        }
        catch (JsonException)
        {
            return (FromDeclared(declared), MetadataUnavailable, "P4 parameter export metadata is malformed.");
        }
    }

    private static IReadOnlyList<(string Name, decimal Min, decimal Max, decimal Step)> ReadValidRanges(
        JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return Array.Empty<(string, decimal, decimal, decimal)>();
        }
        JsonElement parameters = default;
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, "parameters", StringComparison.OrdinalIgnoreCase))
            {
                parameters = property.Value;
            }
        }
        if (parameters.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<(string, decimal, decimal, decimal)>();
        }

        var result = new List<(string, decimal, decimal, decimal)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in parameters.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !TryString(item, "name", out var name)
                || !TryDecimal(item, "min", out var min)
                || !TryDecimal(item, "max", out var max)
                || !TryDecimal(item, "step", out var step)
                || step <= 0m || min > max || !seen.Add(name))
            {
                return Array.Empty<(string, decimal, decimal, decimal)>();
            }
            result.Add((name, min, max, step));
        }
        return result;
    }

    private static bool TryString(JsonElement parent, string name, out string value)
    {
        value = string.Empty;
        foreach (var property in parent.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                value = property.Value.GetString() ?? string.Empty;
            }
            return !string.IsNullOrWhiteSpace(value);
        }
        return false;
    }

    private static bool TryDecimal(JsonElement parent, string name, out decimal value)
    {
        value = default;
        foreach (var property in parent.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (property.Value.ValueKind == JsonValueKind.Number)
            {
                return property.Value.TryGetDecimal(out value);
            }
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                return decimal.TryParse(property.Value.GetString(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value);
            }
            return false;
        }
        return false;
    }

    private static ParameterDescriptor[] FromDeclared((string Name, string Default)[] declared) =>
        declared.Select(value => new ParameterDescriptor(
            value.Name, value.Default, null, null, null,
            MetadataUnavailable, "P4 parameter export metadata is invalid or absent.")).ToArray();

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
        if (handle.IsNil)
        {
            return string.Empty;
        }
        if (handle.Kind == HandleKind.TypeReference)
        {
            var reference = reader.GetTypeReference((TypeReferenceHandle)handle);
            var ns = reader.GetString(reference.Namespace);
            var name = reader.GetString(reference.Name);
            return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
        }
        if (handle.Kind == HandleKind.TypeDefinition)
        {
            return FullName(reader, reader.GetTypeDefinition((TypeDefinitionHandle)handle));
        }
        return string.Empty;
    }
}
