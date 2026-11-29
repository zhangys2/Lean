using System.Globalization;
using System.Text.RegularExpressions;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>Browser-safe event: every string is an allowlisted code.</summary>
public sealed record RunEventView(
    long Sequence, DateTimeOffset AtUtc, string Phase, string Level, string Code,
    IReadOnlyDictionary<string, long> Counters);

/// <summary>
/// The only run shape that leaves the process (JSON and SSE). It is projected field by field from
/// a manifest, so free text in any manifest, including ones written by older Studio versions, is
/// replaced by an allowlisted code or "unavailable" and never returned.
/// </summary>
public sealed record RunView
{
    public const string Unavailable = "unavailable";
    public const string UnknownEvent = "unknown-event";

    private static readonly Regex IdPattern = new("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex TypeNamePattern = new("^[A-Za-z_][A-Za-z0-9_]{0,63}(\\.[A-Za-z_][A-Za-z0-9_]{0,63}){0,8}$", RegexOptions.Compiled);
    private static readonly Regex DatePattern = new("^[0-9]{4}-[0-9]{2}-[0-9]{2}$", RegexOptions.Compiled);
    private static readonly Regex DecimalPattern = new("^-?[0-9]{1,18}(\\.[0-9]{1,12})?$", RegexOptions.Compiled);
    private static readonly Regex ParameterNamePattern = new("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex ParameterValuePattern = new("^[-+]?[0-9][0-9,]{0,30}(\\.[0-9]{1,16})?([eE][-+]?[0-9]{1,3})?$", RegexOptions.Compiled);
    private static readonly Regex DigestPattern = new("^sha256:[0-9a-f]{64}$", RegexOptions.Compiled);
    private static readonly Regex RelativeAssemblyPattern = new("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}(/[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}){0,8}$", RegexOptions.Compiled);
    private static readonly Regex CounterPattern = new("^[a-z][a-z-]{0,31}$", RegexOptions.Compiled);

    private static readonly HashSet<string> Levels = new(StringComparer.Ordinal) { "info", "warning", "error" };
    private static readonly HashSet<string> Counters = new(StringComparer.Ordinal) { "lines", "bytes" };
    private static readonly HashSet<string> FixedPaths = new(StringComparer.Ordinal)
    {
        "config/lean.json", "stdout.log", "stderr.log"
    };

    /// <summary>Event codes the runner itself emits; anything else is reported as unknown-event.</summary>
    public static readonly HashSet<string> EventCodes = BuildEventCodes();

    public string Id { get; init; } = string.Empty;
    public string Status { get; init; } = Unavailable;
    public string Phase { get; init; } = Unavailable;
    public string Strategy { get; init; } = Unavailable;
    public string Dataset { get; init; } = Unavailable;
    public string[] Symbols { get; init; } = Array.Empty<string>();
    public string Resolution { get; init; } = Unavailable;
    public string StartDate { get; init; } = Unavailable;
    public string EndDate { get; init; } = Unavailable;
    public decimal StartingCapital { get; init; }
    public decimal MarginFactor { get; init; }
    public string Sizer { get; init; } = Unavailable;
    public decimal CommissionPerShare { get; init; }
    public decimal SlippagePercent { get; init; }
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>();
    public RequestedSettings Requested { get; init; }
    public EffectiveSettings Effective { get; init; }
    public string BuildAssembly { get; init; } = Unavailable;
    public string LaunchedAssembly { get; init; } = Unavailable;
    public string BuildDigest { get; init; } = Unavailable;
    public string SourceRevision { get; init; } = Unavailable;
    public string BuiltType { get; init; } = Unavailable;
    public string ConfigPath { get; init; } = string.Empty;
    public string StdoutPath { get; init; } = string.Empty;
    public string StderrPath { get; init; } = string.Empty;
    public string ResultId { get; init; } = string.Empty;
    public string ResultUrl { get; init; } = string.Empty;
    public string FailureCode { get; init; } = FailureCodes.UnknownError;
    public string FailureReason { get; init; } = FailureCodes.UnknownError;
    public int? ExitCode { get; init; }
    public long LastEventSequence { get; init; }
    public long EventsDropped { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset UpdatedUtc { get; init; }
    public DateTimeOffset? StartedUtc { get; init; }
    public DateTimeOffset? CompletedUtc { get; init; }
    public IReadOnlyList<RunEventView> Events { get; init; } = Array.Empty<RunEventView>();

    public static bool IsValidId(string id) =>
        id != null && IdPattern.IsMatch(id);

    public static RunView From(RunManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var id = IsValidId(manifest.Id) ? manifest.Id : Unavailable;
        var status = OneOf(manifest.Status, RunStatus.All);
        var code = SafeFailureCode(manifest.FailureCode);
        var resultId = status == RunStatus.Completed && string.Equals(manifest.ResultId, id, StringComparison.Ordinal)
            ? id : string.Empty;
        return new RunView
        {
            Id = id,
            Status = status,
            Phase = OneOf(manifest.Phase, RunStatus.All),
            Strategy = TypeName(manifest.Strategy),
            Dataset = manifest.Dataset == BacktestValidation.LocalDataset ? manifest.Dataset : Unavailable,
            Symbols = SafeSymbols(manifest.Symbols),
            Resolution = OneOf(manifest.Resolution, BacktestValidation.Resolutions),
            StartDate = Date(manifest.StartDate),
            EndDate = Date(manifest.EndDate),
            StartingCapital = manifest.StartingCapital,
            MarginFactor = manifest.MarginFactor,
            Sizer = OneOf(manifest.Sizer, BacktestValidation.Sizers),
            CommissionPerShare = manifest.CommissionPerShare,
            SlippagePercent = manifest.SlippagePercent,
            Parameters = SafeParameters(manifest.Parameters),
            Requested = SafeRequested(manifest.Requested),
            Effective = SafeEffective(manifest.Effective),
            BuildAssembly = RelativeAssembly(manifest.BuildAssembly),
            LaunchedAssembly = RelativeAssembly(manifest.LaunchedAssembly),
            BuildDigest = manifest.BuildDigest != null && DigestPattern.IsMatch(manifest.BuildDigest)
                ? manifest.BuildDigest : Unavailable,
            // Studio records no source revision; any stored value is not served.
            SourceRevision = Unavailable,
            BuiltType = TypeName(manifest.BuiltType),
            ConfigPath = FixedPath(manifest.ConfigPath),
            StdoutPath = FixedPath(manifest.StdoutPath),
            StderrPath = FixedPath(manifest.StderrPath),
            ResultId = resultId,
            ResultUrl = resultId.Length == 0 ? string.Empty : "/?result=" + resultId,
            FailureCode = code,
            FailureReason = code,
            ExitCode = manifest.ExitCode,
            LastEventSequence = Math.Max(0, manifest.LastEventSequence),
            EventsDropped = Math.Max(0, manifest.EventsDropped),
            CreatedUtc = manifest.CreatedUtc,
            UpdatedUtc = manifest.UpdatedUtc,
            StartedUtc = manifest.StartedUtc,
            CompletedUtc = manifest.CompletedUtc,
            Events = (manifest.Events ?? new List<RunEvent>()).Where(item => item != null).Select(Event).ToArray()
        };
    }

    public static RunEventView Event(RunEvent item) => new(
        item.Sequence,
        item.AtUtc,
        OneOf(item.Phase, RunStatus.All),
        item.Level != null && Levels.Contains(item.Level) ? item.Level : "info",
        item.Code != null && EventCodes.Contains(item.Code) ? item.Code : UnknownEvent,
        (item.Counters ?? new Dictionary<string, long>())
            .Where(pair => pair.Key != null && Counters.Contains(pair.Key) && CounterPattern.IsMatch(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));

    /// <summary>Any stored failure text maps to an allowlisted code; unknown text becomes unknown-error.</summary>
    public static string SafeFailureCode(string text) =>
        text != null && FailureCodes.All.Contains(text, StringComparer.Ordinal) ? text : FailureCodes.UnknownError;

    private static HashSet<string> BuildEventCodes()
    {
        var codes = new HashSet<string>(StringComparer.Ordinal)
        {
            "run-queued", "run-starting", "process-started", "launcher-started", "run-finalizing",
            "timeout-teardown", "cancel-requested", "shutdown-requested", "run-interrupted", "run-completed",
            "output-progress", "descendants-killed", "events-dropped"
        };
        foreach (var code in FailureCodes.All)
        {
            codes.Add("run-" + code);
        }
        return codes;
    }

    private static string OneOf(string value, IEnumerable<string> allowed) =>
        value != null && allowed.Contains(value, StringComparer.Ordinal) ? value : Unavailable;

    private static string TypeName(string value) =>
        value != null && TypeNamePattern.IsMatch(value) ? value : Unavailable;

    private static string Date(string value) =>
        value != null && DatePattern.IsMatch(value)
        && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? value : Unavailable;

    private static string Number(string value) =>
        value != null && DecimalPattern.IsMatch(value) ? value : Unavailable;

    private static string RelativeAssembly(string value) =>
        value != null && RelativeAssemblyPattern.IsMatch(value) && !value.Contains("..", StringComparison.Ordinal)
            ? value : Unavailable;

    private static string FixedPath(string value) =>
        value != null && FixedPaths.Contains(value) ? value : string.Empty;

    private static string[] SafeSymbols(IEnumerable<string> symbols) =>
        (symbols ?? Array.Empty<string>())
            .Where(symbol => symbol != null && BacktestValidation.SymbolPattern.IsMatch(symbol))
            .Take(20).ToArray();

    private static string SymbolList(string value)
    {
        if (value == EffectiveSettings.UnknownValue || string.IsNullOrEmpty(value))
        {
            return EffectiveSettings.UnknownValue;
        }
        var parts = value.Split(',');
        return parts.Length <= 50 && parts.All(part => BacktestValidation.SymbolPattern.IsMatch(part))
            ? value : Unavailable;
    }

    private static IReadOnlyDictionary<string, string> SafeParameters(IReadOnlyDictionary<string, string> parameters) =>
        (parameters ?? new Dictionary<string, string>())
            .Where(pair => pair.Key != null && ParameterNamePattern.IsMatch(pair.Key)
                           && pair.Value != null && ParameterValuePattern.IsMatch(pair.Value))
            .Take(64)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    private static RequestedSettings SafeRequested(RequestedSettings requested)
    {
        if (requested == null)
        {
            return new RequestedSettings(Array.Empty<string>(), Unavailable, Unavailable, Unavailable, Unavailable,
                Unavailable, Unavailable, Unavailable, Unavailable, new Dictionary<string, string>());
        }
        return new RequestedSettings(
            SafeSymbols(requested.Symbols),
            OneOf(requested.Resolution, BacktestValidation.Resolutions),
            Date(requested.Start),
            Date(requested.End),
            Number(requested.Cash),
            Number(requested.Margin),
            OneOf(requested.Sizer, BacktestValidation.Sizers),
            Number(requested.Commission),
            Number(requested.Slippage),
            new Dictionary<string, string>(SafeParameters(requested.Parameters), StringComparer.Ordinal));
    }

    private static EffectiveSettings SafeEffective(EffectiveSettings effective)
    {
        if (effective == null)
        {
            return EffectiveSettings.Unknown();
        }
        string KnownOr(string value, Func<string, string> check) =>
            value == EffectiveSettings.UnknownValue ? value : check(value);
        return new EffectiveSettings(
            KnownOr(effective.Symbols, SymbolList),
            KnownOr(effective.Resolution, value => OneOf(value, BacktestValidation.Resolutions)),
            KnownOr(effective.Start, Date),
            KnownOr(effective.End, Date),
            KnownOr(effective.Cash, Number),
            KnownOr(effective.Margin, Number),
            KnownOr(effective.Sizer, value => OneOf(value, BacktestValidation.Sizers)),
            KnownOr(effective.Commission, Number),
            KnownOr(effective.Slippage, Number),
            KnownOr(effective.Source, value => value == "result" ? value : Unavailable),
            KnownOr(effective.TradedSymbols, SymbolList),
            KnownOr(effective.TradedSymbolsSource,
                value => value == EffectiveSettings.TradedSymbolsProvenance ? value : Unavailable));
    }
}
