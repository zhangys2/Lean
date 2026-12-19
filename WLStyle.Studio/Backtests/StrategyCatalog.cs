using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// One declared parameter. <see cref="Applicable"/> is true only when this exact declaration is
/// bound to this strategy and build by a valid P4 export; otherwise the strategy's own declared
/// default is shown and no override is accepted.
/// </summary>
public sealed record ParameterDescriptor(
    string Name, string Type, string? DefaultValue, decimal? Min, decimal? Max, decimal? Step,
    string Availability, string? Reason, bool Applicable);

public sealed record StrategyDescriptor(
    string TypeName,
    string DisplayName,
    IReadOnlyList<ParameterDescriptor> Parameters,
    bool ParametersApplicable,
    IReadOnlyList<SettingCapability> Capabilities,
    string MetadataAvailability,
    string? MetadataReason,
    bool Runnable,
    string? RunnableReason,
    string BuildDigest,
    int ContractVersion,
    decimal? StandaloneMarginFactor,
    string EngineDigest,
    bool ParametersFromSourceScan = false);

/// <summary>
/// Read-only catalog of WLStyle strategies in the configured build. Type names come from assembly
/// metadata (no assembly is loaded and no IL is decoded). The catalog is keyed by the build's bytes:
/// discovery, metadata binding and the digest all come from one read of the file, and a changed build
/// is re-read. Ranges come only from a P4 export sidecar that names this strategy and this build's
/// digest. Capabilities: the six base keys are applicable when the engine satisfies the P5-G
/// contract and the type's metadata base-type chain reaches WLStrategyBase (fail closed, no
/// Assembly.Load); opt-in keys still require a build-bound declaration. Unverifiable stays unknown.
/// </summary>
public sealed class StrategyCatalog
{
    public const string BaseTypeName = "QuantConnect.Algorithm.WLStyle.WLStrategyBase";
    public const string MetadataAvailable = "available";
    public const string MetadataUnavailable = "metadata unavailable";
    public const string UnknownType = "unknown";
    public const string FixedByStrategy = "fixed by strategy";
    public const string FixedValueUnpublished = "fixed by strategy; value not published by the catalog";
    public const string StrategyDefaultUnpublished = "strategy default (not published)";
    public const string UnknownCapability = "unknown; not declared by a build-bound contract";
    public const string PreP5GReason = "the configured engine build predates the P5-G adapter contract";

    /// <summary>Contract version the engine build must satisfy for the base keys to be advertised.</summary>
    public const int P5GContractVersion = 1;
    public const long MaxMetadataBytes = 1_048_576;
    public const int MaxMetadataParameters = 64;

    // Declared AddParameter name/type/default in the public Phase 4 example strategies. Types match
    // the strategy's AddParameter type argument; a range is shown only when a valid, build-bound
    // P4 export names the same type. Mismatched or missing types leave the declaration unavailable.
    private static readonly Dictionary<string, (string Name, string Type, string Default)[]> DeclaredDefaults =
        new(StringComparer.Ordinal)
        {
            ["QuantConnect.Algorithm.CSharp.WLStyle.WLParityDemo"] = new[]
            {
                ("riskPct", "decimal", "2"), ("stopPct", "decimal", "5"), ("lookback", "decimal", "20")
            },
            ["QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle"] = new[]
            {
                ("Fast", "int", "10"), ("Slow", "int", "30")
            },
            ["QuantConnect.Algorithm.CSharp.WLStyle.StudioSmaCrossWLStyle"] = new[]
            {
                ("Fast", "int", "10"), ("Slow", "int", "30")
            },
            ["QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ParameterExportRegressionAlgorithm"] = new[]
            {
                ("period", "decimal", "2"), ("threshold", "decimal", "0.2"), ("fixed", "decimal", "0.25")
            }
        };

