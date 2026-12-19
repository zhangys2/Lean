using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// Capability keys are the exact Lean parameter names defined by the P5-G adapter contract.
/// Resolution has no engine counterpart and can never be declared. The six base keys are applied
/// by the engine for every strategy; <c>wl-symbols</c> and the <c>wl-sizer</c>/<c>wl-sizer-amount</c>
/// pair are opt-in and only declared by a build-bound capability declaration.
/// </summary>
public static class SettingKeys
{
    public const string Symbols = "wl-symbols";
    public const string Resolution = "wl-resolution";
    public const string Start = "wl-start";
    public const string End = "wl-end";
    public const string Cash = "wl-cash";
    public const string Margin = "wl-margin-factor";
    public const string Sizer = "wl-sizer";
    public const string SizerAmount = "wl-sizer-amount";
    public const string Commission = "wl-commission";
    public const string Slippage = "wl-slippage";

    /// <summary>
    /// The ScoreCard switch Studio sends with every workspace run: the engine turns the opt-in WL
    /// ScoreCard on with default options after Initialize, unless the strategy enabled it itself
    /// (Algorithm.WLStyle WLStrategyBase.StudioScoreCardKey). Reserved — a request's own parameters
    /// can never set it. It is not a setting key: no form field, no capability row, and built-in
    /// runs through POST /api/backtests do not send it.
    /// </summary>
    public const string ScoreCard = "wl-scorecard";

    public static readonly string[] All =
    {
        Symbols, Resolution, Start, End, Cash, Margin, Sizer, SizerAmount, Commission, Slippage
    };

    /// <summary>Keys the WLStrategyBase applies for every strategy without an opt-in declaration.</summary>
    public static readonly string[] BaseKeys =
    {
        Start, End, Cash, Margin, Commission, Slippage
    };

    /// <summary>Opt-in keys that require a build-bound declaration and helper consumption.</summary>
    public static readonly string[] OptInKeys =
    {
        Symbols, Sizer, SizerAmount
    };

    public static bool IsEngineKey(string key) =>
        key != null && key != Resolution && All.Contains(key, StringComparer.Ordinal);

    /// <summary>Provenance attached to the manifest's record of parameters actually written.</summary>
    public const string PassedProvenance =
        "validated request; written to config/lean.json parameters after the config is durable";
}

/// <summary>
/// One build-bound capability declaration. <see cref="ContractVersion"/> is the P5-G adapter
/// contract the engine build must satisfy; a strategy whose declaration is missing or unbound is
/// reported as unknown and is not runnable. Studio never decodes IL: it only reads this
/// declaration and the engine build's metadata, and Lean stays authoritative at runtime.
/// </summary>
public sealed record SettingCapability(string Key, bool Applicable, string? FixedValue, string? Reason);

public sealed record CapabilityDeclaration(
    string Key, bool OptIn, string? FixedValue, decimal? SizerAmountDefault);

public sealed record StudioDeclarationContract(
    int ContractVersion, string Strategy, string BuildHash,
    IReadOnlyList<CapabilityDeclaration> Capabilities,
    DateOnly? JobStart, DateOnly? JobEnd, string? TimeZone,
    decimal? StandaloneMarginFactor);

