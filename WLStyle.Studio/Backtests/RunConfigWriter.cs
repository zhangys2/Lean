using System.Text.Json;
using System.Text.Json.Nodes;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// Builds an audited minimal local-backtesting config from an allowlist. Launcher/config.json is
/// never cloned: environment overrides, brokerage keys and credentials cannot affect a run. Every
/// run-owned path comes from <see cref="RunStore.Leaf"/>, and logging is console-only so the
/// byte-bounded pipe capture is the only log sink.
/// </summary>
public sealed class RunConfigWriter
{
    public const string ConfigLeaf = "config/lean.json";
    public const string StorageLeaf = "storage";
    public const string LogHandler = "QuantConnect.Logging.ConsoleLogHandler";

    public static readonly string[] AllowedKeys =
    {
        "environment", "live-mode", "algorithm-type-name", "algorithm-language", "algorithm-location",
        "data-folder", "results-destination-folder", "object-store-root", "log-handler", "object-store",
        "job-queue-handler", "setup-handler", "result-handler", "data-feed-handler", "data-provider",
        "data-aggregator", "map-file-provider", "factor-file-provider", "debugging", "show-missing-data-logs",
        "parameters"
    };

    private readonly RootedPathResolver _resolver;
    private readonly StudioRootPaths _roots;

    public RunConfigWriter(StudioRootPaths roots, RootedPathResolver resolver, BacktestRunOptions options)
    {
        _roots = roots ?? throw new ArgumentNullException(nameof(roots));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        ArgumentNullException.ThrowIfNull(options);
    }

    /// <param name="algorithmLocation">The run's own immutable build snapshot (a run-owned leaf).</param>
    /// <param name="studioParameters">Validated P5-G wl-* overrides; no other key can reach Lean.</param>
    public string Write(RunStore store, string id, string fullyQualifiedType, string algorithmLocation,
        IReadOnlyDictionary<string, string> parameters, IReadOnlyDictionary<string, string> studioParameters = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var runDirectory = store.RunDirectory(id);
        var storage = store.Leaf(id, StorageLeaf);
        var config = new JsonObject
        {
            ["environment"] = "backtesting",
            ["live-mode"] = false,
            ["algorithm-type-name"] = fullyQualifiedType,
            ["algorithm-language"] = "CSharp",
            ["algorithm-location"] = algorithmLocation,
            ["data-folder"] = RootedPathResolver.Canonicalize(_roots.Data) + Path.DirectorySeparatorChar,
            ["results-destination-folder"] = runDirectory,
            ["object-store-root"] = storage,
            ["log-handler"] = LogHandler,
            ["object-store"] = "QuantConnect.Lean.Engine.Storage.LocalObjectStore",
            ["job-queue-handler"] = "QuantConnect.Queues.JobQueue",
            ["setup-handler"] = "QuantConnect.Lean.Engine.Setup.BacktestingSetupHandler",
            ["result-handler"] = "QuantConnect.Lean.Engine.Results.BacktestingResultHandler",
            ["data-feed-handler"] = "QuantConnect.Lean.Engine.DataFeeds.FileSystemDataFeed",
            ["data-provider"] = "QuantConnect.Lean.Engine.DataFeeds.DefaultDataProvider",
            ["data-aggregator"] = "QuantConnect.Lean.Engine.DataFeeds.AggregationManager",
            ["map-file-provider"] = "QuantConnect.Data.Auxiliary.LocalDiskMapFileProvider",
            ["factor-file-provider"] = "QuantConnect.Data.Auxiliary.LocalDiskFactorFileProvider",
            ["debugging"] = false,
            ["show-missing-data-logs"] = false
        };

        var values = new JsonObject();
        foreach (var (name, value) in (parameters ?? new Dictionary<string, string>(StringComparer.Ordinal))
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            values[name] = value;
        }
        foreach (var (name, value) in (studioParameters ?? new Dictionary<string, string>(StringComparer.Ordinal))
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            // The allowlist: the setting keys, the chart-capture keys, and the reserved ScoreCard
            // switch Studio sends with every workspace run. Nothing else reaches Lean.
            if ((!SettingKeys.IsEngineKey(name) && !ChartCaptureBudget.IsKey(name)
                    && !string.Equals(name, SettingKeys.ScoreCard, StringComparison.Ordinal))
                || value == null)
            {
                throw new ArgumentException("An unrecognized Studio override reached the config writer.");
            }
            values[name] = value;
        }
        config["parameters"] = values;

        Directory.CreateDirectory(store.Leaf(id, "config"));
        var configPath = store.Leaf(id, ConfigLeaf);
        using (var stream = new FileStream(configPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, config, new JsonSerializerOptions { WriteIndented = true });
            stream.Flush(flushToDisk: true);
        }
        Directory.CreateDirectory(storage);
        if (!RunStore.SyncDirectory(store.Leaf(id, "config")) || !RunStore.SyncDirectory(runDirectory))
        {
            throw new IOException("The run config is not durable.");
        }
        return configPath;
    }
}
