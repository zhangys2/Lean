using System.Net;
using System.Text.Json;
using NUnit.Framework;
using static QuantConnect.WLStyle.Studio.Tests.HistoryTestSupport;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class HistoryListTests
{
    [Test]
    public async Task ListSortingIsStableWithExplicitTieBreaks()
    {
        await using var host = await Host.StartAsync();
        // Creation order is deliberately unrelated to the expected order. Two runs share a
        // timestamp so the id tie-break, not filesystem enumeration, decides their place.
        Stage(host.Scratch, new HistoryRunSpec("run-d", "zeta", "Completed", Start: "2013-10-07T10:00:00Z", End: "2013-10-07T11:00:00Z"));
        Stage(host.Scratch, new HistoryRunSpec("run-b", "alpha", "Completed", Start: "2013-10-07T10:00:00Z", End: "2013-10-07T11:00:00Z"));
        Stage(host.Scratch, new HistoryRunSpec("run-a", "alpha", "Completed", Start: "2013-10-07T09:00:00Z", End: "2013-10-07T10:00:00Z"));
        Stage(host.Scratch, new HistoryRunSpec("run-c", "zeta", "Failed", Start: "2013-10-07T12:00:00Z", End: "2013-10-07T13:00:00Z"));

        var first = Parse(await host.Client.GetStringAsync("/api/history?sort=date-desc"));
        CollectionAssert.AreEqual(new[] { "run-c", "run-b", "run-d", "run-a" }, Ids(first));

        var second = Parse(await host.Client.GetStringAsync("/api/history?sort=date-desc"));
        CollectionAssert.AreEqual(Ids(first), Ids(second), "repeated reads must not move rows");

        var byStrategy = Parse(await host.Client.GetStringAsync("/api/history?sort=strategy-asc"));
        CollectionAssert.AreEqual(new[] { "run-a", "run-b", "run-c", "run-d" }, Ids(byStrategy));

        var byId = Parse(await host.Client.GetStringAsync("/api/history?sort=id-asc"));
        CollectionAssert.AreEqual(new[] { "run-a", "run-b", "run-c", "run-d" }, Ids(byId));

        var rejected = await host.Client.GetAsync("/api/history?sort=unknown-key");
        Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Test]
    public async Task ListFiltersByStrategyStatusDateAndRawParameter()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec(
            "keep", "Momentum", "Completed", Start: "2013-10-07T10:00:00Z", End: "2013-10-07T11:00:00Z",
            Parameters: new Dictionary<string, string> { ["Period"] = "10" }));
        Stage(host.Scratch, new HistoryRunSpec(
            "other-strategy", "MeanReversion", "Completed", Start: "2013-10-07T10:00:00Z"));
        Stage(host.Scratch, new HistoryRunSpec(
            "other-status", "Momentum", "Failed", Start: "2013-10-07T10:00:00Z", End: "2013-10-07T11:00:00Z"));
        Stage(host.Scratch, new HistoryRunSpec(
            "other-date", "Momentum", "Completed", Start: "2014-01-02T10:00:00Z"));

        CollectionAssert.AreEqual(new[] { "other-date", "keep", "other-status" },
            Ids(Parse(await host.Client.GetStringAsync("/api/history?strategy=momen"))));
        CollectionAssert.AreEqual(new[] { "keep" },
            Ids(Parse(await host.Client.GetStringAsync("/api/history?status=completed&strategy=Momentum&from=2013-10-07&to=2013-10-07"))));
        CollectionAssert.AreEqual(new[] { "keep" },
            Ids(Parse(await host.Client.GetStringAsync("/api/history?parameter=Period%3D10"))));
        // A comma-separated strategy filter is an OR of substring matches.
        CollectionAssert.AreEqual(new[] { "other-date", "other-strategy", "keep", "other-status" },
            Ids(Parse(await host.Client.GetStringAsync("/api/history?strategy=momentum,meanreversion".Replace(",", "%2C")))));

        var row = Parse(await host.Client.GetStringAsync("/api/history?strategy=Momentum")).EnumerateArray()
            .First(run => run.Get("id").GetString() == "keep");
        StringAssert.Contains("not recorded by source", row.Get("sourceHashReason").GetString());
        Assert.AreEqual(64, row.Get("resultHash").GetString().Length,
            "the immutable result artifact has a stable identity hash");
    }

    [Test]
    public async Task RestartPreservesTheRunListAndArtifactIdentity()
    {
        var scratch = HistoryTestSupport.NewScratch();
        try
        {
            Stage(scratch, new HistoryRunSpec("persisted", "local", "Completed"));
            Stage(scratch, new HistoryRunSpec("persisted-2", "local", "Failed"));
            var hashesBefore = HashTree(scratch);
            string before;
            await using (var first = await Host.StartAsync(scratch))
            {
                before = await first.Client.GetStringAsync("/api/history");
                Assert.AreEqual(2, Parse(before).EnumerateArray().Count(),
                    "the results-root runner lock must not appear as a history row");
            }
            // A fresh host instance (no persisted index, no shared in-memory state) sees the same list.
            await using (var second = await Host.StartAsync(scratch))
            {
                Assert.AreEqual(before, await second.Client.GetStringAsync("/api/history"));
            }
            // The lease file may remain on disk after shutdown; it is not a run artifact.
            Assert.IsTrue(File.Exists(Path.Combine(scratch.Results, ".studio-runner.lock")));
            CollectionAssert.AreEqual(hashesBefore, HashTree(scratch));
        }
        finally
        {
            if (Directory.Exists(scratch.Parent))
            {
                Directory.Delete(scratch.Parent, recursive: true);
            }
        }
    }

    [Test]
    public async Task HistoryPageIsServedWithTheSharedStudioStyle()
    {
        var studioRoot = Path.GetFullPath(Path.Combine(
            ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio"));
        await using var host = await Host.StartAsync(contentRoot: studioRoot);
        var response = await host.Client.GetAsync("/history/");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        StringAssert.Contains("Studio — history", html);
        StringAssert.Contains("../css/studio.css", html);
        StringAssert.Contains("history.js", html);
    }

    private static string[] Ids(JsonElement list) =>
        list.EnumerateArray().Select(item => item.Get("id").GetString()).ToArray();
}