/// <summary>Values actually observed in the produced result; "unknown" when the source lacks them. Traded
/// symbols are reported separately because A2 derives them from events/trades, not the universe.
/// </summary>
public sealed record EffectiveSettings(
    string Symbols, string Resolution, string Start, string End, string Cash,
    string Margin, string Sizer, string Commission, string Slippage, string Source,
    string TradedSymbols, string TradedSymbolsSource)
{
    public const string UnknownValue = "unknown";
    public const string TradedSymbolsProvenance = "result events/trades; not the configured universe";

    public static EffectiveSettings Unknown() => new(
        UnknownValue, UnknownValue, UnknownValue, UnknownValue, UnknownValue,
        UnknownValue, UnknownValue, UnknownValue, UnknownValue, UnknownValue,
        UnknownValue, UnknownValue);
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
    public int MaxEventCount { get; init; } = 200;
    public int OutputEventLines { get; init; } = 500;
    public int TeardownMilliseconds { get; init; } = 3000;
    public int DrainMilliseconds { get; init; } = 2000;
    public int ReapHardCapMilliseconds { get; init; } = 15000;

    /// <summary>
    /// Explicit test-only seam: when set, the catalog trusts this contract version instead of
    /// probing the engine assembly. Production load leaves it null and always probes (fail closed).
    /// </summary>
    internal int? ContractVersionOverride { get; init; }

    public static BacktestRunOptions Load(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var section = configuration.GetSection("Studio:Backtests");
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
            // Resolve only when this host launches via dotnet; executable launchers must not require it.
            DotnetPath = kind == "dotnet"
                ? ResolveAbsoluteDotnet(section["DotnetPath"])
                : (section["DotnetPath"] ?? string.Empty),
            MetadataFileName = section["MetadataFileName"] ?? "parameter-export.json",
            TimeoutSeconds = Bounded(section["TimeoutSeconds"], 900, 1, 3600),
            MaxLogBytes = Bounded(section["MaxLogBytes"], 262144, 1024, 8 * 1024 * 1024),
            MaxEventCount = Bounded(section["MaxEventCount"], 200, 10, 2000),
            OutputEventLines = Bounded(section["OutputEventLines"], 500, 1, 1_000_000),
            TeardownMilliseconds = Bounded(section["TeardownMilliseconds"], 3000, 100, 30000),
            DrainMilliseconds = Bounded(section["DrainMilliseconds"], 2000, 100, 30000),
            ReapHardCapMilliseconds = Bounded(section["ReapHardCapMilliseconds"], 15000, 1000, 120000)
        };
    }

    private static int Bounded(string text, int fallback, int min, int max) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : fallback;

    /// <summary>
    /// Absolute path to the dotnet host. A bare command name is resolved against PATH (and
    /// DOTNET_ROOT) once at load; relative paths with a separator are rejected.
    /// </summary>
    internal static string ResolveAbsoluteDotnet(string configured)
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        var fallback = string.IsNullOrWhiteSpace(dotnetRoot) ? "dotnet" : Path.Combine(dotnetRoot, "dotnet");
        var name = string.IsNullOrWhiteSpace(configured) ? fallback : configured.Trim();
        if (Path.IsPathRooted(name))
        {
            return File.Exists(name)
                ? Path.GetFullPath(name)
                : throw new InvalidOperationException("Studio:Backtests:DotnetPath does not exist.");
        }
        if (name.Contains('/') || name.Contains('\\'))
        {
            throw new InvalidOperationException(
                "Studio:Backtests:DotnetPath must be an absolute path or a PATH command name.");
        }
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            var underRoot = Path.Combine(dotnetRoot, name);
            if (File.Exists(underRoot))
            {
                return Path.GetFullPath(underRoot);
            }
        }
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }
        throw new InvalidOperationException("Studio:Backtests:DotnetPath could not be resolved on PATH.");
    }
}

/// <summary>API payload for POST /api/backtests. Unknown JSON properties are rejected.</summary>
public sealed class BacktestSettings
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Unknown { get; set; } = new(StringComparer.Ordinal);

    public string Strategy { get; set; } = string.Empty;
    public ChartCaptureSettings? CaptureCharts { get; set; }
    public string Dataset { get; set; } = BacktestValidation.LocalDataset;
    public string[] Symbols { get; set; } = Array.Empty<string>();
    public string Resolution { get; set; } = string.Empty;
    public string StartDate { get; set; } = string.Empty;
    public string EndDate { get; set; } = string.Empty;
    /// <summary>Null/omitted means no wl-cash override; the engine's strategy default applies.</summary>
    public decimal? StartingCapital { get; set; }
    /// <summary>Null/omitted means no wl-margin-factor override; the engine's strategy default applies.</summary>
    public decimal? MarginFactor { get; set; }
    public string Sizer { get; set; } = string.Empty;
    /// <summary>Explicit opt-in for the wl-sizer/wl-sizer-amount pair; null means no sizer key is sent.</summary>
    public decimal? SizerAmount { get; set; }
    /// <summary>Flat fee per order in account currency (ConstantFeeModel); not a per-share rate.
    /// Null/omitted means no wl-commission override.</summary>
    public decimal? CommissionPerShare { get; set; }
    /// <summary>Null/omitted means no wl-slippage override.</summary>
    public decimal? SlippagePercent { get; set; }
    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.Ordinal);
}

public sealed class ChartCaptureSettings
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Unknown { get; set; } = new(StringComparer.Ordinal);

    public bool Enabled { get; set; }
    public string[] Symbols { get; set; } = Array.Empty<string>();
    public string[] Indicators { get; set; } = Array.Empty<string>();
}

public sealed record ValidationError(string Field, string Message);

/// <summary>
/// Boundary validation. A setting the strategy cannot apply must equal its declared fixed value
/// exactly (typed comparison); otherwise the request is rejected instead of being silently ignored.
/// The actual planned override pair is validated before a run is allocated.
/// </summary>
public static class BacktestValidation
{
    public const string LocalDataset = "local-lean";
    public const string RequiresOverrides = "requires Studio overrides (P5-G)";
    public const int MaxParameterText = 64;
    public const int MaxParameterCount = 64;
    public const int MaxDecimalScale = 6;
    public const decimal MaxMarginFactor = 50m;

    public static readonly string[] Resolutions = { "Tick", "Second", "Minute", "Hour", "Daily" };
    public static readonly string[] Sizers = { "Quantity", "FixedValue", "PercentEquity", "MaxRiskPercent" };
    public static readonly string[] ChartIndicators = { "SMA", "EMA", "BB", "RSI", "MACD", "ATR" };

    internal static readonly Regex SymbolPattern = new("^[A-Za-z][A-Za-z0-9._-]{0,19}$", RegexOptions.Compiled);

