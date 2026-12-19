using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>What the projection may vouch for: the current catalog and the configured build path.</summary>
public sealed record ProjectionContext(IReadOnlyDictionary<string, StrategyDescriptor> Strategies, string ConfiguredAssembly);

/// <summary>Browser-safe event: every string is an allowlisted code.</summary>
public sealed record RunEventView(
    long Sequence, DateTimeOffset AtUtc, string Phase, string Level, string Code,
    IReadOnlyDictionary<string, long> Counters)
{
    /// <summary>Bounded engine message; present only on a failed engine-error terminal frame.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string FailureDetail { get; init; }
}

/// <summary>
/// The only run shape that leaves the process (JSON and SSE). It is projected field by field from
/// a manifest. Shape checks alone are not trusted: type names must be catalog entries, artifact
/// paths must be exact known names, and the id and result link are those of the requested run.
/// A workspace run (a manifest with a valid workspace source record) is the exception: its type is
/// not a catalog entry and may share a name with one, so it is described from its own manifest
/// record and its own fixed build identity, never from the built-in of the same name.
/// Manifests from before <see cref="RunStore.CurrentSchema"/> are legacy: their identity,
/// settings and paths are reported unavailable; only enum-mapped status and codes survive.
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
    private static readonly Regex CounterPattern = new("^[a-z][a-z-]{0,31}$", RegexOptions.Compiled);

    private static readonly HashSet<string> Levels = new(StringComparer.Ordinal) { "info", "warning", "error" };
    private static readonly HashSet<string> Counters = new(StringComparer.Ordinal) { "lines", "bytes" };

    /// <summary>Event codes the runner itself emits; anything else is reported as unknown-event.</summary>
    public static readonly HashSet<string> EventCodes = BuildEventCodes();

    public const int Version = 2;

    public int ProjectionVersion { get; init; } = Version;
    public bool Legacy { get; init; }
    public string Id { get; init; } = string.Empty;
    public string Status { get; init; } = Unavailable;
    public string Phase { get; init; } = Unavailable;
    public string Strategy { get; init; } = Unavailable;
    public string Dataset { get; init; } = Unavailable;
    public string[] Symbols { get; init; } = Array.Empty<string>();
    public string Resolution { get; init; } = Unavailable;
    public string StartDate { get; init; } = Unavailable;
    public string EndDate { get; init; } = Unavailable;
    public decimal? StartingCapital { get; init; }
    public decimal? MarginFactor { get; init; }
    public string Sizer { get; init; } = Unavailable;
    public decimal? CommissionPerShare { get; init; }
    public decimal? SlippagePercent { get; init; }
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>();
    /// <summary>The exact wl-* parameters written to the run config; never the raw request.</summary>
    public IReadOnlyDictionary<string, string> PassedParameters { get; init; } = new Dictionary<string, string>();
    public string PassedProvenance { get; init; } = Unavailable;
    public RequestedSettings Requested { get; init; }
    public EffectiveSettings Effective { get; init; }
    public string BuildAssembly { get; init; } = Unavailable;
    public string LaunchedAssembly { get; init; } = Unavailable;
    public string BuildDigest { get; init; } = Unavailable;
    public string SourceRevision { get; init; } = Unavailable;
    public string BuiltType { get; init; } = Unavailable;
    /// <summary>The remembered-settings id of a workspace run's strategy; null when absent.</summary>
    public string StrategyId { get; init; }
    public string ConfigPath { get; init; } = string.Empty;
    public string StdoutPath { get; init; } = string.Empty;
    public string StderrPath { get; init; } = string.Empty;
    public string ResultId { get; init; } = string.Empty;
    public string ResultUrl { get; init; } = string.Empty;
    public string FailureCode { get; init; } = FailureCodes.UnknownError;
    public string FailureReason { get; init; } = FailureCodes.UnknownError;
    /// <summary>Bounded, scrubbed engine message; null unless the child failed with output.</summary>
    public string FailureDetail { get; init; }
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

    /// <summary>Test seam: invoked at the start of <see cref="From"/>; production never sets it.</summary>
    internal static Action<RunManifest> ProjectionProbe { get; set; }

    /// <summary>
    /// Fixed listing row when projecting a stored or active manifest throws. Keeps the id visible
    /// so the UI can still target cancel / detail; every other field is unavailable.
    /// </summary>
    public static RunView ProjectionFailed(string requestedId, bool terminal = false) => new()
    {
        Id = IsValidId(requestedId) ? requestedId : Unavailable,
        // A non-active run uses a terminal status so one frame ends the stream and the page stops
        // polling; the active run stays non-terminal so Cancel stays enabled.
        Status = terminal ? RunStatus.Failed : Unavailable,
        Phase = terminal ? RunStatus.Failed : Unavailable,
        Strategy = Unavailable,
        Dataset = Unavailable,
        Symbols = Array.Empty<string>(),
        Resolution = Unavailable,
        StartDate = Unavailable,
        EndDate = Unavailable,
        Sizer = Unavailable,
        PassedProvenance = Unavailable,
        Requested = new RequestedSettings(
            Array.Empty<string>(), Unavailable, Unavailable, Unavailable, Unavailable,
            Unavailable, Unavailable, Unavailable, Unavailable, Unavailable, new Dictionary<string, string>()),
        Effective = EffectiveSettings.Unknown(),
        BuildAssembly = Unavailable,
        LaunchedAssembly = Unavailable,
        BuildDigest = Unavailable,
        SourceRevision = Unavailable,
        BuiltType = Unavailable,
        FailureCode = FailureCodes.ProjectionFailed,
        FailureReason = FailureCodes.ProjectionFailed,
        Events = Array.Empty<RunEventView>()
    };

    public static RunView From(RunManifest manifest, string requestedId, ProjectionContext context, bool persistenceFault)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(context);
        ProjectionProbe?.Invoke(manifest);
        var id = IsValidId(requestedId) ? requestedId : Unavailable;
        var legacy = manifest.SchemaVersion < RunStore.CurrentSchema;
        var status = OneOf(manifest.Status, RunStatus.All);
        var code = SafeFailureCode(manifest.FailureCode);
        if (RunStatus.IsTerminal(status) && status != RunStatus.Completed && code == FailureCodes.None)
        {
            // A failure recorded only as text (older manifests) is an unknown error, not "none".
            code = FailureCodes.UnknownError;
        }
        var failureDetail = !legacy && !persistenceFault && status == RunStatus.Failed && code == FailureCodes.EngineError
                    ? FailureDiagnostic.Validate(manifest.FailureDetail)
                    : null;
        var events = (manifest.Events ?? new List<RunEvent>()).Where(item => item != null)
            .Select(item => Event(item, failureDetail));
        if (persistenceFault)
        {
            status = RunStatus.PersistenceFault;
            code = FailureCodes.PersistenceFault;
            events = events.Where(item => !RunStatus.IsTerminal(item.Phase));
        }
        var resultId = status == RunStatus.Completed && string.Equals(manifest.ResultId, id, StringComparison.Ordinal)
            && string.Equals(manifest.Id, id, StringComparison.Ordinal) ? id : string.Empty;
        var launchedName = "build/" + Path.GetFileName(context.ConfiguredAssembly ?? string.Empty);
        var workspaceBuildName = "build/" + WorkspaceBuildIdentity.AssemblyFileName;
        // A workspace run is described from its own manifest record, never from the built-in
        // catalog: its type is not a catalog entry and may share a name with one. A record that
        // is present but invalid is still a workspace run — it must not fall back to the
        // built-in catalog lookup of the same name; its identity and settings are reported
        // unavailable instead.
        var workspaceRecord = !legacy ? manifest.WorkspaceSource : null;
        var workspaceSource = workspaceRecord != null && WorkspaceSourceFacts.IsValid(workspaceRecord)
            ? workspaceRecord
            : null;
        var workspaceRun = workspaceRecord != null;
        // Symbols and parameters are vouched for only through the catalog entry that admitted the
        // run: its fixed universe and its declared parameter names.
        StrategyDescriptor descriptor = null;
        if (!workspaceRun && !legacy)
        {
            context.Strategies.TryGetValue(manifest.Strategy ?? string.Empty, out descriptor);
        }
        // The run view shows the catalog universe, not manifest text: symbols, traded symbols and
        // the wl-symbols passed value are projected only against the catalog fixed set.
        return new RunView
        {
            Legacy = legacy,
            Id = id,
            Status = status,
            Phase = persistenceFault ? RunStatus.PersistenceFault : OneOf(manifest.Phase, RunStatus.All),
            Strategy = legacy ? Unavailable
                : workspaceRun
                    ? workspaceSource != null ? TypeName(manifest.Strategy) : Unavailable
                    : CatalogType(manifest.Strategy, context),
            Dataset = !legacy && manifest.Dataset == BacktestValidation.LocalDataset ? manifest.Dataset : Unavailable,
            Symbols = workspaceRun
                ? workspaceSource != null ? SafeSymbols(manifest.Symbols) : Array.Empty<string>()
                : BoundSymbols(manifest.Symbols, descriptor),
            Resolution = legacy ? Unavailable : OneOf(manifest.Resolution, BacktestValidation.Resolutions),
            StartDate = legacy ? Unavailable : Date(manifest.StartDate),
            EndDate = legacy ? Unavailable : Date(manifest.EndDate),
            StartingCapital = legacy ? null : manifest.StartingCapital,
            MarginFactor = legacy ? null : manifest.MarginFactor,
            Sizer = legacy ? Unavailable : OneOf(manifest.Sizer, BacktestValidation.Sizers),
            CommissionPerShare = legacy ? null : manifest.CommissionPerShare,
            SlippagePercent = legacy ? null : manifest.SlippagePercent,
            Parameters = workspaceRun
                ? workspaceSource != null ? SafeParameters(manifest.Parameters) : new Dictionary<string, string>()
                : BoundParameters(manifest.Parameters, descriptor),
            PassedParameters = legacy || !string.Equals(manifest.PassedProvenance,
                SettingKeys.PassedProvenance, StringComparison.Ordinal)
                    ? new Dictionary<string, string>()
                    : workspaceRun && workspaceSource == null
                        ? new Dictionary<string, string>()
                        : SafePassed(manifest.PassedParameters, workspaceSource != null ? null : descriptor,
                            workspaceSource != null),
            PassedProvenance = !legacy && string.Equals(manifest.PassedProvenance,
                SettingKeys.PassedProvenance, StringComparison.Ordinal)
                    ? SettingKeys.PassedProvenance : Unavailable,
            Requested = legacy ? SafeRequested(null)
                : workspaceRun
                    ? workspaceSource != null ? SafeRequested(manifest.Requested) : SafeRequested(null)
                    : SafeRequested(manifest.Requested, descriptor),
            Effective = workspaceRun
                ? workspaceSource != null ? SafeEffective(manifest.Effective) : EffectiveSettings.Unknown()
                : descriptor == null ? EffectiveSettings.Unknown() : SafeEffective(manifest.Effective, descriptor),
            BuildAssembly = !legacy && (workspaceSource != null
                    ? string.Equals(manifest.BuildAssembly, WorkspaceBuildIdentity.AssemblyName, StringComparison.Ordinal)
                    : string.Equals(manifest.BuildAssembly, context.ConfiguredAssembly, StringComparison.Ordinal))
                ? manifest.BuildAssembly : Unavailable,
            LaunchedAssembly = !legacy && (workspaceSource != null
                    ? string.Equals(manifest.LaunchedAssembly, workspaceBuildName, StringComparison.Ordinal)
                    : string.Equals(manifest.LaunchedAssembly, launchedName, StringComparison.Ordinal))
                ? manifest.LaunchedAssembly : Unavailable,
            BuildDigest = !legacy && manifest.BuildDigest != null && DigestPattern.IsMatch(manifest.BuildDigest)
                ? manifest.BuildDigest : Unavailable,
            // A workspace run's recorded source revision is served only when it is the aggregate
            // hash of its own manifest record; built-in runs record none.
            SourceRevision = workspaceSource != null
                    && string.Equals(manifest.SourceRevision, workspaceSource.AggregateHash, StringComparison.OrdinalIgnoreCase)
                    && WorkspaceSourceFacts.HashPattern.IsMatch(manifest.SourceRevision ?? string.Empty)
                ? manifest.SourceRevision
                : Unavailable,
            BuiltType = legacy ? Unavailable
                : workspaceRun
                    ? workspaceSource != null ? TypeName(manifest.BuiltType) : Unavailable
                    : CatalogType(manifest.BuiltType, context),
            StrategyId = workspaceRun && !legacy && manifest.StrategyId != null
                    && StudioSettingsStore.IdPattern.IsMatch(manifest.StrategyId)
                ? manifest.StrategyId
                : null,
            ConfigPath = legacy ? string.Empty : FixedPath(manifest.ConfigPath, "config/lean.json"),
            StdoutPath = legacy ? string.Empty : FixedPath(manifest.StdoutPath, "stdout.log"),
            StderrPath = legacy ? string.Empty : FixedPath(manifest.StderrPath, "stderr.log"),
            ResultId = resultId,
            ResultUrl = resultId.Length == 0 ? string.Empty : "/?result=" + resultId,
            FailureCode = code,
            FailureReason = code,
            // Only a final failed/engine-error outcome publishes the diagnostic (cancel race,
            // persistence-fault overlay and any other terminal status keep it hidden).
            FailureDetail = failureDetail,
            ExitCode = manifest.ExitCode,
            LastEventSequence = Math.Max(0, manifest.LastEventSequence),
            EventsDropped = Math.Max(0, manifest.EventsDropped),
            CreatedUtc = manifest.CreatedUtc,
            UpdatedUtc = manifest.UpdatedUtc,
            StartedUtc = manifest.StartedUtc,
            CompletedUtc = persistenceFault ? null : manifest.CompletedUtc,
            Events = events.ToArray()
        };
    }

    private static string CatalogType(string value, ProjectionContext context) =>
        value != null && TypeNamePattern.IsMatch(value) && context.Strategies.ContainsKey(value) ? value : Unavailable;



    private static HashSet<string> Universe(StrategyDescriptor descriptor)
    {
        var symbolsCap = descriptor?.Capabilities.FirstOrDefault(item => item.Key == SettingKeys.Symbols);
        var fixedSymbols = symbolsCap?.FixedValue;
        return fixedSymbols == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : fixedSymbols.Split(',').Select(item => item.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Requested symbols are shown only when they are exactly the admitting strategy's universe.</summary>
    private static string[] BoundSymbols(IEnumerable<string> symbols, StrategyDescriptor descriptor)
    {
        var list = SafeSymbols(symbols);
        var universe = Universe(descriptor);
        var set = list.Select(symbol => symbol.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        return universe.Count != 0 && set.Count == list.Length && set.SetEquals(universe)
            ? list
            : Array.Empty<string>();
    }

    private static IReadOnlyDictionary<string, string> BoundParameters(IReadOnlyDictionary<string, string> parameters,
        StrategyDescriptor descriptor)
    {
        if (descriptor == null)
        {
            return new Dictionary<string, string>();
        }
        var declared = descriptor.Parameters.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        return SafeParameters(parameters).Where(pair => declared.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    /// <summary>Traded symbols are result-derived; they are shown only inside the admitting universe.</summary>
    private static string TradedWithin(string value, StrategyDescriptor descriptor)
    {
        var checkedList = SymbolList(value);
        if (checkedList is EffectiveSettings.UnknownValue or Unavailable)
        {
            return checkedList;
        }
        var universe = Universe(descriptor);
        return checkedList.Split(',').All(symbol => universe.Contains(symbol.ToUpperInvariant())) ? checkedList : Unavailable;
    }

    public static RunEventView Event(RunEvent item, string failureDetail = null) => new(
        item.Sequence,
        item.AtUtc,
        OneOf(item.Phase, RunStatus.All),
        item.Level != null && Levels.Contains(item.Level) ? item.Level : "info",
        item.Code != null && EventCodes.Contains(item.Code) ? item.Code : UnknownEvent,
        (item.Counters ?? new Dictionary<string, long>())
            .Where(pair => pair.Key != null && Counters.Contains(pair.Key) && CounterPattern.IsMatch(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal))
    {
        // The terminal frame carries the engine message; ordinary phase frames never do.
        FailureDetail = item.Phase == RunStatus.Failed && item.Code == "run-" + FailureCodes.EngineError ? failureDetail : null
    };

    /// <summary>Any stored failure text maps to an allowlisted code; unknown text becomes unknown-error.</summary>
    public static string SafeFailureCode(string text) =>
        text != null && FailureCodes.All.Contains(text, StringComparer.Ordinal) ? text : FailureCodes.UnknownError;

    private static HashSet<string> BuildEventCodes()
    {
        var codes = new HashSet<string>(StringComparer.Ordinal)
        {
            "run-queued", "run-starting", "process-started", "launcher-started", "run-finalizing",
            "timeout-teardown", "cancel-requested", "shutdown-requested", "run-interrupted", "run-completed",
            "output-progress", "descendants-killed"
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

    private static string FixedPath(string value, string expected) =>
        string.Equals(value, expected, StringComparison.Ordinal) ? value : string.Empty;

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

    /// <summary>
    /// Per-key typed allowlist for the recorded wl-* set. Dates, bounded invariant numbers, the
    /// sizer enum and the paired sizer amount are projected canonically; symbols are accepted only
    /// against the run-bound universe. A broad character regex is never used for stored text.
    /// <paramref name="workspaceSymbols"/>: a workspace run has no catalog universe, so wl-symbols
    /// is projected with the same shape checks as <see cref="SafeSymbols"/> instead.
    /// </summary>
    private static IReadOnlyDictionary<string, string> SafePassed(IReadOnlyDictionary<string, string> passed,
        StrategyDescriptor descriptor, bool workspaceSymbols = false)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in (passed ?? new Dictionary<string, string>()))
        {
            var key = pair.Key;
            var value = pair.Value;
            if (key == null || value == null || !SettingKeys.IsEngineKey(key)) continue;
            switch (key)
            {
                case SettingKeys.Start:
                case SettingKeys.End:
                    var date = Date(value);
                    if (date != Unavailable) result[key] = date;
                    break;
                case SettingKeys.Cash:
                case SettingKeys.Margin:
                case SettingKeys.Commission:
                case SettingKeys.Slippage:
                case SettingKeys.SizerAmount:
                    var number = Number(value);
                    if (number != Unavailable) result[key] = number;
                    break;
                case SettingKeys.Sizer:
                    var sizer = OneOf(value, BacktestValidation.Sizers);
                    if (sizer != Unavailable) result[key] = sizer;
                    break;
                case SettingKeys.Symbols:
                    var symbols = SymbolList(value);
                    if (symbols == Unavailable || symbols == EffectiveSettings.UnknownValue) break;
                    if (workspaceSymbols)
                    {
                        // No catalog universe binds a workspace run: the same shape checks as
                        // SafeSymbols, all-or-nothing so a dropped symbol is never hidden.
                        var workspaceParts = symbols.Split(',');
                        var safe = SafeSymbols(workspaceParts);
                        if (safe.Length == workspaceParts.Length)
                        {
                            result[key] = string.Join(",", safe.Select(part => part.ToUpperInvariant()));
                        }
                        break;
                    }
                    var universe = Universe(descriptor);
                    var parts = symbols.Split(',');
                    var set = parts.Select(part => part.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
                    // Full admitting set, no duplicates (same rule as BoundSymbols).
                    if (universe.Count != 0 && set.Count == parts.Length && set.SetEquals(universe))
                    {
                        result[key] = string.Join(",", parts.Select(part => part.ToUpperInvariant()));
                    }
                    break;
            }
        }
        return result;
    }

    private static RequestedSettings SafeRequested(RequestedSettings requested, StrategyDescriptor descriptor)
    {
        var safe = SafeRequested(requested);
        return safe with
        {
            Symbols = BoundSymbols(requested?.Symbols, descriptor),
            Parameters = new Dictionary<string, string>(BoundParameters(requested?.Parameters, descriptor), StringComparer.Ordinal)
        };
    }

    private static RequestedSettings SafeRequested(RequestedSettings requested)
    {
        if (requested == null)
        {
            return new RequestedSettings(Array.Empty<string>(), Unavailable, Unavailable, Unavailable, Unavailable,
                Unavailable, Unavailable, Unavailable, Unavailable, Unavailable, new Dictionary<string, string>(),
                new ChartCaptureRequest(false, Array.Empty<string>(), Array.Empty<string>()));
        }
        return new RequestedSettings(
            SafeSymbols(requested.Symbols),
            OneOf(requested.Resolution, BacktestValidation.Resolutions),
            Date(requested.Start),
            Date(requested.End),
            Number(requested.Cash),
            Number(requested.Margin),
            OneOf(requested.Sizer, BacktestValidation.Sizers),
            string.IsNullOrEmpty(requested.SizerAmount) ? string.Empty : Number(requested.SizerAmount),
            Number(requested.Commission),
            Number(requested.Slippage),
            new Dictionary<string, string>(SafeParameters(requested.Parameters), StringComparer.Ordinal),
            SafeChartCapture(requested.ChartCapture));
    }

    private static ChartCaptureRequest SafeChartCapture(ChartCaptureRequest capture)
    {
        if (capture == null || !capture.Enabled)
            return new ChartCaptureRequest(false, Array.Empty<string>(), Array.Empty<string>());
        // Same ticker rule that admitted the request, so a manifest cannot show the reader a symbol
        // the engine would have refused or hide one it accepted (a digit-leading ticker such as 2U):
        // symbols are normalized (trimmed, upper-cased) before the check, as admission does, and the
        // normalized form is what the reader is shown.
        var symbols = (capture.Symbols ?? Array.Empty<string>())
            .Select(BacktestValidation.NormalizeEngineSymbol).ToArray();
        var indicators = capture.Indicators ?? Array.Empty<string>();
        if (symbols.Length is < 1 or > 8 || symbols.Any(symbol => !BacktestValidation.IsEngineSymbol(symbol))
            || symbols.Distinct(StringComparer.Ordinal).Count() != symbols.Length
            || indicators.Length > 6 || indicators.Any(indicator => indicator == null
                || !BacktestValidation.ChartIndicators.Contains(indicator, StringComparer.Ordinal))
            || indicators.Distinct(StringComparer.Ordinal).Count() != indicators.Length)
            return new ChartCaptureRequest(false, Array.Empty<string>(), Array.Empty<string>());
        return new ChartCaptureRequest(true, symbols, indicators);
    }

    private static EffectiveSettings SafeEffective(EffectiveSettings effective, StrategyDescriptor descriptor)
    {
        var safe = SafeEffective(effective);
        return safe with
        {
            Symbols = safe.Symbols == EffectiveSettings.UnknownValue ? safe.Symbols : Unavailable,
            TradedSymbols = TradedWithin(effective?.TradedSymbols, descriptor)
        };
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
                value => value == EffectiveSettings.TradedSymbolsProvenance
                    || value == "derived from result events/trades; not the configured universe"
                        ? value : Unavailable));
    }
}
