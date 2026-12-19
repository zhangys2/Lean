using System.Collections.Concurrent;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>Per-test scratch host with fixture launchers. Nothing is written under the repo.</summary>
internal static class BacktestTestSupport
{
    /// <summary>Scratch roots created by this run; removed once the whole fixture run is over.</summary>
    public static readonly ConcurrentBag<string> Scratch = new();

    public const string Strategy = "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ScoreCardRegressionAlgorithm";
    public const string ParityStrategy = "QuantConnect.Algorithm.CSharp.WLStyle.WLParityDemo";

    public static string RepoRoot => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", ".."));

    public static string TestDataDirectory => Path.Combine(RepoRoot, "WLStyle.Studio.Tests", "TestData", "backtest");

    public static BacktestRoots NewScratch(string name)
    {
        var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "tmp", "lean-p5", "tests", "b-" + name + "-" + Guid.NewGuid().ToString("N"));
        Scratch.Add(parent);
        var roots = new BacktestRoots(
            Path.Combine(parent, "lean"),
            Path.Combine(parent, "strategies"),
            Path.Combine(parent, "data"),
            Path.Combine(parent, "results"));
        foreach (var path in new[] { roots.Lean, roots.Strategy, roots.Data, roots.Results })
        {
            Directory.CreateDirectory(path);
        }

        var fixtures = Path.Combine(roots.Lean, "fixtures");
        Directory.CreateDirectory(fixtures);
        foreach (var file in Directory.GetFiles(TestDataDirectory))
        {
            if (!file.EndsWith(".parameter-export.json", StringComparison.Ordinal))
            {
                File.Copy(file, Path.Combine(fixtures, Path.GetFileName(file)), overwrite: true);
            }
        }
        var builtAssembly = Path.Combine(RepoRoot, "Launcher", "bin", "Release", "QuantConnect.Algorithm.CSharp.dll");
        var digest = string.Empty;
        if (File.Exists(builtAssembly))
        {
            File.Copy(builtAssembly, Path.Combine(fixtures, "QuantConnect.Algorithm.CSharp.dll"), overwrite: true);
            var pdb = Path.ChangeExtension(builtAssembly, ".pdb");
            if (File.Exists(pdb))
            {
                File.Copy(pdb, Path.Combine(fixtures, "QuantConnect.Algorithm.CSharp.pdb"), overwrite: true);
            }
            // The engine assembly next to the launcher carries the capability attribute type; the
            // catalog probes it (fail closed) exactly as the real host does.
            var engine = Path.Combine(RepoRoot, "Launcher", "bin", "Release", "QuantConnect.Algorithm.WLStyle.dll");
            if (File.Exists(engine))
            {
                File.Copy(engine, Path.Combine(fixtures, "QuantConnect.Algorithm.WLStyle.dll"), overwrite: true);
            }
            digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(builtAssembly))).ToLowerInvariant();
        }
        foreach (var file in Directory.GetFiles(TestDataDirectory, "*.parameter-export.json"))
        {
            // A valid export names its strategy and the exact build it was produced from.
            var text = File.ReadAllText(file);
            if (text.Contains("\"strategy\"", StringComparison.Ordinal) && digest.Length != 0)
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
                node["buildHash"] = digest;
                text = node.ToJsonString();
            }
            File.WriteAllText(Path.Combine(roots.Strategy, Path.GetFileName(file)), text);
        }
        var sourceData = Path.Combine(RepoRoot, "Data", "equity", "usa");
        CopyIfPresent(Path.Combine(sourceData, "minute", "spy", "20131007_trade.zip"),
            Path.Combine(roots.Data, "equity", "usa", "minute", "spy", "20131007_trade.zip"));
        CopyIfPresent(Path.Combine(sourceData, "minute", "spy", "20131007_quote.zip"),
            Path.Combine(roots.Data, "equity", "usa", "minute", "spy", "20131007_quote.zip"));
        foreach (var ticker in new[] { "spy", "qqq", "iwm" })
        {
            CopyIfPresent(Path.Combine(sourceData, "daily", ticker + ".zip"),
                Path.Combine(roots.Data, "equity", "usa", "daily", ticker + ".zip"));
        }
        return roots;
    }

    public static BacktestRunOptions FixtureOptions() => new()
    {
        LauncherConfig = "fixtures/base-config.json",
        AlgorithmAssembly = "fixtures/QuantConnect.Algorithm.CSharp.dll",
        LauncherAssembly = "fixtures/hang-launcher.py",
        // Explicit test seam: fixtures have no engine assembly, so trust the P5-G contract version.
        ContractVersionOverride = StrategyCatalog.P5GContractVersion
    };

    private static void CopyIfPresent(string source, string destination)
    {
        if (!File.Exists(source)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
    }

    public static async Task WaitForFile(string path, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path)) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Fixture barrier file did not appear: " + Path.GetFileName(path));
    }

    public static Dictionary<string, string> BaseConfig(BacktestRoots roots)
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Bind"] = "127.0.0.1",
            ["Studio:Port"] = "0",
            ["Studio:RemoteAccessEnabled"] = "false",
            ["Studio:Roots:LeanCheckout"] = roots.Lean,
            ["Studio:Roots:StrategyWorkspace"] = roots.Strategy,
            ["Studio:Roots:Data"] = roots.Data,
            ["Studio:Roots:Results"] = roots.Results,
            ["Studio:AllowedOrigins:0"] = "http://localhost",
            ["Studio:Backtests:LauncherKind"] = "executable",
            ["Studio:Backtests:LauncherAssembly"] = "fixtures/complete-launcher.py",
            ["Studio:Backtests:LauncherConfig"] = "fixtures/base-config.json",
            ["Studio:Backtests:AlgorithmAssembly"] = "fixtures/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "fixtures",
            ["Studio:Backtests:TimeoutSeconds"] = "20"
        };
    }

    public static BacktestSettings Settings(string strategy = Strategy) => new()
    {
        Strategy = strategy,
        Dataset = "local-lean",
        Symbols = new[] { "SPY" },
        Resolution = "Minute",
        StartDate = "2013-10-07",
        EndDate = "2013-10-07",
        StartingCapital = 100000m,
        MarginFactor = 1m,
        Sizer = "Quantity",
        CommissionPerShare = 0m,
        SlippagePercent = 0m
    };

    public static async Task<RunManifest> WaitForTerminal(BacktestHostFixture host, string id, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            var response = await host.Client.GetAsync($"/api/runs/{id}");
            if (response.IsSuccessStatusCode)
            {
                var manifest = await response.Content.ReadFromJsonAsync<RunManifest>();
                if (manifest != null && RunStatus.IsTerminal(manifest.Status))
                {
                    return manifest;
                }
            }
            await Task.Delay(150);
        }
        throw new TimeoutException($"Run {id} did not reach a terminal state within {seconds}s.");
    }
}