    /// <summary>Exact ticker grammar accepted by the engine's wl-symbols parser (uppercase, ≤16).</summary>
    internal static readonly Regex EngineSymbolPattern = new("^[A-Z0-9][A-Z0-9.\\-]{0,15}$", RegexOptions.Compiled);

    internal static bool IsEngineSymbol(string symbol) =>
        symbol != null && EngineSymbolPattern.IsMatch(symbol)
        && !symbol.Split('.').Any(part => part.Length == 0 || part.All(character => !char.IsAsciiLetterOrDigit(character)));

    /// <summary>
    /// The form a symbol is checked and sent in: trimmed and upper-cased, the way the run treats
    /// its own symbols (the engine's parsers trim and expect uppercase tickers). Chart capture
    /// normalizes before checking so a lower-case ticker the run trades (spy) is captured as SPY.
    /// </summary>
    internal static string NormalizeEngineSymbol(string symbol) =>
        (symbol ?? string.Empty).Trim().ToUpperInvariant();

    /// <summary>
    /// Studio accepts only values it can round-trip through the manifest and the engine without
    /// losing precision; sub-rounding decimals are rejected instead of being silently ignored.
    /// Trailing zeros do not count against the scale (1.0000000 == 1).
    /// </summary>
    internal static bool HasStudioScale(decimal value)
    {
        var unscaled = decimal.GetBits(value);
        var scale = (unscaled[3] >> 16) & 0x7f;
        if (scale <= MaxDecimalScale) return true;
        // Strip trailing zeros: 1.0000000 has scale 7 but no lost precision.
        var text = value.ToString(CultureInfo.InvariantCulture);
        var fraction = text.Contains('.') ? text[(text.IndexOf('.') + 1)..] : string.Empty;
        return fraction.TrimEnd('0').Length <= MaxDecimalScale;
    }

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
            errors.Add(new ValidationError(SafeField(name), "Unrecognized setting."));
        }
        if (settings.CaptureCharts is { } chartCapture)
        {
            foreach (var name in chartCapture.Unknown?.Keys.AsEnumerable() ?? Enumerable.Empty<string>())
                errors.Add(new ValidationError("captureCharts", "Unrecognized chart-capture setting."));
            if (chartCapture.Enabled)
            {
                if (descriptor == null)
                    errors.Add(new ValidationError("captureCharts", "Chart capture requires a catalog-verified WLStrategyBase strategy."));
                // Capture checks symbols the way the run does: trimmed and upper-cased first, so a
                // lower-case ticker the run trades (spy) is captured as SPY. The normalized form is
                // stored back on the request, so what the manifest records and what is sent to the
                // engine (whose chart parser expects uppercase) is exactly what was checked.
                if (chartCapture.Symbols != null)
                {
                    chartCapture.Symbols = chartCapture.Symbols.Select(NormalizeEngineSymbol).ToArray();
                }
                var chartSymbols = chartCapture.Symbols ?? Array.Empty<string>();
                if (chartSymbols.Length is < 1 or > 8 || chartSymbols.Any(symbol => !IsEngineSymbol(symbol)))
                    errors.Add(new ValidationError("captureCharts.symbols", "Use 1 to 8 US equity tickers accepted by the engine (case is normalized)."));
                else if (chartSymbols.Distinct(StringComparer.Ordinal).Count() != chartSymbols.Length)
                    errors.Add(new ValidationError("captureCharts.symbols", "Duplicate chart symbols are not allowed."));
                var chartIndicators = chartCapture.Indicators ?? Array.Empty<string>();
                if (chartIndicators.Length > ChartIndicators.Length
                    || chartIndicators.Any(name => !ChartIndicators.Contains(name, StringComparer.Ordinal)))
                    errors.Add(new ValidationError("captureCharts.indicators", "Indicators must be selected from SMA, EMA, BB, RSI, MACD, ATR."));
                else if (chartIndicators.Distinct(StringComparer.Ordinal).Count() != chartIndicators.Length)
                    errors.Add(new ValidationError("captureCharts.indicators", "Duplicate chart indicators are not allowed."));
            }
            else if ((chartCapture.Symbols?.Length ?? 0) != 0 || (chartCapture.Indicators?.Length ?? 0) != 0)
                errors.Add(new ValidationError("captureCharts", "Disabled chart capture cannot include symbols or indicators."));
        }
        if ((settings.Parameters?.Count ?? 0) > MaxParameterCount)
        {
            errors.Add(new ValidationError("parameters", $"At most {MaxParameterCount} parameters are allowed."));
        }

        if (string.IsNullOrWhiteSpace(settings.Strategy))
        {
            errors.Add(new ValidationError("strategy", "A strategy type name is required."));
        }
        else if (descriptor == null)
        {
            errors.Add(new ValidationError("strategy", "Not a supported strategy in the configured build."));
        }

        if (!string.Equals(settings.Dataset, LocalDataset, StringComparison.Ordinal))
        {
            errors.Add(new ValidationError("dataset", $"Only the '{LocalDataset}' local Lean dataset is supported."));
        }

        var symbolsOptional = IsUnpublishedNonApplicable(descriptor, SettingKeys.Symbols);
        var resolutionOptional = IsUnpublishedNonApplicable(descriptor, SettingKeys.Resolution);
        var sizerOptional = IsUnpublishedNonApplicable(descriptor, SettingKeys.Sizer);

        var resolution = settings.Resolution ?? string.Empty;
        var resolutionValid = Resolutions.Contains(resolution, StringComparer.Ordinal);
        if (!resolutionValid && !(resolutionOptional && string.IsNullOrEmpty(resolution)))
        {
            errors.Add(new ValidationError("resolution", "Unsupported resolution."));
        }

        var symbols = settings.Symbols ?? Array.Empty<string>();
        var symbolsValid = false;
        if (symbols.Length == 0)
        {
            if (!symbolsOptional)
            {
                errors.Add(new ValidationError("symbols", "Between 1 and 20 symbols are required."));
            }
        }
        else if (symbols.Length > 20)
        {
            errors.Add(new ValidationError("symbols", "Between 1 and 20 symbols are required."));
        }
        else if (symbols.Any(symbol => symbol == null || !SymbolPattern.IsMatch(symbol)))
        {
            errors.Add(new ValidationError("symbols", "Invalid symbol list."));
        }
        else if (symbols.Select(symbol => symbol.ToUpperInvariant()).Distinct(StringComparer.Ordinal).Count() != symbols.Length)
        {
            errors.Add(new ValidationError("symbols", "Duplicate symbols are not allowed."));
        }
        else
        {
            symbolsValid = true;
        }

        // Blank dates are omissions (engine default), not malformed dates.
        DateOnly? start = null;
        DateOnly? end = null;
        if (!string.IsNullOrWhiteSpace(settings.StartDate))
        {
            start = ParseDate(settings.StartDate);
            if (start == null) errors.Add(new ValidationError("startDate", "Expected yyyy-MM-dd."));
            else if (start.Value < new DateOnly(1900, 1, 1))
                errors.Add(new ValidationError("startDate", "StartDate must not be before 1900-01-01."));
            else if (start.Value > AlgorithmToday())
                errors.Add(new ValidationError("startDate", "StartDate must not be in the future."));
        }
        if (!string.IsNullOrWhiteSpace(settings.EndDate))
        {
            end = ParseDate(settings.EndDate);
            if (end == null) errors.Add(new ValidationError("endDate", "Expected yyyy-MM-dd."));
            else if (end.Value > AlgorithmYesterday())
                errors.Add(new ValidationError("endDate", "EndDate must not be in the future."));
        }

        if (settings.StartingCapital is { } cash)
        {
            if (cash < 1m || cash > 1_000_000_000m)
                errors.Add(new ValidationError("startingCapital", "Starting capital must be between 1 and 1000000000."));
            else if (!HasStudioScale(cash))
                errors.Add(new ValidationError("startingCapital", $"Starting capital has more than {MaxDecimalScale} decimal places."));
        }
        // P5-G / WLPortfolioRules require at least 1x when a margin override is supplied.
        if (settings.MarginFactor is { } margin)
        {
            if (margin < 1m || margin > MaxMarginFactor)
                errors.Add(new ValidationError("marginFactor", $"Margin factor must be between 1 and {MaxMarginFactor}."));
            else if (!HasStudioScale(margin))
                errors.Add(new ValidationError("marginFactor", $"Margin factor has more than {MaxDecimalScale} decimal places."));
        }
        if (!(sizerOptional && string.IsNullOrEmpty(settings.Sizer))
            && !Sizers.Contains(settings.Sizer ?? string.Empty, StringComparer.Ordinal))
        {
            errors.Add(new ValidationError("sizer", "Unsupported position sizer."));
        }
        if (settings.CommissionPerShare is { } commission)
        {
            if (commission < 0m || commission > 100m)
                errors.Add(new ValidationError("commissionPerShare", "Commission per order must be between 0 and 100."));
            else if (!HasStudioScale(commission))
                errors.Add(new ValidationError("commissionPerShare",
                    $"Commission per order has more than {MaxDecimalScale} decimal places."));
        }
        if (settings.SlippagePercent is { } slippage)
        {
            if (slippage < 0m || slippage > 10m)
                errors.Add(new ValidationError("slippagePercent", "Slippage percent must be between 0 and 10."));
            else if (!HasStudioScale(slippage))
                errors.Add(new ValidationError("slippagePercent", $"Slippage percent has more than {MaxDecimalScale} decimal places."));
        }
        if (settings.SizerAmount.HasValue)
        {
            if (settings.SizerAmount.Value < 0m || settings.SizerAmount.Value > 1_000_000_000m)
                errors.Add(new ValidationError("sizerAmount", "Sizer amount must be between 0 and 1000000000."));
            else if (!HasStudioScale(settings.SizerAmount.Value))
                errors.Add(new ValidationError("sizerAmount", $"Sizer amount has more than {MaxDecimalScale} decimal places."));
        }

        DateOnly? effectiveStart = null;
        DateOnly? effectiveEnd = null;
        if (descriptor != null)
        {
            if (!descriptor.Runnable)
            {
                errors.Add(new ValidationError("strategy",
                    $"{descriptor.DisplayName} cannot run: {descriptor.RunnableReason ?? StrategyCatalog.PreP5GReason}"));
            }
            else
            {
                CheckCapabilities(descriptor, settings, symbolsValid, errors);
                var window = ResolveEffectiveWindow(descriptor, start, end);
                effectiveStart = window.Start;
                effectiveEnd = window.End;
                CheckPlannedRange(descriptor, settings, window, errors);
            }
            CheckParameters(descriptor, settings, errors);
        }
        else
        {
            effectiveStart = start;
            effectiveEnd = end;
            if (effectiveStart != null && effectiveEnd != null && effectiveStart > effectiveEnd)
            {
                errors.Add(new ValidationError("dateRange", "startDate must not be after endDate."));
            }
        }

        // Local-data gate when the effective window is known and the request carries a checkable
        // universe/resolution (unpublished symbols/resolution skip the gate — known limit).
        if (errors.Count == 0 && effectiveStart != null && effectiveEnd != null && symbolsValid && resolutionValid)
        {
            foreach (var symbol in symbols)
            {
                var check = LocalDataCatalog.Check(resolver, symbol, resolution, effectiveStart.Value, effectiveEnd.Value);
                if (!check.DataFound)
                {
                    errors.Add(new ValidationError("symbols", check.Reason ?? "Local data could not be established."));
                }
            }
        }
        return errors;
    }

    /// <summary>
    /// One place for the planned Studio window: request value, otherwise the published FixedValue.
    /// A blank request is an omission, not a missing side of the window.
    /// </summary>
    internal static (DateOnly? Start, DateOnly? End, DateOnly? PublishedStart, DateOnly? PublishedEnd)
        ResolveEffectiveWindow(StrategyDescriptor descriptor, DateOnly? requestedStart, DateOnly? requestedEnd)
    {
        var publishedStart = ParseFixedDate(descriptor?.Capabilities
            .FirstOrDefault(item => item.Key == SettingKeys.Start)?.FixedValue);
        var publishedEnd = ParseFixedDate(descriptor?.Capabilities
            .FirstOrDefault(item => item.Key == SettingKeys.End)?.FixedValue);
        return (requestedStart ?? publishedStart, requestedEnd ?? publishedEnd, publishedStart, publishedEnd);
    }

    /// <summary>
    /// Shorten-only window before allocate: effective start/end (request else published), start &lt; end,
    /// start ≥ published start, end ≤ published end. Margin standalone check stays here.
    /// </summary>
    private static void CheckPlannedRange(StrategyDescriptor descriptor, BacktestSettings settings,
        (DateOnly? Start, DateOnly? End, DateOnly? PublishedStart, DateOnly? PublishedEnd) window,
        List<ValidationError> errors)
    {
        if (descriptor.StandaloneMarginFactor is { } standalone
            && settings.MarginFactor is { } requestedMargin
            && requestedMargin != standalone)
        {
            errors.Add(new ValidationError("marginFactor",
                $"{descriptor.DisplayName} is admitted with a standalone margin factor of {standalone}; the requested margin conflicts."));
        }

        var (effectiveStart, effectiveEnd, publishedStart, publishedEnd) = window;
        if (effectiveStart == null || effectiveEnd == null)
        {
            return; // No known window (e.g. unpublished dates with blanks); Lean owns the range.
        }

        // Engine ValidateEffectiveWindow only shapes the range when an override is supplied.
        // An unchanged published job window (including same-day ScoreCard) is left to Lean.
        var startText = settings.StartDate;
        var endText = settings.EndDate;
        var startOverridden = !string.IsNullOrWhiteSpace(startText)
            && (publishedStart == null || ParseDate(startText) != publishedStart);
        var endOverridden = !string.IsNullOrWhiteSpace(endText)
            && (publishedEnd == null || ParseDate(endText) != publishedEnd);
        if (!startOverridden && !endOverridden)
        {
            return;
        }

        if (effectiveStart >= effectiveEnd)
        {
            errors.Add(new ValidationError("dateRange",
                "The effective date range must be strictly increasing (startDate < endDate)."));
        }
        else
        {
            var span = effectiveEnd.Value.ToDateTime(TimeOnly.MinValue)
                - effectiveStart.Value.ToDateTime(TimeOnly.MinValue);
            if (span.Days > 20000)
            {
                errors.Add(new ValidationError("dateRange", "A run cannot span more than 20000 days."));
            }
        }
        // Shorten-only against the published job window (engine ValidateEffectiveWindow).
        if (publishedStart != null && effectiveStart < publishedStart)
        {
            errors.Add(new ValidationError("startDate",
                $"StartDate cannot be before the strategy's published start {publishedStart:yyyy-MM-dd}."));
        }
        if (publishedEnd != null && effectiveEnd > publishedEnd)
        {
            errors.Add(new ValidationError("endDate",
                $"EndDate cannot extend past the strategy's published end {publishedEnd:yyyy-MM-dd}."));
        }
        if (publishedEnd != null && effectiveStart > publishedEnd)
        {
            errors.Add(new ValidationError("startDate",
                $"StartDate cannot be after the strategy's published end {publishedEnd:yyyy-MM-dd}."));
        }
    }

    private static void CheckParameters(StrategyDescriptor descriptor, BacktestSettings settings,
        List<ValidationError> errors)
    {
        // Case-colliding declarations block a built-in run (its metadata cannot tell them
        // apart). Workspace parameters come from the source scan, which already lists
        // case-differing names as separate not-editable rows — the engine treats them as
        // distinct parameters, so they never block a run.
        if (!descriptor.ParametersFromSourceScan
            && descriptor.Parameters.Select(parameter => parameter.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()
            != descriptor.Parameters.Count)
        {
            errors.Add(new ValidationError("strategy", "Parameter declarations have case-colliding names."));
        }
        foreach (var (name, value) in settings.Parameters ?? new Dictionary<string, string>(StringComparer.Ordinal))
        {
            if (string.Equals(name, SettingKeys.ScoreCard, StringComparison.OrdinalIgnoreCase))
            {
                // Reserved: Studio sends this key itself with every workspace run, so a request's
                // own parameters can never set it (a strategy knob of this name would otherwise
                // reach the engine's parameter map and decide the switch).
                errors.Add(new ValidationError("parameters",
                    $"Parameter '{SettingKeys.ScoreCard}' is reserved by Studio and cannot be set."));
                continue;
            }
            var known = descriptor.Parameters.FirstOrDefault(parameter =>
                string.Equals(parameter.Name, name, StringComparison.Ordinal));
            if (known == null)
            {
                errors.Add(new ValidationError("parameters", "Unknown parameter for this strategy."));
                continue;
            }
            if (!known.Applicable)
            {
                errors.Add(new ValidationError("parameters",
                    $"'{known.Name}' is not applied by {descriptor.DisplayName}; {RequiresOverrides}"));
                continue;
            }
            if (!TryParseEngineValue(known.Type, value, out var numeric))
            {
                errors.Add(new ValidationError("parameters", known.Type == "int"
                    ? $"Parameter '{known.Name}' must be an integer."
                    : $"Parameter '{known.Name}' must be a valid {known.Type}."));
                continue;
            }
            if (known.Min != null && known.Max != null && (numeric < known.Min || numeric > known.Max))
            {
                errors.Add(new ValidationError("parameters",
                    $"Parameter '{known.Name}' must be between {known.Min} and {known.Max}."));
            }
        }
    }

    /// <summary>
    /// Mirrors Lean's <c>Convert.ChangeType(text, T, InvariantCulture)</c> in WLStrategyBase: the same
    /// parser and number styles as the engine, applied to the original text that is passed through.
    /// </summary>
    public static bool TryParseEngineValue(string type, string text, out decimal numeric)
    {
        numeric = 0m;
        if (text == null || text.Length > MaxParameterText)
        {
            return false;
        }
        switch (type)
        {
            case "int":
                if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)) return false;
                numeric = integer;
                return true;
            case "decimal":
                return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out numeric);
            case "double":
                if (!double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands,
                        CultureInfo.InvariantCulture, out var real) || !double.IsFinite(real)
                    || Math.Abs(real) > 7.9e27)
                {
                    return false;
                }
                numeric = (decimal)real;
                return true;
            default:
                return false;
        }
    }

    private static void CheckCapabilities(StrategyDescriptor descriptor, BacktestSettings settings,
        bool symbolsValid, List<ValidationError> errors)
    {
        var declared = descriptor.Capabilities.Where(capability => capability.Applicable)
            .Select(capability => capability.Key).ToHashSet(StringComparer.Ordinal);

        // Presence is explicit: an amount without a declared sizer capability is rejected, and a
        // declared sizer without an amount is "use the strategy's behavior" (no pair is sent).
        if (settings.SizerAmount.HasValue && !declared.Contains(SettingKeys.Sizer))
        {
            errors.Add(new ValidationError("sizerAmount",
                $"{descriptor.DisplayName} does not declare the sizer capability; {RequiresOverrides}"));
        }
        // A changed sizer is only meaningful as a complete pair: reject a blank amount.
        var sizerCap = descriptor.Capabilities.FirstOrDefault(item => item.Key == SettingKeys.Sizer);
        if (sizerCap?.Applicable == true && sizerCap.FixedValue is string defaultSizer
            && !string.Equals(settings.Sizer ?? string.Empty, defaultSizer, StringComparison.Ordinal)
            && settings.SizerAmount == null)
        {
            errors.Add(new ValidationError("sizerAmount",
                "A changed position sizer requires an explicit sizer amount."));
        }
        if (declared.Contains(SettingKeys.Symbols) && symbolsValid
            && settings.Symbols.Any(symbol => !IsEngineSymbol((symbol ?? string.Empty).ToUpperInvariant())))
        {
            errors.Add(new ValidationError("symbols", "Declared wl-symbols requires uppercase engine tickers."));
        }

        foreach (var capability in descriptor.Capabilities)
        {
            if (capability.Applicable)
            {
                continue;
            }
            // An unknown (unpublished) capability imposes no equality constraint; Lean is authoritative.
            if (capability.FixedValue == null)
            {
                continue;
            }
            var fixedValue = capability.FixedValue;
            bool equal;
            switch (capability.Key)
            {
                case SettingKeys.Symbols:
                    if (!symbolsValid)
                    {
                        // Empty vs a published fixed universe must still fail equality; a malformed
                        // non-empty list already has its own field error.
                        if ((settings.Symbols?.Length ?? 0) != 0)
                        {
                            continue;
                        }
                        equal = false;
                        break;
                    }
                    // A fixed universe is a set; the opt-in wl-symbols override is order-sensitive
                    // and is validated when the pair is planned (PassedParameters uses ordered equality).
                    equal = SymbolSet(settings.Symbols).SetEquals(SymbolSet(fixedValue.Split(',')));
                    break;
                case SettingKeys.Resolution:
                    equal = string.Equals(settings.Resolution, fixedValue, StringComparison.Ordinal);
                    break;
                case SettingKeys.Start:
                    equal = string.Equals(settings.StartDate, fixedValue, StringComparison.Ordinal);
                    break;
                case SettingKeys.End:
                    equal = string.Equals(settings.EndDate, fixedValue, StringComparison.Ordinal);
                    break;
                case SettingKeys.Sizer:
                    equal = string.Equals(settings.Sizer, fixedValue, StringComparison.Ordinal);
                    break;
                case SettingKeys.Cash:
                    equal = settings.StartingCapital is { } cash && DecimalEquals(cash, fixedValue);
                    break;
                case SettingKeys.Margin:
                    equal = settings.MarginFactor is { } margin && DecimalEquals(margin, fixedValue);
                    break;
                case SettingKeys.Commission:
                    equal = settings.CommissionPerShare is { } commission
                        && DecimalEquals(commission, fixedValue);
                    break;
                case SettingKeys.Slippage:
                    equal = settings.SlippagePercent is { } slippage && DecimalEquals(slippage, fixedValue);
                    break;
                default:
                    equal = false;
                    break;
            }
            if (!equal)
            {
                errors.Add(new ValidationError(FieldFor(capability.Key),
                    $"not applied by {descriptor.DisplayName}; {RequiresOverrides}"));
            }
        }
    }

    public static string FieldFor(string key) => key switch
    {
        SettingKeys.Symbols => "symbols",
        SettingKeys.Resolution => "resolution",
        SettingKeys.Start => "startDate",
        SettingKeys.End => "endDate",
        SettingKeys.Cash => "startingCapital",
        SettingKeys.Margin => "marginFactor",
        SettingKeys.Sizer => "sizer",
        SettingKeys.SizerAmount => "sizerAmount",
        SettingKeys.Commission => "commissionPerShare",
        SettingKeys.Slippage => "slippagePercent",
        _ => "settings"
    };

    /// <summary>
    /// The exact wl-* parameter set for one run. A declared key is sent only when its requested
    /// value differs from the strategy's published default, so an unchanged request keeps the
    /// engine's no-override behaviour. The sizer pair is sent together, and only on explicit opt-in.
    /// <paramref name="workspaceRun"/> adds the reserved ScoreCard switch every workspace run
    /// carries; built-in runs leave it out.
    /// </summary>
    public static Dictionary<string, string> PassedParameters(BacktestSettings settings, StrategyDescriptor descriptor,
        bool workspaceRun = false)
    {
        var passed = new Dictionary<string, string>(StringComparer.Ordinal);
        if (settings == null || descriptor == null)
        {
            return passed;
        }
        foreach (var capability in descriptor.Capabilities.Where(item => item.Applicable))
        {
            var published = capability.FixedValue;
            switch (capability.Key)
            {
                case SettingKeys.Start:
                    if (!string.IsNullOrWhiteSpace(settings.StartDate)
                        && !string.Equals(settings.StartDate, published ?? string.Empty, StringComparison.Ordinal))
                        passed[SettingKeys.Start] = settings.StartDate;
                    break;
                case SettingKeys.End:
                    if (!string.IsNullOrWhiteSpace(settings.EndDate)
                        && !string.Equals(settings.EndDate, published ?? string.Empty, StringComparison.Ordinal))
                        passed[SettingKeys.End] = settings.EndDate;
                    break;
                case SettingKeys.Cash:
                    if (settings.StartingCapital is { } cash
                        && (published == null || !DecimalEquals(cash, published)))
                        passed[SettingKeys.Cash] = cash.ToString(CultureInfo.InvariantCulture);
                    break;
                case SettingKeys.Margin:
                    if (settings.MarginFactor is { } margin
                        && (published == null || !DecimalEquals(margin, published)))
                        passed[SettingKeys.Margin] = margin.ToString(CultureInfo.InvariantCulture);
                    break;
                case SettingKeys.Commission:
                    if (settings.CommissionPerShare is { } commission
                        && (published == null || !DecimalEquals(commission, published)))
                        passed[SettingKeys.Commission] = commission.ToString(CultureInfo.InvariantCulture);
                    break;
                case SettingKeys.Slippage:
                    if (settings.SlippagePercent is { } slippage
                        && (published == null || !DecimalEquals(slippage, published)))
                        passed[SettingKeys.Slippage] =
                            (slippage / 100m).ToString(CultureInfo.InvariantCulture);
                    break;
                case SettingKeys.Symbols:
                    var symbols = settings.Symbols ?? Array.Empty<string>();
                    if (symbols.Length != 0 && !OrderedEquals(symbols, published ?? string.Empty))
                    {
                        passed[SettingKeys.Symbols] =
                            string.Join(",", symbols.Select(symbol => symbol.ToUpperInvariant()));
                    }
                    break;
                case SettingKeys.Sizer:
                case SettingKeys.SizerAmount:
                    // The pair is emitted once, from either capability, and only on explicit opt-in.
                    if (settings.SizerAmount.HasValue && !passed.ContainsKey(SettingKeys.Sizer))
                    {
                        passed[SettingKeys.Sizer] = settings.Sizer;
                        passed[SettingKeys.SizerAmount] =
                            settings.SizerAmount.Value.ToString(CultureInfo.InvariantCulture);
                    }
                    break;
            }
        }
        if (settings.CaptureCharts is { Enabled: true } capture)
        {
            passed["wl-charts"] = "true";
            // The engine's chart parser expects uppercase tickers; send the normalized form
            // admission checked (Validate stores it back on the request, so this is idempotent).
            passed["wl-charts-symbols"] = string.Join(",",
                (capture.Symbols ?? Array.Empty<string>()).Select(NormalizeEngineSymbol));
            if (capture.Indicators.Length > 0)
                passed["wl-charts-indicators"] = string.Join(",", capture.Indicators);
            // The engine's own limits are too small for a real capture: state ours, sized from the
            // indicators and symbols asked for, so the artifact covers the whole bar range.
            foreach (var (key, value) in ChartCaptureBudget.Parameters(capture.Symbols.Length, capture.Indicators))
                passed[key] = value;
        }
        if (workspaceRun)
        {
            // A normal workspace run must show results: the engine turns the opt-in ScoreCard on
            // with default options after Initialize unless the strategy enabled it itself. The key
            // is reserved (CheckParameters refuses a request-supplied value), and built-in runs
            // through POST /api/backtests stay exactly as they are.
            passed[SettingKeys.ScoreCard] = "true";
        }
        return passed;
    }

    private static bool OrderedEquals(IEnumerable<string> symbols, string fixedText)
    {
        var fixedParts = fixedText.Split(',');
        var list = symbols as IList<string> ?? symbols.ToArray();
        return list.Count == fixedParts.Length
            && !list.Where((symbol, index) => !string.Equals(symbol, fixedParts[index], StringComparison.OrdinalIgnoreCase)).Any();
    }

    /// <summary>Exact typed equality: decimal equality ignores scale only (1.0 == 1), never rounds.</summary>
    private static bool DecimalEquals(decimal requested, string fixedText) =>
        decimal.TryParse(fixedText, NumberStyles.Number, CultureInfo.InvariantCulture, out var fixedValue)
        && requested == fixedValue;

    private static HashSet<string> SymbolSet(IEnumerable<string> symbols) =>
        new((symbols ?? Array.Empty<string>()).Where(symbol => !string.IsNullOrEmpty(symbol))
            .Select(symbol => symbol.Trim().ToUpperInvariant()), StringComparer.Ordinal);

    private static string SafeField(string name) =>
        name != null && Regex.IsMatch(name, "^[A-Za-z][A-Za-z0-9_-]{0,39}$") ? name : "request";

    private static DateOnly? ParseDate(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value : null;

    private static DateOnly? ParseFixedDate(string text) =>
        string.IsNullOrWhiteSpace(text) ? null : ParseDate(text);

    /// <summary>
    /// Non-applicable key with no published FixedValue: the form leaves it blank and the server
    /// does not require a dummy value (engine default applies).
    /// </summary>
    internal static bool IsUnpublishedNonApplicable(StrategyDescriptor descriptor, string key)
    {
        if (descriptor == null) return false;
        var capability = descriptor.Capabilities.FirstOrDefault(item => item.Key == key);
        return capability != null && !capability.Applicable && capability.FixedValue == null;
    }

    /// <summary>
    /// Yesterday in the Lean equity algorithm zone (America/New_York), matching
    /// <c>WLStrategyBase</c> StudioOverrides date parsing — not UTC yesterday.
    /// </summary>
    internal static DateOnly AlgorithmToday()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "Eastern Standard Time" : "America/New_York");
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone).Date);
    }

    internal static DateOnly AlgorithmYesterday() => AlgorithmToday().AddDays(-1);
}