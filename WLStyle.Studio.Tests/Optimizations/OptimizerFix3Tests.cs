using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.OptimizerImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

/// <summary>Regression tests for the PR #15 round-3 review. Every test here fails on 18acf1c46.</summary>
[TestFixture]
public class OptimizerFix3Tests
{
    private ScratchRoots _scratch;

    [SetUp]
    public void SetUp() => _scratch = ResultsTestSupport.NewScratch();

    [TearDown]
    public async Task TearDownAsync()
    {
        Client?.Dispose();
        if (App != null)
        {
            await App.StopAsync();
            await App.DisposeAsync();
        }
        Directory.Delete(_scratch.Parent, recursive: true);
    }

    private HttpClient Client { get; set; }
    private WebApplication App { get; set; }

    private static string WwwrootPath(params string[] parts) => Path.GetFullPath(Path.Combine(
        new[] { ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio", "wwwroot" }
            .Concat(parts).ToArray()));

    private async Task StartHost(params string[] fixtures)
    {
        foreach (var fixture in fixtures)
        {
            OptimizerFixture.Stage(_scratch, fixture, fixture);
        }
        // Static files are served from ContentRoot/wwwroot; stage a copy for GET /.
        CopyDirectory(WwwrootPath(), Path.Combine(_scratch.ContentRoot, "wwwroot"));
        var builder = StudioHost.CreateBuilder(Array.Empty<string>(), _scratch.ContentRoot);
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
        App = StudioHost.Build(builder);
        await App.StartAsync();
        Client = new HttpClient { BaseAddress = new Uri(App.Urls.First()) };
    }

    [Test]
    public async Task Fix3_ShellOptimizerTabMountsNewModule()
    {
        await StartHost();
        var response = await Client.GetAsync("/");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        StringAssert.Contains("/optimizer/optimizer.js", html);
        var section = File.ReadAllText(WwwrootPath("js", "sections", "optimizer.js"));
        StringAssert.Contains("/optimizer/optimizer.js", section);
        StringAssert.Contains("mountOptimizer", section);
        Assert.IsFalse(section.Contains("PR #9 not merged"), "the provisional placeholder must be gone");
        var app = File.ReadAllText(WwwrootPath("js", "app.js"));
        StringAssert.Contains("mountOptimizer", app);
    }

    [Test]
    public async Task Fix3_ListBuildsNoAttemptObjectsAcrossMultipleRuns()
    {
        await StartHost(OptimizerFixture.Synthetic, OptimizerFixture.MissingAxis);
        var property = typeof(OptimizerImporter).GetProperty("AttemptsMaterialized",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.IsNotNull(property, "the importer must expose an attempt-materialization counter");
        var importer = new OptimizerImporter(_scratch.Paths,
            new RootedPathResolver(_scratch.Paths), new ConfigurationBuilder().Build());
        var entries = importer.List();
        Assert.AreEqual(2, entries.Count, "the listing must cover both staged runs");
        Assert.AreEqual(0, (int)property.GetValue(importer), "List() must build no attempt objects");

        var page = typeof(OptimizerImporter).GetMethod("ImportPage", BindingFlags.Instance | BindingFlags.Public);
        Assert.IsNotNull(page);
        page.Invoke(importer, new object[] { OptimizerFixture.Synthetic, 0, 1 });
        Assert.Greater((int)property.GetValue(importer), 0,
            "the counter must prove that page reads do build attempts");
    }

    [Test]
    public void Fix3_StaleErrorsAreDiscarded()
    {
        var js = File.ReadAllText(WwwrootPath("optimizer", "optimizer.js"));
        StringAssert.Contains("stale errors", js);
        var index = js.IndexOf("catch (error)", StringComparison.Ordinal);
        Assert.Greater(index, -1);
        var catchBlock = js.Substring(index, Math.Min(400, js.Length - index));
        StringAssert.Contains("generation", catchBlock);
    }

    [Test]
    public void Fix3_PagerIsDisabledWhileLoading()
    {
        var js = File.ReadAllText(WwwrootPath("optimizer", "optimizer.js"));
        StringAssert.Contains("pagerBusy", js);
        StringAssert.Contains("disabled = true", js);
    }

    [Test]
    public void Fix3_AxisSortUsesExactDecimalStrings()
    {
        var js = File.ReadAllText(WwwrootPath("optimizer", "optimizer.js"));
        StringAssert.Contains("compareDecimalStrings", js);
        StringAssert.Contains("axisSortValues", js);
        Assert.IsFalse(js.Contains("parseFloat"));
    }

    [Test]
    public void Fix3b_PagerGuardDoesNotBlockRunSwitch()
    {
        var js = File.ReadAllText(WwwrootPath("optimizer", "optimizer.js"));
        StringAssert.Contains("async function loadPage(nextOffset, mine = generation, fromPager = false)", js);
        StringAssert.Contains("if (fromPager && pagerBusy) return;", js);
        StringAssert.Contains("const ticket = ++pageRequest;", js);
        StringAssert.Contains("ticket !== pageRequest", js);
        StringAssert.Contains("await loadPage(0, mine, false);", js);
        StringAssert.Contains("loadPage(offset - PAGE_SIZE, generation, true)", js);
        StringAssert.Contains("loadPage(offset + PAGE_SIZE, generation, true)", js);
        Assert.IsFalse(js.Contains("canonicalAxisValue"), "the dead helper must be removed");
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.TopDirectoryOnly))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}