internal sealed record BacktestRoots(string Lean, string Strategy, string Data, string Results)
{
    public StudioRootPaths Paths => new(Lean, Strategy, Data, Results);
}

internal sealed class BacktestHostFixture : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly BacktestRoots _roots;
    private string _csrf;

    private BacktestHostFixture(WebApplication app, HttpClient client, BacktestRoots roots)
    {
        _app = app;
        Client = client;
        _roots = roots;
    }

    public HttpClient Client { get; }
    public BacktestRoots Roots => _roots;
    public IServiceProvider Services => _app.Services;

    public static async Task WaitForFile(string path, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path)) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Fixture barrier file did not appear: " + Path.GetFileName(path));
    }

    public static async Task<BacktestHostFixture> StartAsync(
        BacktestRoots roots, IDictionary<string, string> overrides = null, string[] args = null)
    {
        var builder = StudioHost.CreateBuilder(args ?? Array.Empty<string>(), BacktestTestSupport.RepoRoot);
        var values = BacktestTestSupport.BaseConfig(roots);
        if (overrides != null)
        {
            foreach (var (key, value) in overrides)
            {
                values[key] = value;
            }
        }
        builder.Configuration.AddInMemoryCollection(values);
        builder.Logging.ClearProviders();
        var app = StudioHost.Build(builder);
        try
        {
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        var fixture = new BacktestHostFixture(app, client, roots);
        // Read the CSRF cookie first: once the client's cookie jar holds it, it is not re-issued.
        await fixture.CsrfAsync();
        return fixture;
    }

    public async Task<string> CsrfAsync()
    {
        if (!string.IsNullOrEmpty(_csrf))
        {
            return _csrf;
        }
        // PR4: the root redirects to /workspace/; an auto-following client would not see the
        // redirect response's Set-Cookie, so read the cookie from /api/health, which issues the
        // same cookie without a redirect.
        var response = await Client.GetAsync("/api/health");
        if (!response.Headers.TryGetValues("Set-Cookie", out var headers))
        {
            throw new InvalidOperationException("Host did not set a CSRF cookie.");
        }
        foreach (var header in headers)
        {
            if (header.StartsWith(StudioSecurityMiddleware.CsrfCookie + "=", StringComparison.Ordinal))
            {
                _csrf = Uri.UnescapeDataString(header.Split(';')[0].Split('=', 2)[1]);
                return _csrf;
            }
        }
        throw new InvalidOperationException("No CSRF cookie in host response.");
    }

    public async Task<HttpResponseMessage> PostAsync(string path, object body)
    {
        var csrf = await CsrfAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("Origin", "http://localhost");
        request.Headers.Add("Cookie", StudioSecurityMiddleware.CsrfCookie + "=" + csrf);
        request.Headers.Add(StudioSecurityMiddleware.CsrfHeader, csrf);
        return await Client.SendAsync(request);
    }

    public async Task<HttpResponseMessage> PutAsync(string path, object body)
    {
        var csrf = await CsrfAsync();
        var request = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("Origin", "http://localhost");
        request.Headers.Add("Cookie", StudioSecurityMiddleware.CsrfCookie + "=" + csrf);
        request.Headers.Add(StudioSecurityMiddleware.CsrfHeader, csrf);
        return await Client.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>Deletes this run's scratch roots after every test has finished (and its hosts stopped).</summary>
[NUnit.Framework.SetUpFixture]
public sealed class BacktestScratchCleanup
{
    [NUnit.Framework.OneTimeTearDown]
    public void RemoveScratchRoots()
    {
        if (Environment.GetEnvironmentVariable("STUDIO_KEEP_SCRATCH") == "1")
        {
            return;
        }
        foreach (var path in BacktestTestSupport.Scratch)
        {
            try
            {
                // Run snapshots are read-only by design; make folders writable so they can be removed.
                foreach (var directory in Directory.GetDirectories(path, "*", SearchOption.AllDirectories))
                {
                    File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                Directory.Delete(path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
