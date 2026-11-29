using System.Text.Json;
using System.Text.Json.Nodes;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// Builds an audited minimal local-backtesting config from an allowlist. Launcher/config.json is
/// never cloned: environment overrides, brokerage keys and credentials cannot affect a run.
/// </summary>
public sealed class RunConfigWriter
{
    private readonly RootedPathResolver _resolver;
    private readonly StudioRootPaths _roots;
    private readonly BacktestRunOptions _options;

    public RunConfigWriter(StudioRootPaths roots, RootedPathResolver resolver, BacktestRunOptions options)
    {
        _roots = roots;
        _resolver = resolver;
        _options = options;
    }

    public string Write(string runDirectory, string fullyQualifiedType, BacktestSettings settings)
    {
        var config = new JsonObject
        {
            ["environment"] = "backtesting",
            ["live-mode"] = false,
            ["algorithm-type-name"] = fullyQualifiedType,
            ["algorithm-language"] = "CSharp",
            ["algorithm-location"] = _resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, _options.AlgorithmAssembly),
            ["data-folder"] = Path.GetFullPath(_roots.Data) + Path.DirectorySeparatorChar,
            ["results-destination-folder"] = runDirectory,
            ["object-store-root"] = Path.Combine(runDirectory, "storage"),
            ["log-handler"] = "QuantConnect.Logging.CompositeLogHandler",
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

        var parameters = new JsonObject();
        foreach (var (name, value) in (settings.Parameters ?? new Dictionary<string, string>(StringComparer.Ordinal))
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            parameters[name] = value;
        }
        config["parameters"] = parameters;

        var configPath = Path.Combine(runDirectory, "config", "lean.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        using (var stream = new FileStream(configPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(config, new JsonSerializerOptions { WriteIndented = true });
            stream.Write(bytes);
        }
        Directory.CreateDirectory(Path.Combine(runDirectory, "storage"));
        return configPath;
    }
}
