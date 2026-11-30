using System.Net;
using System.Text.Json;
using NUnit.Framework;
using static QuantConnect.WLStyle.Studio.Tests.HistoryTestSupport;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class HistoryDeleteTests
{
    private static readonly IReadOnlyList<HistoryCurveSpec> Curve = new[]
    {
        new HistoryCurveSpec("2013-10-07T10:00:00Z", 100000m, 0m, 0m)
    };

    [Test]
    public async Task DeleteRequiresAnIssuedTokenAndConsumesItOnUse()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("remove-me", Curve: Curve));
        Stage(host.Scratch, new HistoryRunSpec("keep-me", Curve: Curve));
        var csrf = await host.CsrfAsync();

        var withoutToken = await host.Client.SendAsync(
            host.Mutate(HttpMethod.Delete, "/api/history/remove-me", csrf));
        Assert.AreEqual(HttpStatusCode.BadRequest, withoutToken.StatusCode,
            "a DELETE without a confirmation token must be refused");
        Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "remove-me")));

        var issued = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/remove-me/delete-token", csrf, body: new { }));
        Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode,
            await issued.Content.ReadAsStringAsync());
        var token = Parse(await issued.Content.ReadAsStringAsync()).Get("token").GetString();
        Assert.IsNotEmpty(token);
        Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "remove-me")),
            "issuing a token must not touch the run folder");

        var wrong = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/remove-me", csrf, confirmToken: "wrong-token"));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "remove-me")));

        var deleted = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/remove-me", csrf, confirmToken: token));
        Assert.AreEqual(HttpStatusCode.OK, deleted.StatusCode,
            await deleted.Content.ReadAsStringAsync());
        Assert.IsFalse(Directory.Exists(Path.Combine(host.Scratch.Results, "remove-me")));
        Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "keep-me")));

        // The used token cannot authorize a second, different run.
        var replay = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/keep-me", csrf, confirmToken: token));
        Assert.AreEqual(HttpStatusCode.Forbidden, replay.StatusCode);
        Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "keep-me")));
    }

    [Test]
    public async Task DeleteRefusesTraversalSymlinksAndUnknownIds()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("guarded", Curve: Curve));
        var csrf = await host.CsrfAsync();

        var traversal = await host.SendRawPostAsync("/api/history/%2e%2e/delete-token", csrf);
        Assert.AreEqual(HttpStatusCode.BadRequest, traversal,
            "an encoded dot segment must be rejected by A1 before routing");
        Assert.AreEqual(HttpStatusCode.BadRequest,
            await host.SendRawPostAsync("/api/history/../delete-token", csrf),
            "a literal dot segment must be rejected by A1 before routing");

        var unknown = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/does-not-exist/delete-token", csrf, body: new { }));
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        var outside = Path.Combine(host.Scratch.Parent, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "keep me");
        var alias = Path.Combine(host.Scratch.Results, "alias");
        Directory.CreateSymbolicLink(alias, outside);
        var aliased = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/alias/delete-token", csrf, body: new { }));
        Assert.AreEqual(HttpStatusCode.BadRequest, aliased.StatusCode);
        Assert.IsTrue(File.Exists(Path.Combine(outside, "secret.txt")));

        // A link planted inside a run after the token was issued must be refused at DELETE time.
        var run = Path.Combine(host.Scratch.Results, "guarded");
        var issued = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/guarded/delete-token", csrf, body: new { }));
        var token = Parse(await issued.Content.ReadAsStringAsync()).Get("token").GetString();
        var link = Path.Combine(run, "escape-link");
        File.CreateSymbolicLink(link, Path.Combine(outside, "secret.txt"));
        try
        {
            var refused = await host.Client.SendAsync(host.Mutate(
                HttpMethod.Delete, "/api/history/guarded", csrf, confirmToken: token));
            Assert.IsTrue(refused.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict,
                "a symlink either changes the inventory or fails path validation; no deletion occurs");
            Assert.IsTrue(Directory.Exists(run));
            Assert.IsTrue(File.Exists(link));
            Assert.AreEqual("keep me", File.ReadAllText(Path.Combine(outside, "secret.txt")));
        }
        finally
        {
            File.Delete(link);
        }
    }

    [Test]
    public async Task HistoryMutationsRequireOriginAndCsrf()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("secure", Curve: Curve));
        var csrf = await host.CsrfAsync();

        var noCsrfPost = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/secure/delete-token", null));
        Assert.AreEqual(HttpStatusCode.Forbidden, noCsrfPost.StatusCode);
        var wrongOriginPost = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/secure/delete-token", csrf, origin: "http://evil.example"));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongOriginPost.StatusCode);
        var wrongCsrfPost = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/secure/delete-token", "wrong-csrf"));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongCsrfPost.StatusCode);
        var allowedPost = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/secure/delete-token", csrf));
        Assert.AreEqual(HttpStatusCode.OK, allowedPost.StatusCode,
            "a valid CSRF/origin must reach the history endpoint, not the framework 404");
        var token = Parse(await allowedPost.Content.ReadAsStringAsync()).Get("token").GetString();

        var noCsrfDelete = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/secure", null, confirmToken: token));
        Assert.AreEqual(HttpStatusCode.Forbidden, noCsrfDelete.StatusCode);
        var wrongOriginDelete = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/secure", csrf, origin: "http://evil.example",
            confirmToken: token));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongOriginDelete.StatusCode);
        Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "secure")));

        // The same valid token then succeeds when CSRF and origin are correct.
        var deleted = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/secure", csrf, confirmToken: token));
        Assert.AreEqual(HttpStatusCode.OK, deleted.StatusCode, await deleted.Content.ReadAsStringAsync());
        Assert.IsFalse(Directory.Exists(Path.Combine(host.Scratch.Results, "secure")));
    }

    [Test]
    public async Task HistoryMutationsRequireSessionInRemoteMode()
    {
        await using var host = await Host.StartAsync(remote: true);
        Stage(host.Scratch, new HistoryRunSpec("remote-secure", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var blocked = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/remote-secure/delete-token", csrf));
        Assert.AreEqual(HttpStatusCode.Unauthorized, blocked.StatusCode);

        var login = await host.LoginAsync();
        Assert.IsTrue(login is HttpStatusCode.OK or HttpStatusCode.NoContent, login.ToString());
        csrf = await host.CsrfAsync();
        var issued = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/remote-secure/delete-token", csrf));
        Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode, await issued.Content.ReadAsStringAsync());
        var token = Parse(await issued.Content.ReadAsStringAsync()).Get("token").GetString();
        var deleted = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/remote-secure", csrf, confirmToken: token));
        Assert.AreEqual(HttpStatusCode.OK, deleted.StatusCode, await deleted.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task ListCompareAndRefusedDeletesLeaveSourcesByteIdentical()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("immutable-a",
            Parameters: new Dictionary<string, string> { ["Period"] = "10" }, Curve: Curve));
        Stage(host.Scratch, new HistoryRunSpec("immutable-b",
            Parameters: new Dictionary<string, string> { ["Period"] = "20" }, Curve: Curve));
        Assert.IsTrue(File.Exists(Path.Combine(host.Scratch.Results, ".studio-runner.lock")));
        var before = HashTree(host.Scratch);
        Assert.IsFalse(before.Keys.Any(key => key.StartsWith('.') || key.Contains("/.")),
            "reserved results-root entries are outside history artifact identity");

        var list = await host.Client.GetAsync("/api/history");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);
        var listed = Parse(await list.Content.ReadAsStringAsync()).EnumerateArray()
            .First(row => row.Get("id").GetString() == "immutable-a");
        Assert.AreEqual(64, listed.Get("resultHash").GetString().Length);

        var compare = await host.Client.GetAsync("/api/history/compare?a=immutable-a&b=immutable-b");
        Assert.AreEqual(HttpStatusCode.OK, compare.StatusCode);
        var csrf = await host.CsrfAsync();
        var issued = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Post, "/api/history/immutable-a/delete-token", csrf, body: new { }));
        Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);
        var token = Parse(await issued.Content.ReadAsStringAsync()).Get("token").GetString();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/immutable-a", csrf, confirmToken: "not-the-token"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/immutable-a", null, confirmToken: token))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/immutable-a", csrf, confirmToken: token + "x"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, await host.SendRawPostAsync(
            "/api/history/%2e%2e/delete-token", csrf));

        CollectionAssert.AreEqual(before, HashTree(host.Scratch),
            "list, compare and refused deletes must be byte-identical to the sources");
        Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "immutable-a")));
        Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "immutable-b")));
    }
}
