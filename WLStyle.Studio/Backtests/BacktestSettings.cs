using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>Capability keys are the switches P5-G will flip when Lean supports general overrides.</summary>
public static class SettingKeys
{
    public const string Symbols = "wl-symbols";
    public const string Resolution = "wl-resolution";
    public const string Start = "wl-start";
    public const string End = "wl-end";
    public const string Cash = "wl-cash";
    public const string Margin = "wl-margin-factor";
    public const string Sizer = "wl-sizer";
    public const string Commission = "wl-commission";
    public const string Slippage = "wl-slippage";

    public static readonly string[] All =
    {
        Symbols, Resolution, Start, End, Cash, Margin, Sizer, Commission, Slippage
    };
}

public sealed record SettingCapability(string Key, bool Applicable, string? FixedValue, string? Reason);

/// <summary>Values actually observed in the produced result; "unknown" when the source lacks them.</summary>
public sealed record EffectiveSettings(
    string Symbols, string Resolution, string Start, string End, string Cash,
    string Margin, string Sizer, string Commission, string Slippage, string Source)
{
    public static EffectiveSettings Unknown() => new(
        "unknown", "unknown", "unknown", "unknown", "unknown", "unknown", "unknown", "unknown", "unknown", "unknown");
}

/// <summary>Runner options with explicit ceilings; invalid or excessive values fall back to safe defaults.</summary>
public sealed class BacktestRunOptions
{
    public string LauncherKind { get; init; } = "dotnet";
    public string LauncherConfig { get; init; } = "Launcher/config.json";
    public string LauncherAssembly { get; init; } = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll";
    public string AlgorithmAssembly { get; init; } = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll";
    public string WorkingDirectory { get; init; } = "Launcher/bin/Release";
    public string DotnetPath { get; init; } = string.Empty;
    public string MetadataFileName { get; init; } = "parameter-export.json";
    public int TimeoutSeconds { get; init; } = 900;
    public int MaxLogBytes { get; init; } = 262144;
    public int MaxExcerptLines { get; init; } = 40;
    public int MaxEventCount { get; init; } = 200;
    public int TeardownMilliseconds { get; init; } = 3000;
    public int DrainMilliseconds { get; init; } = 2000;

    public static BacktestRunOptions Load(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var section = configuration.GetSection("Studio:Backtests");
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        var defaultDotnet = string.IsNullOrWhiteSpace(dotnetRoot) ? "dotnet" : Path.Combine(dotnetRoot, "dotnet");
        var kind = section["LauncherKind"] ?? "dotnet";
        if (kind is not ("dotnet" or "executable"))
        {
            throw new InvalidOperationException("Studio:Backtests:LauncherKind must be 'dotnet' or 'executable'.");
        }
        return new BacktestRunOptions
        {
            LauncherKind = kind,
            LauncherConfig = section["LauncherConfig"] ?? "Launcher/config.json",
            LauncherAssembly = section["LauncherAssembly"] ?? "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            AlgorithmAssembly = section["AlgorithmAssembly"] ?? "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            WorkingDirectory = section["WorkingDirectory"] ?? "Launcher/bin/Release",
            DotnetPath = section["DotnetPath"] ?? defaultDotnet,
            MetadataFileName = section["MetadataFileName"] ?? "parameter-export.json",
            TimeoutSeconds = Bounded(section["TimeoutSeconds"], 900, 1, 3600),
            MaxLogBytes = Bounded(section["MaxLogBytes"], 262144, 1024, 8 * 1024 * 1024),
            MaxExcerptLines = Bounded(section["MaxExcerptLines"], 40, 1, 500),
            MaxEventCount = Bounded(section["MaxEventCount"], 200, 10, 2000),
            TeardownMilliseconds = Bounded(section["TeardownMilliseconds"], 3000, 100, 30000),
            DrainMilliseconds = Bounded(section["DrainMilliseconds"], 2000, 100, 30000)
        };
    }

    private static int Bounded(string text, int fallback, int min, int max) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : fallback;
}

/// <summary>API payload for POST /api/backtests. Unknown JSON properties are rejected.</summary>
public sealed class BacktestSettings
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Unknown { get; set; } = new(StringComparer.Ordinal);

    public string Strategy { get; set; } = string.Empty;
    public string Dataset { get; set; } = BacktestValidation.LocalDataset;
    public string[] Symbols { get; set; } = Array.Empty<string>();
    public string Resolution { get; set; } = "Minute";
    public string StartDate { get; set; } = string.Empty;
    public string EndDate { get; set; } = string.Empty;
    public decimal StartingCapital { get; set; } = 100000m;
    public decimal MarginFactor { get; set; } = 1m;
    public string Sizer { get; set; } = "Quantity";
    public decimal CommissionPerShare { get; set; }
    public decimal SlippagePercent { get; set; }
    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.Ordinal);
}

