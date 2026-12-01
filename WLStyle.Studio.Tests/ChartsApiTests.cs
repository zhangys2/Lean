using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>P5-I chart list/detail API. Each behavior pin fails on origin/master (no routes).</summary>
[TestFixture]
public class ChartsApiTests
{
    public const string SpyKey = "SPY_R735QTJ8XC9X";

    [Test]
    public async Task ListReturnsRealArtifactStatusAndSize()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var response = await host.Client.GetAsync($"/api/results/{ResultsTestSupport.ChartComplete}/charts");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("available", json.RootElement.GetProperty("availability").GetString());
        var symbols = json.RootElement.GetProperty("symbols");
        Assert.AreEqual(1, symbols.GetArrayLength());
        var entry = symbols[0];
        Assert.AreEqual(SpyKey, entry.GetProperty("key").GetString());
        Assert.AreEqual("SPY", entry.GetProperty("symbol").GetString());
        Assert.AreEqual("complete", entry.GetProperty("status").GetString());
        Assert.Greater(entry.GetProperty("sizeBytes").GetInt64(), 1000);
    }

    [Test]
    public async Task DetailReturnsStoredArtifactJson()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var response = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartComplete}/charts/{SpyKey}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual("complete", json.RootElement.GetProperty("status").GetString());
        Assert.Greater(json.RootElement.GetProperty("bars").GetArrayLength(), 0);
        Assert.Greater(json.RootElement.GetProperty("markers").GetArrayLength(), 0);
    }

    [Test]
    public async Task TruncatedArtifactKeepsStatusAndTruncations()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartTruncated);
        var response = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartTruncated}/charts/{SpyKey}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("truncated", json.RootElement.GetProperty("status").GetString());
        Assert.Greater(json.RootElement.GetProperty("truncations").GetArrayLength(), 0);
        Assert.AreEqual("bytes",
            json.RootElement.GetProperty("truncations")[0].GetProperty("budget").GetString());
    }

    [Test]
    public async Task MissingChartsFolderIsUnavailableNotAvailable()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartMissing);
        var list = await host.Client.GetAsync($"/api/results/{ResultsTestSupport.ChartMissing}/charts");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);
        using var listJson = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", listJson.RootElement.GetProperty("availability").GetString());
        Assert.AreEqual(StudioChartReader.NotAvailable, listJson.RootElement.GetProperty("reason").GetString());

        var detail = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartMissing}/charts/{SpyKey}");
        Assert.AreEqual(HttpStatusCode.NotFound, detail.StatusCode);
        using var error = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", error.RootElement.GetProperty("error").GetString());
        Assert.AreEqual(StudioChartReader.SectionName, error.RootElement.GetProperty("section").GetString());
        Assert.AreEqual(StudioChartReader.NotAvailable, error.RootElement.GetProperty("reason").GetString());
    }

    [Test]
    public async Task OversizedChartArtifactIsUnavailableWithLimitReason()
    {
        await using var host = await HostFixture.StartWithConfigAsync(
            new Dictionary<string, string> { ["Studio:Results:MaxArtifactBytes"] = "512" },
            ResultsTestSupport.ChartComplete);
        var response = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartComplete}/charts/{SpyKey}");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", error.RootElement.GetProperty("error").GetString());
        StringAssert.Contains("byte limit", error.RootElement.GetProperty("reason").GetString());
    }

    [Test]
    public async Task SymlinkInChartStorageIsRejectedAsUnavailable()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var chartsDir = Path.Combine(host.Scratch.Results, ResultsTestSupport.ChartComplete,
            "storage", "wl-studio-chart");
        var real = Path.Combine(chartsDir, SpyKey + ".json");
        var alias = Path.Combine(chartsDir, "ALIAS_" + SpyKey + ".json");
        File.Move(real, Path.Combine(host.Scratch.Parent, "escaped-chart.json"));
        var escaped = Path.Combine(host.Scratch.Parent, "escaped-chart.json");
        File.CreateSymbolicLink(alias, escaped);
        // Direct open of the symlink name must not serve outside content.
        var response = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartComplete}/charts/ALIAS_{SpyKey}");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", error.RootElement.GetProperty("error").GetString());
        Assert.AreEqual(StudioChartReader.SectionName, error.RootElement.GetProperty("section").GetString());
    }

    [Test]
    public async Task BadIdAndSymbolGrammarAreRejected()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        foreach (var id in new[] { "../x", "a/b", "a\\b", new string('a', 200) })
        {
            var response = await host.Client.GetAsync($"/api/results/{Uri.EscapeDataString(id)}/charts");
            Assert.That(response.StatusCode,
                Is.EqualTo(HttpStatusCode.BadRequest).Or.EqualTo(HttpStatusCode.NotFound), id);
        }
        foreach (var symbol in new[] { "../x", "a/b", "a b", new string('z', 200) })
        {
            var response = await host.Client.GetAsync(
                $"/api/results/{ResultsTestSupport.ChartComplete}/charts/{Uri.EscapeDataString(symbol)}");
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, symbol);
        }
    }

    [Test]
    public async Task UnauthenticatedRemoteRequestIs401()
    {
        await using var host = await HostFixture.StartRemoteAsync(ResultsTestSupport.ChartComplete);
        var response = await host.Client.GetAsync($"/api/results/{ResultsTestSupport.ChartComplete}/charts");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("authentication required", error.RootElement.GetProperty("error").GetString());
    }

    [Test]
    public void IndexHtmlLoadsNoInlineScript()
    {
        var index = Path.GetFullPath(Path.Combine(
            ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio", "wwwroot", "index.html"));
        var html = File.ReadAllText(index);
        // Every script must load from a src= file; no inline bodies (CSP-friendly).
        var scripts = Regex.Matches(html, @"<script\b[^>]*>.*?</script>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        Assert.Greater(scripts.Count, 0);
        foreach (Match match in scripts)
        {
            StringAssert.Contains("src=", match.Value);
            var withoutTag = Regex.Replace(match.Value, @"^<script\b[^>]*>|</script>$", string.Empty,
                RegexOptions.IgnoreCase);
            Assert.IsTrue(string.IsNullOrWhiteSpace(withoutTag), match.Value);
        }
        StringAssert.Contains("vendor/lightweight-charts/lightweight-charts.standalone.production.js", html);
        var notice = Path.Combine(Path.GetDirectoryName(index)!, "vendor", "lightweight-charts", "NOTICE.md");
        var license = Path.Combine(Path.GetDirectoryName(index)!, "vendor", "lightweight-charts", "LICENSE");
        Assert.IsTrue(File.Exists(notice), "keep lightweight-charts NOTICE");
        Assert.IsTrue(File.Exists(license), "keep lightweight-charts LICENSE");
    }

    private sealed class HostFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ScratchRoots _scratch;
        private readonly bool _restoreLoopback;
        private readonly bool _previousLoopback;

        private HostFixture(WebApplication app, HttpClient client, ScratchRoots scratch,
            bool restoreLoopback, bool previousLoopback)
        {
            _app = app;
            _scratch = scratch;
            Client = client;
            _restoreLoopback = restoreLoopback;
            _previousLoopback = previousLoopback;
        }

        public HttpClient Client { get; }
        public ScratchRoots Scratch => _scratch;

        public static Task<HostFixture> StartAsync(params string[] fixtures) =>
            Start(fixtures, null, remote: false);

        public static Task<HostFixture> StartWithConfigAsync(
            IReadOnlyDictionary<string, string> extraConfig, params string[] fixtures) =>
            Start(fixtures, extraConfig, remote: false);

        public static Task<HostFixture> StartRemoteAsync(params string[] fixtures) =>
            Start(fixtures, null, remote: true);

        private static async Task<HostFixture> Start(
            string[] fixtures, IReadOnlyDictionary<string, string> extraConfig, bool remote)
        {
            var scratch = ResultsTestSupport.NewScratch(fixtures);
            var previous = StudioBinding.AllowLoopbackInRemoteMode;
            if (remote)
            {
                StudioBinding.AllowLoopbackInRemoteMode = true;
            }
            try
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                var builder = StudioHost.CreateBuilder(Array.Empty<string>(), scratch.ContentRoot);
                var settings = new Dictionary<string, string>
                {
                    ["Studio:Bind"] = "127.0.0.1",
                    ["Studio:Port"] = port.ToString(CultureInfo.InvariantCulture),
                    ["Studio:RemoteAccessEnabled"] = remote ? "true" : "false",
                    ["Studio:RemoteBind"] = remote ? "127.0.0.1" : string.Empty,
                    ["Studio:CredentialPath"] = Path.Combine(scratch.Parent, "state", "credential"),
                    ["Studio:Roots:LeanCheckout"] = scratch.Lean,
                    ["Studio:Roots:StrategyWorkspace"] = scratch.Strategy,
                    ["Studio:Roots:Data"] = scratch.Data,
                    ["Studio:Roots:Results"] = scratch.Results,
                    ["Studio:AllowedOrigins:0"] = "http://localhost"
                };
                if (extraConfig != null)
                {
                    foreach (var pair in extraConfig)
                    {
                        settings[pair.Key] = pair.Value;
                    }
                }
                builder.Configuration.AddInMemoryCollection(settings);
                var app = StudioHost.Build(builder);
                await app.StartAsync();
                var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
                return new HostFixture(app, client, scratch, remote, previous);
            }
            catch
            {
                if (remote)
                {
                    StudioBinding.AllowLoopbackInRemoteMode = previous;
                }
                Directory.Delete(scratch.Parent, recursive: true);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            if (_restoreLoopback)
            {
                StudioBinding.AllowLoopbackInRemoteMode = _previousLoopback;
            }
            Directory.Delete(_scratch.Parent, recursive: true);
        }
    }
}
