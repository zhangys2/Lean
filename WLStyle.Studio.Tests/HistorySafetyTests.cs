using System.Net;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.History;
using static QuantConnect.WLStyle.Studio.Tests.HistoryTestSupport;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class HistorySafetyTests
{
    private static readonly IReadOnlyList<HistoryCurveSpec> Curve = new[]
    {
        new HistoryCurveSpec("2013-10-07T10:00:00Z", 100000m, 0m, 0m),
        new HistoryCurveSpec("2013-10-07T10:05:00Z", 100100m, -5m, -0.005m)
    };

    private static async Task<string> Issue(Host host, string id, string csrf)
    {
        var response = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, $"/api/history/{id}/delete-token", csrf, body: new { }));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        StringAssert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? "");
        return Parse(await response.Content.ReadAsStringAsync()).Get("token").GetString();
    }

    [Test]
    public async Task NonTerminalOwnershipManifestIsRefusedWithRunActive()
    {
        await using var host = await Host.StartAsync();
        var run = Path.Combine(host.Scratch.Results, "busy");
        Stage(host.Scratch, new HistoryRunSpec("busy", Curve: Curve, ManifestStatus: "Running"));
        var csrf = await host.CsrfAsync();

        var busy = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/busy/delete-token", csrf, body: new { }));
        Assert.AreEqual(HttpStatusCode.Conflict, busy.StatusCode);
        var body = Parse(await busy.Content.ReadAsStringAsync());
        Assert.AreEqual("run-active", body.Get("error").GetString());
        Assert.AreEqual("busy", body.Get("id").GetString());
        Assert.IsTrue(Directory.Exists(run));

        File.WriteAllText(Path.Combine(run, ".run-owned"), "{\"status\":\"Completed\"}");
        var inert = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/busy/delete-token", csrf, body: new { }));
        Assert.AreEqual(HttpStatusCode.OK, inert.StatusCode);
    }

    [Test]
    public async Task LeaseHolderCanRefuseADelete()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("leased", Curve: Curve));
        var previous = GetSeam<Func<string, bool?>>(typeof(RunFolderDeleter), "LeaseActive");
        SetSeam(typeof(RunFolderDeleter), "LeaseActive", (Func<string, bool?>)(_ => true));
        try
        {
            var csrf = await host.CsrfAsync();
            var response = await host.Client.SendAsync(host.Mutate(
                HttpMethod.Post, "/api/history/leased/delete-token", csrf, body: new { }));
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
            Assert.AreEqual("run-active",
                Parse(await response.Content.ReadAsStringAsync()).Get("error").GetString());
        }
        finally
        {
            SetSeam(typeof(RunFolderDeleter), "LeaseActive", previous);
        }
    }

    [Test]
    public async Task ConcurrentDeletesProduceExactlyOneSuccess()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("raced", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var first = await Issue(host, "raced", csrf);
        var secondToken = await Issue(host, "raced", csrf);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        Action<string> hook = _ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };
        SetSeam(typeof(RunFolderDeleter), "BeforeRenameHook", hook);
        try
        {
            var firstRequest = Task.Run(() => host.Client.SendAsync(host.Mutate(
                HttpMethod.Delete, "/api/history/raced", csrf, confirmToken: first)));
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)), "first delete reached the rename seam");
            var loser = await host.Client.SendAsync(host.Mutate(
                HttpMethod.Delete, "/api/history/raced", csrf, confirmToken: secondToken));
            Assert.AreEqual(HttpStatusCode.Conflict, loser.StatusCode);
            Assert.AreEqual("run-active",
                Parse(await loser.Content.ReadAsStringAsync()).Get("error").GetString());
            release.Set();
            var winner = await firstRequest;
            Assert.AreEqual(HttpStatusCode.OK, winner.StatusCode);
        }
        finally
        {
            release.Set();
            SetSeam(typeof(RunFolderDeleter), "BeforeRenameHook", null);
        }
    }

    [Test]
    public async Task DirectorySwappedForSymlinkBeforeRenameLeavesOutsideSentinelUntouched()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("swapped", Curve: Curve));
        var outside = Path.Combine(host.Scratch.Parent, "outside");
        Directory.CreateDirectory(outside);
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "do not touch");
        var before = File.ReadAllBytes(sentinel);
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "swapped", csrf);

        var backup = Path.Combine(host.Scratch.Results, "swapped-backup");
        Action<string> hook = path =>
        {
            Directory.Move(path, backup);
            Directory.CreateSymbolicLink(path, outside);
        };
        SetSeam(typeof(RunFolderDeleter), "BeforeRenameHook", hook);
        try
        {
            var refused = await host.Client.SendAsync(host.Mutate(
                HttpMethod.Delete, "/api/history/swapped", csrf, confirmToken: token));
            Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(sentinel));
            Assert.IsTrue(File.Exists(sentinel));
            Assert.IsTrue(Directory.Exists(backup), "the real run was only moved by the test seam");
        }
        finally
        {
            SetSeam(typeof(RunFolderDeleter), "BeforeRenameHook", null);
            var link = Path.Combine(host.Scratch.Results, "swapped");
            if (new DirectoryInfo(link).LinkTarget != null)
            {
                Directory.Delete(link);
            }
            if (Directory.Exists(backup))
            {
                Directory.Move(backup, link);
            }
        }
    }

    [Test]
    public async Task FileSwappedForSymlinkDuringPurgeLeavesTrashEntryAndSentinelIntact()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("purged", Curve: Curve));
        var outside = Path.Combine(host.Scratch.Parent, "outside");
        Directory.CreateDirectory(outside);
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "keep");
        var before = File.ReadAllBytes(sentinel);
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "purged", csrf);

        Action<string> hook = trashEntry =>
        {
            var file = Directory.GetFiles(trashEntry, "*", SearchOption.AllDirectories)[0];
            File.Delete(file);
            File.CreateSymbolicLink(file, sentinel);
        };
        SetSeam(typeof(RunFolderDeleter), "BeforePurgeHook", hook);
        try
        {
            var deleted = await host.Client.SendAsync(host.Mutate(
                HttpMethod.Delete, "/api/history/purged", csrf, confirmToken: token));
            Assert.AreEqual(HttpStatusCode.OK, deleted.StatusCode,
                "the atomic rename already removed the run from history");
            var trash = Path.Combine(host.Scratch.Results, ".studio-trash");
            Assert.IsTrue(Directory.Exists(trash) && Directory.GetDirectories(trash).Length == 1,
                "a doubtful trash entry is left in place");
            CollectionAssert.AreEqual(before, File.ReadAllBytes(sentinel));
        }
        finally
        {
            SetSeam(typeof(RunFolderDeleter), "BeforePurgeHook", null);
        }
    }

    [Test]
    public async Task ConfirmationTravelsOnlyInTheHeader()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("header-only", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "header-only", csrf);

        var queryOnly = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/header-only?token=" + token, csrf));
        Assert.AreEqual(HttpStatusCode.BadRequest, queryOnly.StatusCode);
        var body = Parse(await queryOnly.Content.ReadAsStringAsync());
        Assert.AreEqual("invalid confirmation token", body.Get("error").GetString());
        StringAssert.Contains("header", body.Get("reason").GetString());
        Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "header-only")));

        var header = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/header-only", csrf, confirmToken: token));
        Assert.AreEqual(HttpStatusCode.OK, header.StatusCode);
        Assert.IsFalse(new Uri(host.BaseUrl + "/api/history/header-only").Query.Contains(token,
            StringComparison.Ordinal));
    }

    [Test]
    public async Task WholeRunChangeInvalidatesTheConfirmation()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("changed", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "changed", csrf);
        File.WriteAllText(Path.Combine(run, "notes.json"), "{}");

        var refused = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/changed", csrf, confirmToken: token));
        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.AreEqual("run-changed",
            Parse(await refused.Content.ReadAsStringAsync()).Get("error").GetString());
        Assert.IsTrue(Directory.Exists(run));
    }

    [Test]
    public async Task ExpiredAndReplayedTokensAreRefusedWithFakeClock()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("expiring", Curve: Curve));
        Stage(host.Scratch, new HistoryRunSpec("replay", Curve: Curve));
        // Literal canonical root: the scratch tree has no aliases. Keeps this test compilable
        // against the reviewed commit for the old-code proof.
        var original = GetSeam<Func<DateTimeOffset>>(typeof(DeleteConfirmationStore), "Clock");
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        SetSeam(typeof(DeleteConfirmationStore), "Clock", (Func<DateTimeOffset>)(() => now));
        try
        {
            var csrf = await host.CsrfAsync();
            var expiring = await Issue(host, "expiring", csrf);
            var replayFirst = await Issue(host, "replay", csrf);
            var replaySecond = await Issue(host, "replay", csrf);

            now = now.AddMinutes(3);
            var expired = await host.Client.SendAsync(host.Mutate(
                HttpMethod.Delete, "/api/history/expiring", csrf, confirmToken: expiring));
            Assert.AreEqual(HttpStatusCode.Forbidden, expired.StatusCode);
            Assert.AreEqual("expired",
                Parse(await expired.Content.ReadAsStringAsync()).Get("reason").GetString());

            now = now.AddMinutes(-3);
            var first = await host.Client.SendAsync(host.Mutate(
                HttpMethod.Delete, "/api/history/replay", csrf, confirmToken: replayFirst));
            Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
            var replay = await host.Client.SendAsync(host.Mutate(
                HttpMethod.Delete, "/api/history/replay", csrf, confirmToken: replaySecond));
            Assert.IsTrue(replay.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound,
                "the replayed token cannot act on the retired run");
            Assert.IsFalse(Directory.Exists(Path.Combine(host.Scratch.Results, "replay")));
        }
        finally
        {
            SetSeam(typeof(DeleteConfirmationStore), "Clock", original);
        }
    }
}