public sealed record ValidationError(string Field, string Message);

/// <summary>
/// Boundary validation. A setting the strategy cannot apply must match its declared fixed value;
/// otherwise the request is rejected instead of being silently ignored.
/// </summary>
public static class BacktestValidation
{
    public const string LocalDataset = "local-lean";
    public const string RequiresOverrides = "requires Studio overrides (P5-G)";

    public static readonly string[] Resolutions = { "Tick", "Second", "Minute", "Hour", "Daily" };
    public static readonly string[] Sizers = { "Quantity", "FixedValue", "PercentEquity", "MaxRiskPercent" };

    private static readonly Regex SymbolPattern = new("^[A-Za-z][A-Za-z0-9._-]{0,19}$", RegexOptions.Compiled);

    public static IReadOnlyList<ValidationError> Validate(
        BacktestSettings settings, StrategyDescriptor descriptor, RootedPathResolver resolver)
    {
        var errors = new List<ValidationError>();
        if (settings == null)
        {
            errors.Add(new ValidationError("request", "A JSON body is required."));
            return errors;
        }
        foreach (var name in settings.Unknown?.Keys ?? new Dictionary<string, JsonElement>().Keys)
        {
            errors.Add(new ValidationError(name, "Unrecognized setting."));
        }

        if (string.IsNullOrWhiteSpace(settings.Strategy))
        {
            errors.Add(new ValidationError("strategy", "A strategy type name is required."));
        }
        else if (descriptor == null)
        {
            errors.Add(new ValidationError("strategy",
                $"'{settings.Strategy}' is not a supported strategy in the configured build."));
        }

        if (!string.Equals(settings.Dataset, LocalDataset, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(new ValidationError("dataset", $"Only the '{LocalDataset}' local Lean dataset is supported."));
        }

        var resolution = settings.Resolution ?? string.Empty;
        if (!Resolutions.Any(value => string.Equals(value, resolution, StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add(new ValidationError("resolution",
                "Unsupported resolution: " + (resolution.Length == 0 ? "(empty)" : resolution)));
        }

        var symbols = settings.Symbols ?? Array.Empty<string>();
        if (symbols.Length == 0 || symbols.Length > 20)
        {
            errors.Add(new ValidationError("symbols", "Between 1 and 20 symbols are required."));
        }
        else if (symbols.Any(symbol => string.IsNullOrWhiteSpace(symbol) || !SymbolPattern.IsMatch(symbol)))
        {
            errors.Add(new ValidationError("symbols", "Invalid symbol list."));
        }

        var start = ParseDate(settings.StartDate);
        var end = ParseDate(settings.EndDate);
        if (start == null) errors.Add(new ValidationError("startDate", "Expected yyyy-MM-dd."));
        if (end == null) errors.Add(new ValidationError("endDate", "Expected yyyy-MM-dd."));
        if (start != null && end != null)
        {
            if (start > end) errors.Add(new ValidationError("dateRange", "startDate must not be after endDate."));
            var span = end.Value.ToDateTime(TimeOnly.MinValue) - start.Value.ToDateTime(TimeOnly.MinValue);
            if (span.Days > 20000) errors.Add(new ValidationError("dateRange", "A run cannot span more than 20000 days."));
        }

        if (settings.StartingCapital < 1m || settings.StartingCapital > 1_000_000_000m)
            errors.Add(new ValidationError("startingCapital", "Starting capital must be between 1 and 1000000000."));
        if (settings.MarginFactor < 0.01m || settings.MarginFactor > 1m)
            errors.Add(new ValidationError("marginFactor", "Margin factor must be between 0.01 and 1."));
        if (!Sizers.Any(value => string.Equals(value, settings.Sizer, StringComparison.OrdinalIgnoreCase)))
            errors.Add(new ValidationError("sizer", $"Unsupported position sizer '{settings.Sizer}'."));
        if (settings.CommissionPerShare < 0m || settings.CommissionPerShare > 100m)
            errors.Add(new ValidationError("commissionPerShare", "Commission per share must be between 0 and 100."));
        if (settings.SlippagePercent < 0m || settings.SlippagePercent > 10m)
            errors.Add(new ValidationError("slippagePercent", "Slippage percent must be between 0 and 10."));

        if (descriptor != null)
        {
            CheckCapabilities(descriptor, settings, errors);
            if (!descriptor.ParametersApplicable && (settings.Parameters?.Count ?? 0) > 0)
            {
                errors.Add(new ValidationError("parameters",
                    $"not applied by {descriptor.DisplayName}; {RequiresOverrides}"));
            }
            foreach (var (name, value) in settings.Parameters ?? new Dictionary<string, string>(StringComparer.Ordinal))
            {
                var known = descriptor.Parameters.FirstOrDefault(parameter =>
                    string.Equals(parameter.Name, name, StringComparison.Ordinal));
                if (known == null)
                {
                    errors.Add(new ValidationError("parameters", $"Unknown parameter '{name}' for this strategy."));
                    continue;
                }
                if (value == null || !decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric))
                {
                    errors.Add(new ValidationError("parameters", $"Parameter '{name}' must be numeric."));
                    continue;
                }
                if (known.Type == "int" && decimal.Truncate(numeric) != numeric)
                {
                    errors.Add(new ValidationError("parameters", $"Parameter '{name}' must be an integer."));
                }
                if (known.Min != null && known.Max != null && (numeric < known.Min || numeric > known.Max))
                {
                    errors.Add(new ValidationError("parameters", $"Parameter '{name}' must be between {known.Min} and {known.Max}."));
                }
            }
            if (descriptor.Parameters.Select(parameter => parameter.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                != descriptor.Parameters.Count)
            {
                errors.Add(new ValidationError("strategy", "Parameter declarations have case-colliding names."));
            }
        }

        if (errors.Count == 0 && start != null && end != null && symbols.Length > 0)
        {
            var check = LocalDataCatalog.Check(resolver, symbols[0], settings.Resolution, settings.StartDate, settings.EndDate);
            if (!check.Verified)
            {
                errors.Add(new ValidationError("symbols", check.Reason ?? "Local data coverage could not be established."));
            }
        }
        return errors;
    }

    private static void CheckCapabilities(StrategyDescriptor descriptor, BacktestSettings settings,
        List<ValidationError> errors)
    {
        var requested = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SettingKeys.Symbols] = string.Join(",", (settings.Symbols ?? Array.Empty<string>())
                .Select(symbol => symbol.Trim().ToLowerInvariant()).OrderBy(symbol => symbol, StringComparer.Ordinal)),
            [SettingKeys.Resolution] = settings.Resolution ?? string.Empty,
            [SettingKeys.Start] = settings.StartDate ?? string.Empty,
            [SettingKeys.End] = settings.EndDate ?? string.Empty,
            [SettingKeys.Cash] = settings.StartingCapital.ToString(CultureInfo.InvariantCulture),
            [SettingKeys.Margin] = settings.MarginFactor.ToString(CultureInfo.InvariantCulture),
            [SettingKeys.Sizer] = settings.Sizer ?? string.Empty,
            [SettingKeys.Commission] = settings.CommissionPerShare.ToString(CultureInfo.InvariantCulture),
            [SettingKeys.Slippage] = settings.SlippagePercent.ToString(CultureInfo.InvariantCulture)
        };
        foreach (var capability in descriptor.Capabilities)
        {
            if (capability.Applicable)
            {
                continue;
            }
            var wanted = requested.TryGetValue(capability.Key, out var value) ? value : string.Empty;
            var fixedValue = capability.FixedValue ?? string.Empty;
            var equal = capability.Key == SettingKeys.Symbols
                ? NormalizeSymbols(wanted) == NormalizeSymbols(fixedValue)
                : string.Equals(NormalizeDecimal(wanted), NormalizeDecimal(fixedValue), StringComparison.OrdinalIgnoreCase);
            if (!equal)
            {
                var field = capability.Key switch
                {
                    SettingKeys.Symbols => "symbols",
                    SettingKeys.Resolution => "resolution",
                    SettingKeys.Start => "startDate",
                    SettingKeys.End => "endDate",
                    SettingKeys.Cash => "startingCapital",
                    SettingKeys.Margin => "marginFactor",
                    SettingKeys.Sizer => "sizer",
                    SettingKeys.Commission => "commissionPerShare",
                    SettingKeys.Slippage => "slippagePercent",
                    _ => capability.Key
                };
                errors.Add(new ValidationError(field,
                    $"not applied by {descriptor.DisplayName}; {RequiresOverrides}"));
            }
        }
    }

    private static string NormalizeSymbols(string text) => string.Join(",",
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => value.ToLowerInvariant()).OrderBy(value => value, StringComparer.Ordinal));

    private static string NormalizeDecimal(string text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value.ToString("0.########", CultureInfo.InvariantCulture)
            : text;

    private static DateOnly? ParseDate(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value : null;
}
