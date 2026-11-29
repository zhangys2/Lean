using System.Globalization;
using System.Text.RegularExpressions;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// Runner options. Every file path is relative to a configured Studio root and is resolved
/// through <see cref="RootedPathResolver"/> before use. No absolute path is accepted from config.
/// </summary>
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

    public static BacktestRunOptions Load(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var section = configuration.GetSection("Studio:Backtests");
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        var defaultDotnet = string.IsNullOrWhiteSpace(dotnetRoot)
            ? "dotnet"
            : Path.Combine(dotnetRoot, "dotnet");
        return new BacktestRunOptions
        {
            LauncherKind = section["LauncherKind"] ?? "dotnet",
            LauncherConfig = section["LauncherConfig"] ?? "Launcher/config.json",
            LauncherAssembly = section["LauncherAssembly"] ?? "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            AlgorithmAssembly = section["AlgorithmAssembly"] ?? "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            WorkingDirectory = section["WorkingDirectory"] ?? "Launcher/bin/Release",
            DotnetPath = section["DotnetPath"] ?? defaultDotnet,
            MetadataFileName = section["MetadataFileName"] ?? "parameter-export.json",
            TimeoutSeconds = Positive(section["TimeoutSeconds"], 900),
            MaxLogBytes = Positive(section["MaxLogBytes"], 262144),
            MaxExcerptLines = Positive(section["MaxExcerptLines"], 40),
            MaxEventCount = Positive(section["MaxEventCount"], 200)
        };
    }

    private static int Positive(string text, int fallback) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : fallback;
}

/// <summary>API payload for POST /api/backtests. All values are validated before a run is created.</summary>
public sealed class BacktestSettings
{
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
/// Boundary validation. Unsupported options are rejected with a field error; Studio never silently
/// replaces a requested dataset, symbol, resolution, sizer or parameter with another value.
/// </summary>
public static class BacktestValidation
{
    public const string LocalDataset = "local-lean";

    public static readonly string[] Resolutions = { "Tick", "Second", "Minute", "Hour", "Daily" };
    public static readonly string[] Sizers = { "Quantity", "FixedValue", "PercentEquity", "MaxRiskPercent" };

    private static readonly Regex SymbolPattern = new("^[A-Za-z][A-Za-z0-9._-]{0,19}$", RegexOptions.Compiled);

    public static IReadOnlyList<ValidationError> Validate(
        BacktestSettings settings, StrategyCatalog catalog, RootedPathResolver resolver)
    {
        var errors = new List<ValidationError>();
        if (settings == null)
        {
            errors.Add(new ValidationError("request", "A JSON body is required."));
            return errors;
        }

        if (string.IsNullOrWhiteSpace(settings.Strategy))
        {
            errors.Add(new ValidationError("strategy", "A strategy type name is required."));
        }
        else if (catalog.Find(settings.Strategy) == null)
        {
            errors.Add(new ValidationError("strategy",
                $"'{settings.Strategy}' is not a supported strategy in the configured build."));
        }

        if (!string.Equals(settings.Dataset, LocalDataset, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(new ValidationError("dataset",
                $"Only the '{LocalDataset}' local Lean dataset is supported."));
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
        else
        {
            foreach (var symbol in symbols.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(symbol) || !SymbolPattern.IsMatch(symbol))
                {
                    errors.Add(new ValidationError("symbols", $"Invalid symbol '{symbol}'."));
                    continue;
                }
                if (!HasLocalData(resolver, symbol, resolution))
                {
                    errors.Add(new ValidationError("symbols",
                        $"No local Lean data for '{symbol}' at {resolution} resolution."));
                }
            }
        }

        var start = ParseDate(settings.StartDate);
        var end = ParseDate(settings.EndDate);
        if (start == null)
        {
            errors.Add(new ValidationError("startDate", "Expected yyyy-MM-dd."));
        }
        if (end == null)
        {
            errors.Add(new ValidationError("endDate", "Expected yyyy-MM-dd."));
        }
        if (start != null && end != null)
        {
            if (start > end)
            {
                errors.Add(new ValidationError("dateRange", "startDate must not be after endDate."));
            }
            var span = end.Value.ToDateTime(TimeOnly.MinValue) - start.Value.ToDateTime(TimeOnly.MinValue);
            if (span.Days > 3650)
            {
                errors.Add(new ValidationError("dateRange", "A run cannot span more than 3650 days."));
            }
        }

        if (settings.StartingCapital < 1m || settings.StartingCapital > 1_000_000_000m)
        {
            errors.Add(new ValidationError("startingCapital", "Starting capital must be between 1 and 1000000000."));
        }
        if (settings.MarginFactor < 0.01m || settings.MarginFactor > 1m)
        {
            errors.Add(new ValidationError("marginFactor", "Margin factor must be between 0.01 and 1."));
        }
        if (!Sizers.Any(value => string.Equals(value, settings.Sizer, StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add(new ValidationError("sizer", $"Unsupported position sizer '{settings.Sizer}'."));
        }
        if (settings.CommissionPerShare < 0m || settings.CommissionPerShare > 100m)
        {
            errors.Add(new ValidationError("commissionPerShare", "Commission per share must be between 0 and 100."));
        }
        if (settings.SlippagePercent < 0m || settings.SlippagePercent > 10m)
        {
            errors.Add(new ValidationError("slippagePercent", "Slippage percent must be between 0 and 10."));
        }

        var descriptor = catalog.Find(settings.Strategy);
        foreach (var (name, value) in settings.Parameters ?? new Dictionary<string, string>(StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(name) || value == null)
            {
                errors.Add(new ValidationError("parameters", "Parameter names and values must be non-empty."));
                continue;
            }
            var known = descriptor?.Parameters.FirstOrDefault(parameter =>
                string.Equals(parameter.Name, name, StringComparison.OrdinalIgnoreCase));
            if (known == null)
            {
                errors.Add(new ValidationError("parameters", $"Unknown parameter '{name}' for this strategy."));
                continue;
            }
            if (!decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric))
            {
                errors.Add(new ValidationError("parameters", $"Parameter '{name}' must be numeric."));
                continue;
            }
            if (known.Min != null && known.Max != null && (numeric < known.Min || numeric > known.Max))
            {
                errors.Add(new ValidationError("parameters",
                    $"Parameter '{name}' must be between {known.Min} and {known.Max}."));
            }
        }

        return errors;
    }

    private static bool HasLocalData(RootedPathResolver resolver, string symbol, string resolution)
    {
        var folder = $"equity/usa/{resolution.ToLowerInvariant()}/{symbol.ToLowerInvariant()}";
        try
        {
            return Directory.Exists(resolver.Resolve(StudioRootPaths.NameOfData, folder));
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static DateOnly? ParseDate(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var value) ? value : null;
}
