using System.Text.Json;
using System.Text.Json.Nodes;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// Writes one private config per run. The checked-in Launcher/config.json is only read as a base:
/// it is never edited. All paths in the written config are server-side absolute paths resolved
/// from configured roots, never request-supplied values.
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

    public string Write(string runDirectory, string strategyTypeName, BacktestSettings settings)
    {
        var basePath = _resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, _options.LauncherConfig);
        var documentOptions = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };
        var node = JsonNode.Parse(File.ReadAllText(basePath), nodeOptions: null, documentOptions)
                   ?? throw new InvalidDataException("The base Launcher config is empty.");
        if (node is not JsonObject config)
        {
            throw new InvalidDataException("The base Launcher config must be a JSON object.");
        }

        var shortName = strategyTypeName[(strategyTypeName.LastIndexOf('.') + 1)..];
        config["environment"] = "backtesting";
        config["algorithm-type-name"] = shortName;
        config["algorithm-language"] = "CSharp";
        config["algorithm-location"] = _resolver.Resolve(
            StudioRootPaths.NameOfLeanCheckout, _options.AlgorithmAssembly);
        config["data-folder"] = Path.GetFullPath(_roots.Data) + Path.DirectorySeparatorChar;
        config["results-destination-folder"] = runDirectory;
        config["object-store-root"] = Path.Combine(runDirectory, "storage");
        config["log-handler"] = "QuantConnect.Logging.CompositeLogHandler";
        config["object-store"] = "QuantConnect.Lean.Engine.Storage.LocalObjectStore";
        config["job-queue-handler"] = "QuantConnect.Queues.JobQueue";

        var parameters = new JsonObject();
        foreach (var (name, value) in (settings.Parameters ?? new Dictionary<string, string>(StringComparer.Ordinal))
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            parameters[name] = value;
        }
        config["parameters"] = parameters;

        var configDirectory = Path.Combine(runDirectory, "config");
        Directory.CreateDirectory(configDirectory);
        var configPath = Path.Combine(configDirectory, "lean.json");
        using (var stream = new FileStream(configPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(config, new JsonSerializerOptions { WriteIndented = true });
            stream.Write(bytes);
        }
        Directory.CreateDirectory(Path.Combine(runDirectory, "storage"));
        return configPath;
    }
}
