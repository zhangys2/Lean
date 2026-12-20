using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// M3 PR4 home-page host tests. The host serves the real wwwroot of this worktree against
/// scratch roots: the dedicated Optimizer host page, the Workspace · Optimizer · History
/// navigation, the temporary redirects from the removed old pages and the unchanged APIs.
/// </summary>
[TestFixture]
public class StudioHomePageTests
{
    private ScratchRoots _scratch;
    private WebApplication _app;
    private HttpClient _client;

    private static string StudioProjectRoot() => Path.GetFullPath(Path.Combine(
        ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio"));

    private static string WebRoot => Path.Combine(StudioProjectRoot(), "wwwroot");

    [SetUp]
    public async Task StartHost()
    {
        _scratch = ResultsTestSupport.NewScratch();
        var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Studio:Bind"] = "127.0.0.1",
            ["Studio:Port"] = "0",
            ["Studio:RemoteAccessEnabled"] = "false",
            ["Studio:Roots:LeanCheckout"] = _scratch.Lean,
            ["Studio:Roots:StrategyWorkspace"] = _scratch.Strategy,
            ["Studio:Roots:Data"] = _scratch.Data,
            ["Studio:Roots:Results"] = _scratch.Results
        });
        _app = StudioHost.Build(builder);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    [TearDown]
    public async Task StopHost()
    {
        _client?.Dispose();
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        if (_scratch != null && Directory.Exists(_scratch.Parent))
        {
            Directory.Delete(_scratch.Parent, recursive: true);
        }
    }

    [Test]
    public async Task OptimizerHostPageServesAndMountsTheReadOnlyModule()
    {
        var response = await _client.GetAsync("/optimizer/");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        StringAssert.Contains("id=\"optimizer-root\"", html);
        StringAssert.Contains("/optimizer/optimizer.js", html);
        StringAssert.Contains("optimizer/page.js", html);
        StringAssert.Contains("id=\"login-overlay\"", html);
        StringAssert.Contains("id=\"login-form\"", html);
        // Workspace · Optimizer · History navigation.
        StringAssert.Contains("href=\"../workspace/\"", html);
        StringAssert.Contains("href=\"../history/\"", html);

        // The thin boot module mounts the pinned read-only viewer and wires the login overlay.
        var boot = await _client.GetAsync("/optimizer/page.js");
        Assert.AreEqual(HttpStatusCode.OK, boot.StatusCode);
        var script = await boot.Content.ReadAsStringAsync();
        StringAssert.Contains("mountOptimizer", script);
        StringAssert.Contains("./optimizer.js", script);
        StringAssert.Contains("login", script);
        StringAssert.Contains("studio:auth-required", script);
    }

    [Test]
    public void WorkspaceHistoryAndOptimizerPagesLinkTheThreePages()
    {
        foreach (var page in new[] { "workspace/index.html", "history/index.html", "optimizer/index.html" })
        {
            var html = File.ReadAllText(Path.Combine(WebRoot, page));
            StringAssert.Contains("Workspace", html, page);
            StringAssert.Contains("Optimizer", html, page);
            StringAssert.Contains("History", html, page);
        }

        // The old shell pages are gone from the navigation: no Results/Editor/Backtest links.
        var workspace = File.ReadAllText(Path.Combine(WebRoot, "workspace", "index.html"));
        StringAssert.Contains("href=\"../optimizer/\"", workspace);
        StringAssert.Contains("href=\"../history/\"", workspace);
        StringAssert.DoesNotContain("../index.html", workspace);
        StringAssert.DoesNotContain("view=editor", workspace);
        StringAssert.DoesNotContain("../backtest/", workspace);

        var history = File.ReadAllText(Path.Combine(WebRoot, "history", "index.html"));
        StringAssert.Contains("href=\"../workspace/\"", history);
        StringAssert.Contains("href=\"../optimizer/\"", history);
        StringAssert.DoesNotContain("../index.html", history);
        StringAssert.DoesNotContain("../backtest/", history);
    }

    private HttpClient NoRedirectClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = _client.BaseAddress };

    [Test]
    public async Task OldPagesRedirectToWorkspace()
    {
        foreach (var path in new[]
                 {
                     "/", "/index.html", "/?view=editor", "/editor/", "/editor/index.html",
                     "/backtest/", "/backtest/index.html"
                 })
        {
            using var client = NoRedirectClient();
            var response = await client.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode,
                path + ": " + (int)response.StatusCode);
            Assert.AreEqual("/workspace/", response.Headers.Location?.OriginalString,
                path + " must redirect to /workspace/ with the legacy query string dropped");
            // The security middleware still issues the CSRF cookie on the redirect response.
            Assert.IsTrue(response.Headers.TryGetValues("Set-Cookie", out var cookies)
                && cookies.Any(value => value.StartsWith("studio-csrf=", StringComparison.Ordinal)),
                path + " must still set the studio-csrf cookie");
        }
    }

    [Test]
    public async Task KeptPagesAndApisAreUnchanged()
    {
        foreach (var page in new[] { "/workspace/", "/history/", "/optimizer/" })
        {
            Assert.AreEqual(HttpStatusCode.OK, (await _client.GetAsync(page)).StatusCode, page);
        }

        var health = await _client.GetAsync("/api/health");
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        Assert.AreEqual("{\"status\":\"ok\"}", (await health.Content.ReadAsStringAsync()).Trim());

        foreach (var api in new[]
                 {
                     "/api/results", "/api/runs", "/api/editor/files", "/api/workspace/strategies",
                     "/api/optimizations", "/api/history"
                 })
        {
            Assert.AreEqual(HttpStatusCode.OK, (await _client.GetAsync(api)).StatusCode, api);
        }
    }

    [Test]
    public async Task RemovedOldAssetsAreNotServedButSharedModulesStay()
    {
        using var client = NoRedirectClient();
        foreach (var asset in new[]
                 {
                     "/js/app.js", "/js/shell.js", "/js/sections/nsf.js", "/js/sections/optimizer.js",
                     "/backtest/backtest.js", "/backtest/backtest.css"
                 })
        {
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(asset)).StatusCode, asset);
        }

        // Shared modules and styles the workspace, history and optimizer pages reuse stay served.
        foreach (var asset in new[]
                 {
                     "/editor/editor.js", "/editor/editor.css", "/js/api.js", "/js/auth-session.js",
                     "/js/sections/metrics.js", "/optimizer/optimizer.js", "/css/studio.css"
                 })
        {
            Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync(asset)).StatusCode, asset);
        }
    }
}
