using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// P5H-4: the form-level required rule and the future-start preflight. The required test drives the
/// real <c>backtest.js</c> in headless Chromium (constraint validation + submit), not a string match.
/// </summary>
[TestFixture]
public class Form4RequiredSubmitTests
{
    private const string NoPublished = "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4HooksRegressionAlgorithm";

    [Test]
    public void UnpublishedStrategyBlankBaseKeysSubmitWithoutOverrides()
    {
        var roots = BacktestTestSupport.NewScratch("p5h4-form-required");
        var catalog = new StrategyCatalog(roots.Paths, new Security.RootedPathResolver(roots.Paths),
            BacktestTestSupport.FixtureOptions());
        var strategies = catalog.List();
        Assert.IsNotEmpty(strategies, "the catalog must publish the form's strategies");
        var json = JsonSerializer.Serialize(strategies, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var script = File.ReadAllText(Path.Combine(
            BacktestTestSupport.RepoRoot, "WLStyle.Studio", "wwwroot", "backtest", "backtest.js"));
        var dir = Path.Combine(roots.Results, "form");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "backtest.js"), script);
        var strategyLiteral = JsonSerializer.Serialize(NoPublished);
        var html = $$"""
        <!doctype html><html><body>
        <form id="run-form">
          <select id="strategy"></select>
          <input id="symbols"><select id="resolution"></select>
          <input id="startDate"><input id="endDate"><input id="startingCapital"><input id="marginFactor">
          <select id="sizer"></select><input id="sizerAmount"><input id="commissionPerShare"><input id="slippagePercent">
          <div id="parameter-note"></div><div id="parameters"></div><div id="runnable-note"></div>
          <div id="form-error"></div><div id="gap-note"></div><div id="events"></div>
          <div id="run-summary"></div><div id="result-link"></div>
          <button id="start" type="submit">Run</button><button id="cancel" type="button">Cancel</button>
        </form>
        <div id="result"></div>
        <script>
          window.__posts = [];
          window.__strategies = {{json}};
          window.fetch = async (path, options) => {
            if (options && options.method === 'POST') window.__posts.push({ path, body: options.body });
            const payload = options && options.method === 'POST'
              ? JSON.stringify({ id: 'run-1' }) : JSON.stringify(window.__strategies);
            return { ok: true, text: async () => payload };
          };
        </script>
        <script src="backtest.js"></script>
        <script>
          (async () => {
            const sel = document.getElementById('strategy');
            for (let i = 0; i < 200 && sel.options.length === 0; i++) await new Promise(r => setTimeout(r, 20));
            sel.value = {{strategyLiteral}};
            sel.dispatchEvent(new Event('change'));
            const form = document.getElementById('run-form');
            const valid = form.checkValidity();
            const before = window.__posts.length;
            form.requestSubmit();
            await new Promise(r => setTimeout(r, 100));
            const posted = window.__posts.length - before;
            const body = posted ? JSON.parse(window.__posts[window.__posts.length - 1].body) : null;
            document.getElementById('result').textContent =
              JSON.stringify({ valid, posted, body, options: sel.options.length });
          })();
        </script>
        </body></html>
        """;
        var htmlPath = Path.Combine(dir, "form.html");
        File.WriteAllText(htmlPath, html);
        var chromium = Environment.GetEnvironmentVariable("CHROME_BIN") ?? "/snap/bin/chromium";
        if (!File.Exists(chromium))
        {
            Assert.Inconclusive("chromium not found: set CHROME_BIN");
        }
        var psi = new ProcessStartInfo
        {
            FileName = chromium,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("--headless");
        psi.ArgumentList.Add("--no-sandbox");
        psi.ArgumentList.Add("--disable-gpu");
        psi.ArgumentList.Add("--allow-file-access-from-files");
        psi.ArgumentList.Add("--virtual-time-budget=10000");
        psi.ArgumentList.Add("--dump-dom");
        psi.ArgumentList.Add(new Uri(htmlPath).AbsoluteUri);
        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(60_000))
        {
            proc.Kill(entireProcessTree: true);
            proc.WaitForExit();
            Assert.Fail("chromium did not exit within 60 seconds");
        }
        var dom = stdoutTask.GetAwaiter().GetResult();
        stderrTask.GetAwaiter().GetResult();
        var match = Regex.Match(dom, "<div id=\"result\">([^<]*)</div>");
        Assert.IsTrue(match.Success, "no result marker in DOM: " + dom);
        var result = JsonDocument.Parse(match.Groups[1].Value).RootElement;
        Assert.IsTrue(result.GetProperty("valid").GetBoolean(),
            "blank base keys must be submittable for an unpublished strategy: " + match.Groups[1].Value);
        Assert.AreEqual(1, result.GetProperty("posted").GetInt32(),
            "the submit listener must run and post the blank request");
        var body = result.GetProperty("body");
        Assert.AreEqual(NoPublished, body.GetProperty("strategy").GetString());
        Assert.IsFalse(body.EnumerateObject().Any(property => property.Name.StartsWith("wl-", StringComparison.Ordinal)),
            "a blank request must not carry wl-* overrides: " + body);
    }

    [Test]
    public async Task FutureStartWithBlankEndIsRejectedBeforeAllocation()
    {
        var roots = BacktestTestSupport.NewScratch("p5h4-future-start");
        var before = Directory.GetDirectories(roots.Results).Length;
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var settings = new BacktestSettings
        {
            Strategy = NoPublished,
            Dataset = "local-lean",
            StartDate = "2099-01-01"
        };
        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(before, Directory.GetDirectories(roots.Results).Length,
            "a rejected future start must not allocate a run folder");
    }
}