    // Published defaults for strategies whose sources pin the values. A strategy without an entry
    // stays runnable: base keys are applicable with no published FixedValue, and blank fields omit
    // overrides so the engine's own defaults apply.
    private static readonly Dictionary<string, Dictionary<string, string>> FixedSettings =
        new(StringComparer.Ordinal)
        {
            ["QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ScoreCardRegressionAlgorithm"] = Fixed(
                "spy", "Minute", "2013-10-07", "2013-10-07", "100000", "1", "Quantity", "0", "0"),
            ["QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4SizingRegressionAlgorithm"] = Fixed(
                "spy", "Minute", "2013-10-07", "2013-10-11", "100000", "1", "Quantity", "0", "0"),
            ["QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle"] = Fixed(
                "spy", "Minute", "2013-10-07", "2013-10-11", "100000", "1", "Quantity", "0", "0"),
            ["QuantConnect.Algorithm.CSharp.WLStyle.StudioSmaCrossWLStyle"] = Fixed(
                "spy", "Minute", "2013-10-07", "2013-10-11", "100000", "1", "Quantity", "0", "0"),
            ["QuantConnect.Algorithm.CSharp.WLStyle.WLParityDemo"] = Fixed(
                "iwm,qqq,spy", "Daily", "2010-01-01", "2020-12-31", "100000", "1", "Quantity", "0", "0")
        };

    // Strategies admitted with a standalone margin factor: the requested margin must equal it.
    private static readonly Dictionary<string, decimal> StandaloneMargins =
        new(StringComparer.Ordinal)
        {
            ["QuantConnect.Algorithm.CSharp.WLStyle.WLParityDemo"] = 1m
        };

    private readonly RootedPathResolver _resolver;
    private readonly string _configuredAssembly;
    private readonly string _launcherAssembly;
    private readonly string _metadataFileName;
    private readonly int? _contractVersionOverride;
    private readonly object _sync = new();
    private Snapshot _snapshot;
    /// <summary>Stamp-keyed engine contract cache for <see cref="List"/> / <see cref="Find"/>.</summary>
    private (long Length, long MtimeTicks) _engineStamp;
    private (int Version, string EngineDigest)? _engineContract;
    private int _engineDigestReads;

    /// <summary>Test seam: how many times the engine DLL bytes were hashed for ReadContract.</summary>
    internal int EngineDigestReads => Volatile.Read(ref _engineDigestReads);

    /// <summary>Does no disk I/O; the build is read on first use and whenever its file changes.</summary>
    public StrategyCatalog(StudioRootPaths roots, RootedPathResolver resolver, BacktestRunOptions options)
    {
        ArgumentNullException.ThrowIfNull(roots);
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        ArgumentNullException.ThrowIfNull(options);
        _configuredAssembly = options.AlgorithmAssembly;
        _launcherAssembly = options.LauncherAssembly;
        _metadataFileName = options.MetadataFileName;
        _contractVersionOverride = options.ContractVersionOverride;
    }

