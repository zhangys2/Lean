using System.Net;
using System.Text.RegularExpressions;
using NUnit.Framework;
using static QuantConnect.WLStyle.Studio.Tests.HistoryTestSupport;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// Nothing shipped in the web root may be a test harness or act on its own. The browser smoke
/// lives under WLStyle.Studio.Tests and drives the real page from outside.
/// </summary>
[TestFixture]
public class HistoryShippedAssetTests
{
    private static string WebRoot => Path.GetFullPath(Path.Combine(
        ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio", "wwwroot"));

    private static readonly Regex HarnessName = new(@"(?<![a-z])smoke|selftest|harness|\.(sh|mjs|py|ps1)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Smoke markers and hooks. "(?&lt;![a-z])" keeps CSS colour names like whitesmoke out.</summary>
    private static readonly Regex HarnessContent = new(
        @"(?<![a-z])smoke|SMOKE_(PASS|FAIL|PENDING)|__\w*(Smoke|Test)\w*\s*=",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Synthetic input or dialog replacement: what an auto-acting page would need.</summary>
    private static readonly Regex AutoAction = new(
        @"\bwindow\.confirm\s*=|\bconfirm\s*=\s*\(|\balert\s*=|\.click\(\s*\)|\.submit\(\s*\)|requestSubmit\(|"
        + @"new\s+(Mouse|Pointer|Keyboard)Event|<iframe|dispatchEvent\(\s*new\s+Event\(\s*['""](change|click|submit)",
        RegexOptions.Compiled);

    [Test]
    public void ShippedWebRootHasNoSmokeHooksOrAutoActions()
    {
        // Scope: Studio app modules only. Vendored libraries under wwwroot/vendor/ (Monaco, etc.)
        // are third-party and are not History smoke surface.
        var files = Directory.GetFiles(WebRoot, "*", SearchOption.AllDirectories)
            .Where(path =>
            {
                var relative = Path.GetRelativePath(WebRoot, path).Replace('\\', '/');
                return relative != "vendor" && !relative.StartsWith("vendor/", StringComparison.Ordinal);
            })
            .ToArray();
        Assert.IsNotEmpty(files);
        var findings = new List<string>();
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(WebRoot, file).Replace('\\', '/');
            if (HarnessName.IsMatch(relative))
            {
                findings.Add(relative + ": harness file name");
            }
            var text = File.ReadAllText(file);
            if (HarnessContent.IsMatch(text))
            {
                findings.Add(relative + ": smoke marker or hook");
            }
            if (AutoAction.IsMatch(text))
            {
                findings.Add(relative + ": synthetic input or dialog replacement");
            }
        }
        CollectionAssert.IsEmpty(findings);
    }

    [Test]
    public void HistoryScriptMutatesOnlyFromTheDeleteClickHandler()
    {
        var script = File.ReadAllText(Path.Combine(WebRoot, "history", "history.js"));
        // The only top-level call on load is the read-only list render.
        var topLevel = script.Split('\n').Where(line => line.Length > 0 && !char.IsWhiteSpace(line[0])
                                                       && !line.StartsWith("//", StringComparison.Ordinal)
                                                       && !line.StartsWith("}", StringComparison.Ordinal)
                                                       && !Regex.IsMatch(line, @"^(const|let|class|function|async function|\$\('[\w-]+'\)\.addEventListener)\b|^\$\('"))
            .ToArray();
        CollectionAssert.AreEqual(new[] { "renderList().catch(showError);" }, topLevel.Select(line => line.Trim()));
        Assert.AreEqual(1, Regex.Matches(script, @"delete-token`, 'POST'").Count);
        Assert.AreEqual(1, Regex.Matches(script, @"method: 'DELETE'").Count);
        StringAssert.DoesNotContain("location.search", script, "no behaviour is driven from the URL");
        StringAssert.DoesNotContain("location.hash", script);
        StringAssert.DoesNotContain("${m.source}:${m.key}", script, "metric key already includes the source prefix");
        StringAssert.Contains("m.key", script);
    }

    [Test]
    public void WorkspaceTopBarLinksToOptimizerAndHistory()
    {
        // PR4: the workspace page is the home page; its navigation is Workspace · Optimizer ·
        // History. The old shell top bar this test pinned is removed.
        var html = File.ReadAllText(Path.Combine(WebRoot, "workspace", "index.html"));
        StringAssert.Contains("href=\"../history/\"", html);
        StringAssert.Contains("id=\"nav-history\"", html);
        StringAssert.Contains("href=\"../optimizer/\"", html);
        StringAssert.Contains("id=\"nav-optimizer\"", html);
    }

    [Test]
    public async Task NoSmokeEntryPointIsServed()
    {
        await using var host = await Host.StartAsync(contentRoot: Path.GetDirectoryName(WebRoot));
        foreach (var path in new[] { "/history/smoke.html", "/history/smoke-chromium.sh", "/history/smoke.html?base=x" })
        {
            Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync(path)).StatusCode, path);
        }
        Assert.AreEqual(HttpStatusCode.OK, (await host.Client.GetAsync("/history/index.html")).StatusCode);
    }
}