    public string AssemblyPath => _resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, _configuredAssembly);

    /// <summary>The WLStyle engine assembly next to the configured launcher (no Debug/Release guess).</summary>
    public string EngineAssemblyPath
    {
        get => TryResolveEngineAssembly(out var path) ? path : string.Empty;
    }

    /// <summary>
    /// Resolves the complete engine DLL path through <see cref="RootedPathResolver"/> (symlinks
    /// resolved, containment enforced). Returns false when the final target escapes the root.
    /// </summary>
    public bool TryResolveEngineAssembly(out string path)
    {
        path = string.Empty;
        try
        {
            var relative = Path.Combine(
                Path.GetDirectoryName(_launcherAssembly) ?? string.Empty, "QuantConnect.Algorithm.WLStyle.dll");
            path = _resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, relative);
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or ArgumentException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Discovery (type names, digest) is cached per build file; sidecar metadata is re-read on
    /// every call, so publishing, replacing or deleting an export takes effect immediately.
    /// </summary>
    public IReadOnlyList<StrategyDescriptor> List()
    {
        var discovery = Current();
        var (contractVersion, engineDigest) = ReadContract();
        return discovery.TypeNames
            .Select(typeName => Describe(typeName, discovery.Digest, contractVersion, engineDigest, discovery.OptIn))
            .ToArray();
    }

    public StrategyDescriptor Find(string typeName) => string.IsNullOrWhiteSpace(typeName)
        ? null
        : List().FirstOrDefault(strategy => string.Equals(strategy.TypeName, typeName, StringComparison.Ordinal));

    /// <summary>
    /// Describes one strategy type from given assembly bytes (a workspace run build). The digest is
    /// of these exact bytes, opt-in keys are read from these bytes, and base keys are gated on the
    /// engine contract. Unlike <see cref="List"/>, no name-keyed table applies: a workspace type
    /// may share a name with a built-in, so <see cref="FixedSettings"/>, <see cref="StandaloneMargins"/>,
    /// <see cref="DeclaredDefaults"/> and the parameter sidecar are never consulted — only facts
    /// from these bytes plus the engine contract describe the type. Metadata reads only; no assembly
    /// is loaded. Returns null when the bytes do not contain this runnable type (fail closed).
    /// </summary>
    public StrategyDescriptor DescribeFromBytes(byte[] assembly, string typeName)
    {
        if (assembly == null || assembly.Length == 0 || assembly.Length > StudioCapabilityReader.MaxAssemblyBytes
            || string.IsNullOrEmpty(typeName))
        {
            return null;
        }
        IReadOnlyList<string> names;
        try
        {
            names = ReadStrategyTypeNames(assembly);
        }
        catch (Exception exception) when (exception is BadImageFormatException or ArgumentException
                                           or InvalidOperationException)
        {
            return null;
        }
        if (!names.Contains(typeName, StringComparer.Ordinal))
        {
            return null;
        }
        var (contractVersion, engineDigest) = ReadContract();
        var optIn = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (StudioCapabilityReader.TryReadOptInKeys(assembly, typeName, P5GContractVersion, out var keys))
        {
            optIn[typeName] = keys;
        }
        return Describe(typeName, Digest(assembly), contractVersion, engineDigest, optIn, nameKeyedTables: false);
    }

    /// <summary>Lowercase hex SHA-256 of exactly these bytes; the same format P4 sidecars bind to.</summary>
    public static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// Contract version for the base keys. An explicit test seam wins; otherwise the engine's
    /// WLStyle assembly next to the configured launcher must expose the capability attribute type.
    /// A missing/unreadable/invalid engine assembly returns 0 (fail closed) — no Debug/Release guess.
    /// </summary>
    public int ReadContractVersion() => ReadContract().Version;

    /// <summary>
    /// Contract version and the digest of the engine DLL bytes used for the probe. An explicit test
    /// seam wins; otherwise the engine assembly is resolved through the root resolver and hashed.
    /// A missing/unreadable/escaping/invalid engine assembly returns version 0 (fail closed).
    /// </summary>
    /// <param name="forceRefresh">
    /// When false (catalog List/Find), reuse a cached (version, digest) keyed on the engine file's
    /// length+mtime. When true (launch gate), always re-read and re-hash so a same-stamp content
    /// rewrite is still detected.
    /// </param>
    public (int Version, string EngineDigest) ReadContract(bool forceRefresh = false)
    {
        if (_contractVersionOverride is { } overrideVersion)
        {
            return (overrideVersion, "unavailable");
        }
        if (!TryResolveEngineAssembly(out var enginePath))
        {
            return (0, "unavailable");
        }
        try
        {
            var info = new FileInfo(enginePath);
            if (!info.Exists)
            {
                return (0, "unavailable");
            }
            if (info.Length > StudioCapabilityReader.MaxAssemblyBytes)
            {
                return (0, "unavailable"); // size check BEFORE any read
            }
            var stamp = (info.Length, info.LastWriteTimeUtc.Ticks);
            lock (_sync)
            {
                if (!forceRefresh && _engineContract is { } cached && _engineStamp == stamp)
                {
                    return cached;
                }
            }
            var engineBytes = File.ReadAllBytes(enginePath);
            Interlocked.Increment(ref _engineDigestReads);
            var result = (StudioCapabilityReader.HasEngineContract(engineBytes) ? P5GContractVersion : 0,
                "sha256:" + Digest(engineBytes));
            lock (_sync)
            {
                _engineStamp = stamp;
                _engineContract = result;
            }
            return result;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            return (0, "unavailable");
        }
    }

    private Snapshot Current()
    {
        var path = AssemblyPath;
        var info = new FileInfo(path);
        var stamp = info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : (-1L, 0L);
        lock (_sync)
        {
            if (_snapshot != null && _snapshot.Stamp == stamp)
            {
                return _snapshot;
            }
            _snapshot = Load(path, stamp);
            return _snapshot;
        }
    }

    private static Snapshot Load(string path, (long, long) stamp)
    {
        var empty = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (stamp.Item1 < 0)
        {
            return new Snapshot(stamp, string.Empty, Array.Empty<string>(), empty);
        }
        if (new FileInfo(path).Length > StudioCapabilityReader.MaxAssemblyBytes)
        {
            return new Snapshot(stamp, string.Empty, Array.Empty<string>(), empty);
        }
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            return new Snapshot(stamp, string.Empty, Array.Empty<string>(), empty);
        }
        var typeNames = ReadStrategyTypeNames(bytes);
        // Parse each strategy's attribute from the SAME bytes whose digest is stored below.
        var optIn = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var typeName in typeNames)
        {
            if (StudioCapabilityReader.TryReadOptInKeys(bytes, typeName, P5GContractVersion, out var keys))
            {
                optIn[typeName] = keys;
            }
        }
        return new Snapshot(stamp, Digest(bytes), typeNames, optIn);
    }

    /// <summary>
    /// Turns a strategy's declared opt-in keys into the setting capabilities, the one mapping
    /// both the catalog and the workspace parameters endpoint use. Opt-in keys are applicable
    /// only when a build-bound declaration names them; base keys are applicable when the engine
    /// contract is known; resolution has no engine override key and is never applicable. When
    /// the declaration cannot be read the caller passes null keys and the run check decides.
    /// </summary>
    public static IReadOnlyList<SettingCapability> MapCapabilities(
        IReadOnlyList<string>? declaredOptInKeys, bool contractKnown,
        IReadOnlyDictionary<string, string>? fixedValues)
    {
        return SettingKeys.All.Select(key =>
        {
            var isOptIn = SettingKeys.OptInKeys.Contains(key, StringComparer.Ordinal);
            string? fixedValue = null;
            var fixedKnown = fixedValues != null && fixedValues.TryGetValue(key, out fixedValue);
            if (isOptIn)
            {
                // Opt-in keys are applicable only when a build-bound declaration names them; otherwise
                // they keep the strategy's fixed default when one is published, or stay unknown.
                if (declaredOptInKeys != null && declaredOptInKeys.Contains(key, StringComparer.Ordinal))
                {
                    return new SettingCapability(key, true, fixedKnown ? fixedValue : null, FixedByStrategy);
                }
                if (fixedKnown)
                {
                    return new SettingCapability(key, false, fixedValue, FixedByStrategy);
                }
                return new SettingCapability(key, false, null, UnknownCapability);
            }
            if (!contractKnown)
            {
                return new SettingCapability(key, false, null, UnknownCapability);
            }
            // Resolution has no engine override key: it stays read-only when published.
            if (!SettingKeys.BaseKeys.Contains(key, StringComparer.Ordinal))
            {
                return new SettingCapability(key, false, fixedKnown ? fixedValue : null,
                    fixedKnown ? FixedByStrategy : FixedValueUnpublished);
            }
            // Base keys are editable for every type the catalog already verified as a WLStrategyBase
            // subclass via the metadata base-type walk (no Assembly.Load). Unpublished values stay
            // blank on the form; the engine default applies when the field is omitted.
            return new SettingCapability(key, true, fixedKnown ? fixedValue : null,
                fixedKnown ? FixedByStrategy : StrategyDefaultUnpublished);
        }).ToArray();
    }

    private StrategyDescriptor Describe(string typeName, string digest, int contractVersion,
        string engineDigest, IReadOnlyDictionary<string, IReadOnlyList<string>> optInMap,
        bool nameKeyedTables = true)
    {
        // Name-keyed tables (fixed settings, standalone margins, declared defaults, the parameter
        // sidecar) bind a BUILT-IN type name. A workspace descriptor (nameKeyedTables: false) may
        // share that name, so it uses none of them: only its own bytes plus the engine contract.
        IReadOnlyList<ParameterDescriptor> parameters;
        string availability;
        string? reason;
        if (nameKeyedTables)
        {
            (parameters, availability, reason) = ReadParameters(typeName, digest);
        }
        else
        {
            parameters = Array.Empty<ParameterDescriptor>();
            availability = MetadataUnavailable;
            reason = "No parameter metadata is bound to a workspace build.";
        }
        var shortName = typeName[(typeName.LastIndexOf('.') + 1)..];
        Dictionary<string, string>? fixedValues = null;
        if (nameKeyedTables)
        {
            FixedSettings.TryGetValue(typeName, out fixedValues);
        }
        decimal? standaloneMargin = nameKeyedTables && StandaloneMargins.TryGetValue(typeName, out var marginValue)
            ? marginValue
            : null;
        // Opt-in keys come from the strategy's own build-bound attribute, parsed from the same bytes
        // as the descriptor digest. Missing attribute / version mismatch => unknown.
        IReadOnlyList<string> optIn = optInMap != null && optInMap.TryGetValue(typeName, out var declaredKeys)
            ? declaredKeys : null;
        var contractKnown = contractVersion >= P5GContractVersion;
        var capabilities = MapCapabilities(optIn, contractKnown, fixedValues);
        // Opt-in keys never block a run. Base keys are applicable once the engine contract is known
        // and the type passed the metadata base-type walk that produced this catalog entry.
        // Resolution stays non-applicable; a published value is enforced by validation equality, and
        // an unpublished resolution does not block Start (the strategy owns AddEquity resolution).
        var runnable = contractKnown;
        return new StrategyDescriptor(
            typeName, shortName, parameters, parameters.Any(parameter => parameter.Applicable),
            capabilities, availability, reason, runnable,
            runnable ? null : PreP5GReason,
            digest, contractVersion, standaloneMargin, engineDigest);
    }

    public static IReadOnlyList<string> ReadStrategyTypeNames(string assemblyPath) =>
        File.Exists(assemblyPath) ? ReadStrategyTypeNames(File.ReadAllBytes(assemblyPath)) : Array.Empty<string>();

    /// <summary>
    /// Public, non-abstract, non-generic WLStrategyBase subclasses with a public parameterless
    /// constructor (what Lean's loader can activate) and an unambiguous short name.
    /// </summary>
    public static IReadOnlyList<string> ReadStrategyTypeNames(byte[] assembly)
    {
        using var peReader = new PEReader(new MemoryStream(assembly, writable: false));
        if (!peReader.HasMetadata)
        {
            return Array.Empty<string>();
        }
        var reader = peReader.GetMetadataReader();
        var baseNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handle in reader.TypeDefinitions)
        {
            var definition = reader.GetTypeDefinition(handle);
            var fullName = FullName(reader, definition);
            if (fullName.Length == 0 || fullName.Contains('+', StringComparison.Ordinal))
            {
                continue;
            }
            var visibility = definition.Attributes & TypeAttributes.VisibilityMask;
            if (visibility == TypeAttributes.Public
                && (definition.Attributes & TypeAttributes.Abstract) == 0
                && definition.GetGenericParameters().Count == 0
                && HasPublicParameterlessConstructor(reader, definition))
            {
                candidates.Add(fullName);
            }
            var baseName = DescribeBase(reader, definition.BaseType);
            if (baseName.Length != 0)
            {
                baseNames[fullName] = baseName;
            }
        }

        var matches = new List<string>();
        foreach (var typeName in candidates)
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

    /// <summary>
    /// True when <paramref name="typeName"/>'s metadata base-type chain reaches
    /// <see cref="BaseTypeName"/> within this assembly (fail closed; no Assembly.Load).
    /// </summary>
    public static bool DerivesFromWlStrategyBase(byte[] assembly, string typeName)
    {
        if (assembly == null || assembly.Length == 0 || string.IsNullOrEmpty(typeName))
        {
            return false;
        }
        using var peReader = new PEReader(new MemoryStream(assembly, writable: false));
        if (!peReader.HasMetadata)
        {
            return false;
        }
        var reader = peReader.GetMetadataReader();
        var baseNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var known = false;
        foreach (var handle in reader.TypeDefinitions)
        {
            var definition = reader.GetTypeDefinition(handle);
            var fullName = FullName(reader, definition);
            if (fullName.Length == 0)
            {
                continue;
            }
            if (string.Equals(fullName, typeName, StringComparison.Ordinal))
            {
                known = true;
            }
            var baseName = DescribeBase(reader, definition.BaseType);
            if (baseName.Length != 0)
            {
                baseNames[fullName] = baseName;
            }
        }
        if (!known)
        {
            return false;
        }
        var current = typeName;
        for (var depth = 0; depth < 12 && current.Length != 0; depth++)
        {
            if (string.Equals(current, BaseTypeName, StringComparison.Ordinal))
            {
                return true;
            }
            if (!baseNames.TryGetValue(current, out var next))
            {
                return false;
            }
            current = next;
        }
        return false;
    }

    private static bool HasPublicParameterlessConstructor(MetadataReader reader, TypeDefinition definition)
    {
        foreach (var handle in definition.GetMethods())
        {
            var method = reader.GetMethodDefinition(handle);
            if (!reader.StringComparer.Equals(method.Name, ".ctor")
                || (method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public
                || (method.Attributes & MethodAttributes.Static) != 0)
            {
                continue;
            }
            var signature = reader.GetBlobReader(method.Signature);
            var header = signature.ReadSignatureHeader();
            if (header.IsGeneric)
            {
                signature.ReadCompressedInteger();
            }
            if (signature.ReadCompressedInteger() == 0)
            {
                return true;
            }
        }
        return false;
    }

    private (IReadOnlyList<ParameterDescriptor>, string, string?) ReadParameters(string typeName, string buildDigest)
    {
        var declared = DeclaredDefaults.TryGetValue(typeName, out var values)
            ? values
            : Array.Empty<(string Name, string Type, string Default)>();
        string metadataPath;
        try
        {
            metadataPath = _resolver.Resolve(StudioRootPaths.NameOfStrategyWorkspace,
                $"{typeName}.{_metadataFileName}");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or ArgumentException)
        {
            return (FromDeclared(declared, "Metadata path rejected by root resolver."), MetadataUnavailable,
                "Metadata path rejected by root resolver.");
        }
        if (!File.Exists(metadataPath))
        {
            return (FromDeclared(declared, "P4 parameter export metadata not present."), MetadataUnavailable,
                "P4 parameter export metadata not present.");
        }
        if (new FileInfo(metadataPath).Length > MaxMetadataBytes)
        {
            const string reason = "P4 parameter export metadata is too large.";
            return (FromDeclared(declared, reason), MetadataUnavailable, reason);
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(metadataPath));
            var ranges = ReadValidRanges(document.RootElement, typeName, buildDigest);
            if (ranges == null)
            {
                const string reason = "P4 parameter export metadata is invalid or not bound to this strategy and build.";
                return (FromDeclared(declared, reason), MetadataUnavailable, reason);
            }
            var descriptors = declared.Select(declaration =>
            {
                var range = ranges.FirstOrDefault(item => string.Equals(item.Name, declaration.Name, StringComparison.Ordinal));
                if (range.Name == null)
                {
                    return Unavailable(declaration, "No verified export for this declaration.");
                }
                // M5: a stale/mislabeled sidecar type must not enable a range the strategy parses differently.
                if (!string.Equals(range.Type, declaration.Type, StringComparison.Ordinal))
                {
                    return Unavailable(declaration,
                        "Exported type does not match the declared AddParameter type.");
                }
                if (range.Default != null
                    && (!BacktestValidation.TryParseEngineValue(declaration.Type, declaration.Default, out var declaredValue)
                        || declaredValue != range.Default.Value))
                {
                    return Unavailable(declaration, "Exported default does not match the declared default.");
                }
                if (!BacktestValidation.TryParseEngineValue(declaration.Type, declaration.Default, out _))
                {
                    return Unavailable(declaration, "Declared default does not parse as the declared type.");
                }
                return new ParameterDescriptor(declaration.Name, declaration.Type, declaration.Default,
                    range.Min, range.Max, range.Step, MetadataAvailable, null, true);
            }).ToArray();
            return descriptors.Any(descriptor => descriptor.Applicable)
                ? (descriptors, MetadataAvailable, null)
                : (descriptors, MetadataUnavailable, "No declared parameter is covered by the P4 export.");
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            return (FromDeclared(declared, "P4 parameter export metadata is malformed."), MetadataUnavailable,
                "P4 parameter export metadata is malformed.");
        }
    }

    /// <summary>
    /// Null unless the export names exactly this strategy and this build's digest, and every entry
    /// is well formed. Missing identity fields mean the export is not bound, never "assume a match".
    /// </summary>
    private static IReadOnlyList<(string Name, string Type, decimal? Default, decimal Min, decimal Max, decimal Step)>
        ReadValidRanges(JsonElement root, string typeName, string buildDigest)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !TryString(root, "strategy", out var strategy) || !string.Equals(strategy, typeName, StringComparison.Ordinal)
            || !TryString(root, "buildHash", out var hash) || !string.Equals(hash, buildDigest, StringComparison.Ordinal)
            || !root.TryGetProperty("parameters", out var parameters) || parameters.ValueKind != JsonValueKind.Array
            || parameters.GetArrayLength() > MaxMetadataParameters)
        {
            return null;
        }
        var result = new List<(string, string, decimal?, decimal, decimal, decimal)>();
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
                return null;
            }
            decimal? exportedDefault = null;
            if (item.TryGetProperty("default", out _))
            {
                if (!TryDecimal(item, "default", out var value)) return null;
                exportedDefault = value;
            }
            result.Add((name, type, exportedDefault, min, max, step));
        }
        return result;
    }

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
                return decimal.TryParse(property.Value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
            return false;
        }
        return false;
    }

    private static ParameterDescriptor Unavailable((string Name, string Type, string Default) declaration, string reason) =>
        new(declaration.Name, declaration.Type, declaration.Default, null, null, null, MetadataUnavailable, reason, false);

    private static ParameterDescriptor[] FromDeclared((string Name, string Type, string Default)[] declared, string reason) =>
        declared.Select(value => Unavailable(value, reason)).ToArray();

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

    private sealed record Snapshot(
        (long, long) Stamp, string Digest, IReadOnlyList<string> TypeNames,
        IReadOnlyDictionary<string, IReadOnlyList<string>> OptIn);
}