using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class StudioHostTests
{
    [Test]
    public void BindingRejectsHostnamesWildcardsAndNonLoopbackLocalAddresses()
    {
        foreach (var wildcard in new[] { "0.0.0.0", "::", "[::]", "::0", "0:0:0:0:0:0:0:0", "::ffff:0.0.0.0", "0" })
        {
            Assert.IsTrue(StudioBinding.IsWildcard(wildcard), wildcard);
        }

        var local = StudioBinding.Resolve(new StudioOptions());
        Assert.IsTrue(IPAddress.IsLoopback(local.Address));
        Assert.AreEqual(5080, local.Port);

        Assert.Throws<InvalidOperationException>(() => StudioBinding.Resolve(new StudioOptions
        {
            Bind = "100.64.0.5"
        }), "local mode must not bind a Tailscale address without opt-in");
        Assert.Throws<InvalidOperationException>(() => StudioBinding.Resolve(new StudioOptions
        {
            RemoteAccessEnabled = true,
            RemoteBind = "dell.tailnet.ts.net"
        }), "hostnames are not IP literals");
        Assert.Throws<InvalidOperationException>(() => StudioBinding.Resolve(new StudioOptions
        {
            RemoteAccessEnabled = true,
            RemoteBind = "192.168.1.10"
        }), "remote is restricted to Tailscale ranges");
        Assert.Throws<InvalidOperationException>(() => StudioBinding.Resolve(new StudioOptions
        {
            RemoteAccessEnabled = true,
            RemoteBind = "100.64.0.5",
            Port = 70000
        }), "port must be valid");

        var v4 = StudioBinding.Resolve(new StudioOptions
        {
            RemoteAccessEnabled = true, RemoteBind = "100.64.0.5", Port = 5081
        });
        Assert.AreEqual(IPAddress.Parse("100.64.0.5"), v4.Address);
        var v6 = StudioBinding.Resolve(new StudioOptions
        {
            RemoteAccessEnabled = true, RemoteBind = "fd7a:115c:a1e0::1"
        });
        Assert.AreEqual(IPAddress.Parse("fd7a:115c:a1e0::1"), v6.Address);
    }

    [Test]
    public void RemoteModeLoopbackIsAllowedOnlyThroughTheInternalTestHook()
    {
        Assert.Throws<InvalidOperationException>(() => StudioBinding.Resolve(new StudioOptions
        {
            RemoteAccessEnabled = true, RemoteBind = "127.0.0.1"
        }));

        var previous = StudioBinding.AllowLoopbackInRemoteMode;
        try
        {
            StudioBinding.AllowLoopbackInRemoteMode = true;
            var bound = StudioBinding.Resolve(new StudioOptions
            {
                RemoteAccessEnabled = true, RemoteBind = "127.0.0.1"
            });
            Assert.IsTrue(IPAddress.IsLoopback(bound.Address));
        }
        finally
        {
            StudioBinding.AllowLoopbackInRemoteMode = previous;
        }
    }

    [Test]
    public void StartupRejectsKestrelEndpointsConfiguration()
    {
        var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Kestrel:Endpoints:Http:Url"] = "http://0.0.0.0:5080"
        });
        Assert.Throws<InvalidOperationException>(() => StudioHost.Build(builder));
    }

    [Test]
    public void StartupRejectsAspNetCoreUrlsEnvironmentVariable()
    {
        const string key = "ASPNETCORE_URLS";
        var previous = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, "http://0.0.0.0:5080");
            var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
            Assert.Throws<InvalidOperationException>(() => StudioHost.Build(builder));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, previous);
        }
    }

    [Test]
    public void StartupRejectsUrlsCommandLineArgument()
    {
        var builder = StudioHost.CreateBuilder(
            new[] { "--urls", "http://0.0.0.0:5080" }, StudioProjectRoot());
        Assert.Throws<InvalidOperationException>(() => StudioHost.Build(builder));
    }

    [Test]
    public void StartupRejectsUrlsConfigurationKey()
    {
        var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["urls"] = "http://0.0.0.0:5080"
        });
        Assert.Throws<InvalidOperationException>(() => StudioHost.Build(builder));
    }

    [Test]
    public void RootResolverRejectsTraversalAbsoluteDotAndPrefixConfusion()
    {
        var scratch = TestRoots.New("roots");
        try
        {
            Directory.CreateDirectory(Path.Combine(scratch.Results, "nested"));
            var sibling = Path.Combine(Directory.GetParent(scratch.Results)!.FullName, "results2");
            Directory.CreateDirectory(sibling);
            File.WriteAllText(Path.Combine(sibling, "secret.txt"), "secret");
            Directory.CreateSymbolicLink(Path.Combine(scratch.Results, "sibling"), sibling);

            var resolver = new RootedPathResolver(scratch.Paths);
            Assert.IsTrue(resolver.Resolve("Results", "nested/file.json")
                .StartsWith(scratch.Results, StringComparison.Ordinal));

            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "../results2/secret.txt"));
            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "/etc/passwd"));
            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "C:\\secret"));
            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "."));
            Assert.Throws<ArgumentException>(() => resolver.Resolve("Results", string.Empty));
            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "sibling/secret.txt"),
                "prefix confusion via /results2 must be rejected");
        }
        finally
        {
            scratch.Delete();
        }
    }

    [Test]
    public void RootResolverRejectsDanglingRelativeAndLoopingSymlinks()
    {
        var scratch = TestRoots.New("links");
        try
        {
            var outside = Path.Combine(Directory.GetParent(scratch.Results)!.FullName, "outside");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "real.txt"), "real");

            File.CreateSymbolicLink(Path.Combine(scratch.Results, "dangling-file"),
                Path.Combine(outside, "not-created-yet.txt"));
            Directory.CreateSymbolicLink(Path.Combine(scratch.Results, "dangling-dir"),
                Path.Combine(outside, "missing-dir"));

            var resolver = new RootedPathResolver(scratch.Paths);
            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "dangling-file"));
            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "dangling-dir/child.txt"));

            File.CreateSymbolicLink(Path.Combine(scratch.Results, "relative"), "../outside/real.txt");
            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "relative"));

            File.CreateSymbolicLink(Path.Combine(scratch.Results, "loop-a"),
                Path.Combine(scratch.Results, "loop-b"));
            File.CreateSymbolicLink(Path.Combine(scratch.Results, "loop-b"),
                Path.Combine(scratch.Results, "loop-a"));
            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "loop-a"));
        }
        finally
        {
            scratch.Delete();
        }
    }

    [Test]
    public async Task LocalHostRedirectsRootToWorkspaceAndServesHealthWithoutWritingAnyCredential()
    {
        await using var host = await HostFixture.StartAsync(remote: false);
        var before = Directory.GetFileSystemEntries(host.CredentialDirectory);

        var health = await host.Client.GetAsync("/api/health");
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        var body = await health.Content.ReadAsStringAsync();
        Assert.AreEqual("{\"status\":\"ok\"}", body.Trim());

        // PR4: the root is a temporary redirect to the workspace home page, not the old shell.
        using var noRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(host.BaseUrl)
        };
        var redirect = await noRedirect.GetAsync("/");
        Assert.AreEqual(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.AreEqual("/workspace/", redirect.Headers.Location?.OriginalString);

        var page = await host.Client.GetAsync("/workspace/");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        StringAssert.Contains("<title>Studio", await page.Content.ReadAsStringAsync());

        Assert.IsFalse(File.Exists(host.CredentialPath), "local mode must not create a credential");
        CollectionAssert.AreEqual(before, Directory.GetFileSystemEntries(host.CredentialDirectory));
    }

    [Test]
    public async Task RemoteLoginRotatesCsrfUsesHttpOnlySessionAndNeverLeaksTheCredential()
    {
        await using var host = await HostFixture.StartAsync(remote: true);
        // Frozen interface: a fresh client obtains studio-csrf from GET /api/health.
        var csrfBefore = await host.CsrfAsync("/api/health");
        Assert.IsNotEmpty(csrfBefore);

        var unauthenticated = await host.Client.GetAsync("/api/probe");
        Assert.AreEqual(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        var forged = await host.LoginAsync(csrfBefore, host.Credential, "http://forged-origin.example", csrfBefore);
        Assert.AreEqual(HttpStatusCode.Forbidden, forged.StatusCode);

        var login = await host.LoginAsync(csrfBefore, host.Credential, host.Origin, csrfBefore);
        Assert.AreEqual(HttpStatusCode.NoContent, login.StatusCode,
            "login: " + await login.Content.ReadAsStringAsync());
        var sessionCookie = Cookies.Value(login, StudioSecurityMiddleware.SessionCookie);
        StringAssert.Contains("studio-session=", sessionCookie);
        Assert.IsTrue(sessionCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(sessionCookie.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));

        var csrfAfter = Uri.UnescapeDataString(
            Cookies.Value(login, StudioSecurityMiddleware.CsrfCookie).Split(';')[0].Split('=', 2)[1]);
        Assert.AreNotEqual(csrfBefore, Uri.UnescapeDataString(csrfAfter), "CSRF must rotate on login");

        var probe = await host.GetAsync("/api/probe", sessionCookie);
        Assert.AreEqual(HttpStatusCode.OK, probe.StatusCode);
        var mutate = await host.MutateAsync(HttpMethod.Post, csrfAfter, host.Origin, sessionCookie);
        Assert.AreEqual(HttpStatusCode.OK, mutate.StatusCode);

        var page = await host.Client.GetAsync("/");
        Assert.IsFalse((await page.Content.ReadAsStringAsync()).Contains(host.Credential, StringComparison.Ordinal),
            "credential was sent to the browser");

        var lines = host.Logs.Snapshot();
        Assert.IsNotEmpty(lines, "log capture must observe host logging");
        Assert.IsTrue(lines.Any(line => line.Contains("Studio login accepted", StringComparison.Ordinal)));
        foreach (var line in lines)
        {
            Assert.IsFalse(line.Contains(host.Credential, StringComparison.Ordinal), "credential leaked into logs");
            Assert.IsFalse(line.Contains("forged-origin.example", StringComparison.Ordinal),
                "untrusted origin text must not be logged");
        }
    }

    [Test]
    public async Task RemoteModeDefaultDeniesCaseVariedAndEncodedApiPaths()
    {
        await using var host = await HostFixture.StartAsync(remote: true);
        foreach (var path in new[] { "/api/probe", "/API/probe", "/Api/probe", "/%61pi/probe" })
        {
            var response = await host.Client.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, path);
        }
    }

    [Test]
    public async Task RawMalformedRequestTargetsFailClosedInBothModes()
    {
        var malformed = new[]
        {
            "//api/probe", "/%2fapi/probe", "/%2Fapi/probe",
            "/api//probe", "/./api/probe", "\\api\\probe"
        };
        foreach (var remote in new[] { false, true })
        {
            await using var host = await HostFixture.StartAsync(remote);
            foreach (var target in malformed)
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, await SendRawAsync(host, target),
                    $"remote={remote} target={target}");
            }
            if (remote)
            {
                Assert.AreEqual(HttpStatusCode.Unauthorized, await SendRawAsync(host, "/%61pi/probe"),
                    "a raw encoded letter must still reach the decoded /api gate");
            }
        }
    }

    [Test]
    public async Task CsrfCookieIsHexAndRawValueMatchesTheHeader()
    {
        await using var host = await HostFixture.StartAsync(remote: false);
        using var freshClient = new HttpClient { BaseAddress = new Uri(host.BaseUrl) };
        var response = await freshClient.GetAsync("/api/health");
        var raw = Cookies.Value(response, StudioSecurityMiddleware.CsrfCookie)
            .Split(';')[0].Split('=', 2)[1];
        Assert.AreEqual(64, raw.Length);
        Assert.IsTrue(raw.All(Uri.IsHexDigit), "studio-csrf must be hex");
        Assert.AreEqual(raw, Uri.UnescapeDataString(raw), "document.cookie needs no decoding");

        var csrf = Uri.UnescapeDataString(raw);
        var mutate = await host.MutateAsync(HttpMethod.Post, csrf, host.Origin, null);
        Assert.AreEqual(HttpStatusCode.OK, mutate.StatusCode);
    }

    [Test]
    public async Task ConcurrentFailedLoginsAreThrottled()
    {
        await using var host = await HostFixture.StartAsync(remote: true);
        var csrf = await host.CsrfAsync();
        var attempts = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => host.LoginAsync(csrf, "wrong-concurrent", host.Origin, csrf)));
        Assert.AreEqual(5, attempts.Count(response => response.StatusCode == HttpStatusCode.Unauthorized));
        Assert.AreEqual(15, attempts.Count(response => response.StatusCode == HttpStatusCode.TooManyRequests));
    }

    [Test]
    public void CredentialPathInsideResultsIsRejected()
    {
        var roots = TestRoots.New("inside-root");
        var previousHook = StudioBinding.AllowLoopbackInRemoteMode;
        StudioBinding.AllowLoopbackInRemoteMode = true;
        try
        {
            var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Studio:RemoteAccessEnabled"] = "true",
                ["Studio:RemoteBind"] = "127.0.0.1",
                ["Studio:Port"] = "0",
                ["Studio:CredentialPath"] = Path.Combine(roots.Results, "credential"),
                ["Studio:Roots:LeanCheckout"] = roots.Lean,
                ["Studio:Roots:StrategyWorkspace"] = roots.Strategy,
                ["Studio:Roots:Data"] = roots.Data,
                ["Studio:Roots:Results"] = roots.Results
            });
            Assert.Throws<InvalidOperationException>(() => StudioHost.Build(builder));
        }
        finally
        {
            StudioBinding.AllowLoopbackInRemoteMode = previousHook;
            roots.Delete();
        }
    }

    [Test]
    public async Task DefaultCredentialPathUsesTheConfiguredXdgConfigHome()
    {
        var roots = TestRoots.New("xdg");
        var xdg = Path.Combine(roots.Parent, "xdg-config");
        Directory.CreateDirectory(xdg);
        var previousXdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var previousHook = StudioBinding.AllowLoopbackInRemoteMode;
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", xdg);
        StudioBinding.AllowLoopbackInRemoteMode = true;
        try
        {
            var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Studio:RemoteAccessEnabled"] = "true",
                ["Studio:RemoteBind"] = "127.0.0.1",
                ["Studio:Port"] = "0",
                ["Studio:Roots:LeanCheckout"] = roots.Lean,
                ["Studio:Roots:StrategyWorkspace"] = roots.Strategy,
                ["Studio:Roots:Data"] = roots.Data,
                ["Studio:Roots:Results"] = roots.Results
            });
            var app = StudioHost.Build(builder);
            await using (app)
            {
                var store = app.Services.GetRequiredService<RemoteCredentialStore>();
                Assert.AreEqual(Path.Combine(xdg, "wlstyle-studio", "credential"), store.CredentialPath);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", previousXdg);
            StudioBinding.AllowLoopbackInRemoteMode = previousHook;
            roots.Delete();
        }
    }

    [Test]
    public async Task SymlinkFanOutUsesOneTotalHopBudget()
    {
        var scratch = TestRoots.New("fanout");
        try
        {
            var root = scratch.Results;
            File.WriteAllText(Path.Combine(root, "leaf.txt"), "leaf");
            var previous = Path.Combine(root, "leaf.txt");
            for (var index = 1; index <= 18; index++)
            {
                var link = Path.Combine(root, "L" + index.ToString(CultureInfo.InvariantCulture));
                File.CreateSymbolicLink(link, previous + "/" + previous);
                previous = link;
            }
            var resolver = new RootedPathResolver(scratch.Paths);
            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "L18"));
        }
        finally
        {
            scratch.Delete();
        }
        await Task.CompletedTask;
    }

    [Test]
    public void SymlinkTargetIsWalkedBeforeFollowingDotDot()
    {
        var scratch = TestRoots.New("dotdot");
        try
        {
            var root = scratch.Results;
            Directory.CreateDirectory(Path.Combine(root, "inner"));
            var outside = Path.Combine(Directory.GetParent(root)!.FullName, "outside");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
            Directory.CreateSymbolicLink(Path.Combine(root, "inner-link"), Path.Combine(root, "inner"));
            File.CreateSymbolicLink(Path.Combine(root, "tricky"), "inner-link/../../outside/secret.txt");

            var resolver = new RootedPathResolver(scratch.Paths);
            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "tricky"));
        }
        finally
        {
            scratch.Delete();
        }
    }

    [Test]
    public async Task WrongCredentialMalformedBodyAndRepeatedFailuresAreHandled()
    {
        await using var host = await HostFixture.StartAsync(remote: true);
        var csrf = await host.CsrfAsync();

        var wrong = await host.LoginAsync(csrf, "wrong-credential-value", host.Origin, csrf);
        Assert.AreEqual(HttpStatusCode.Unauthorized, wrong.StatusCode);
        var malformed = await host.LoginAsync(csrf, "not-hex!", host.Origin, csrf);
        Assert.AreEqual(HttpStatusCode.Unauthorized, malformed.StatusCode);

        for (var i = 0; i < 5; i++)
        {
            await host.LoginAsync(csrf, "wrong-credential-value", host.Origin, csrf);
        }
        var throttled = await host.LoginAsync(csrf, host.Credential, host.Origin, csrf);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, throttled.StatusCode);

        foreach (var line in host.Logs.Snapshot())
        {
            Assert.IsFalse(line.Contains("wrong-credential-value", StringComparison.Ordinal),
                "offered credential must never be logged");
            Assert.IsFalse(line.Contains("not-hex!", StringComparison.Ordinal));
        }
    }

    [Test]
    public async Task LoginBodyLargerThanOneKilobyteIsRejected()
    {
        await using var host = await HostFixture.StartAsync(remote: true);
        var csrf = await host.CsrfAsync();
        var tooLarge = await host.LoginAsync(csrf, new string('x', 1200), host.Origin, csrf);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
    }

    [Test]
    public async Task MutatingEndpointRequiresOriginAndCsrfInBothModes()
    {
        foreach (var remote in new[] { false, true })
        {
            await using var host = await HostFixture.StartAsync(remote);
            var csrf = await host.CsrfAsync();
            string session = null;
            if (remote)
            {
                var login = await host.LoginAsync(csrf, host.Credential, host.Origin, csrf);
                Assert.AreEqual(HttpStatusCode.NoContent, login.StatusCode);
                session = Cookies.Value(login, StudioSecurityMiddleware.SessionCookie);
                csrf = Uri.UnescapeDataString(
                    Cookies.Value(login, StudioSecurityMiddleware.CsrfCookie).Split(';')[0].Split('=', 2)[1]);
            }

            foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete })
            {
                Assert.AreEqual(HttpStatusCode.Forbidden,
                    (await host.MutateAsync(method, csrf, origin: null, session)).StatusCode, method + " missing origin");
                Assert.AreEqual(HttpStatusCode.Forbidden,
                    (await host.MutateAsync(method, csrf, "http://evil.example", session)).StatusCode,
                    method + " wrong origin");
                Assert.AreEqual(HttpStatusCode.Forbidden,
                    (await host.MutateAsync(method, "wrong-csrf", host.Origin, session)).StatusCode,
                    method + " wrong CSRF");
                Assert.AreEqual(HttpStatusCode.OK,
                    (await host.MutateAsync(method, csrf, host.Origin, session)).StatusCode,
                    method + " allowed");
            }
        }
    }

    [Test]
    public async Task EditorEndpointsRequireLoginAndCsrfInRemoteMode()
    {
        await using var host = await HostFixture.StartAsync(remote: true);
        var csrf = await host.CsrfAsync("/api/health");
        const string savePath = "/api/editor/files/TrustedStrategy.cs";
        const string saveBody = "{\"text\":\"public class TrustedStrategy { }\",\"baseSourceHash\":\"\"}";

        // Before login every editor endpoint is gated by A1's session check.
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await host.GetAsync("/api/editor/files", null)).StatusCode, "files list before login");
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await host.MutateAsync(HttpMethod.Put, csrf, host.Origin, null, savePath, body: saveBody)).StatusCode,
            "file save before login");
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await host.MutateAsync(HttpMethod.Post, csrf, host.Origin, null, "/api/editor/compile", body: "{}")).StatusCode,
            "compile before login");

        var login = await host.LoginAsync(csrf, host.Credential, host.Origin, csrf);
        Assert.AreEqual(HttpStatusCode.NoContent, login.StatusCode);
        var session = Cookies.Value(login, StudioSecurityMiddleware.SessionCookie);
        var rotated = Uri.UnescapeDataString(
            Cookies.Value(login, StudioSecurityMiddleware.CsrfCookie).Split(';')[0].Split('=', 2)[1]);

        // Logged in but without a matching CSRF header: both mutating endpoints are 403.
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await host.MutateAsync(HttpMethod.Put, rotated, host.Origin, session, savePath,
                headerToken: "wrong-csrf", body: saveBody)).StatusCode, "file save without CSRF");
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await host.MutateAsync(HttpMethod.Post, rotated, host.Origin, session, "/api/editor/compile",
                headerToken: "wrong-csrf", body: "{}")).StatusCode, "compile without CSRF");
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await host.MutateAsync(HttpMethod.Put, rotated, origin: null, session: session,
                path: savePath, body: saveBody)).StatusCode, "file save without origin");

        // With the session cookie and CSRF header, the wired service answers normally.
        var list = await host.GetAsync("/api/editor/files", session);
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode,
            "files list: " + await list.Content.ReadAsStringAsync());
        var saved = await host.MutateAsync(HttpMethod.Put, rotated, host.Origin, session, savePath, body: saveBody);
        Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode,
            "file save: " + await saved.Content.ReadAsStringAsync()
            + " | logs: " + string.Join(" ;; ", host.Logs.Snapshot()));
        var file = await host.GetAsync("/api/editor/files/TrustedStrategy.cs", session);
        Assert.AreEqual(HttpStatusCode.OK, file.StatusCode);
        StringAssert.Contains("sourceHash", await file.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task EditorMutatingEndpointsRequireCsrfInLocalModeToo()
    {
        await using var host = await HostFixture.StartAsync(remote: false);
        var csrf = await host.CsrfAsync();
        const string savePath = "/api/editor/files/TrustedStrategy.cs";

        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await host.MutateAsync(HttpMethod.Put, csrf, host.Origin, null, savePath,
                headerToken: "wrong-csrf", body: "{}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await host.MutateAsync(HttpMethod.Post, csrf, host.Origin, null, "/api/editor/compile",
                headerToken: "wrong-csrf", body: "{}")).StatusCode);
    }

    [Test]
    public async Task DefaultOriginsIncludeTheRemoteBind()
    {
        await using var host = await HostFixture.StartAsync(remote: true, useDefaultOrigins: true);
        var csrf = await host.CsrfAsync();
        var origin = new Uri(host.BaseUrl).GetLeftPart(UriPartial.Authority);
        var login = await host.LoginAsync(csrf, host.Credential, origin, csrf);
        Assert.AreEqual(HttpStatusCode.NoContent, login.StatusCode,
            "login: " + await login.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task CredentialFileIsOwnerOnlyPersistentAndRejectsSymlinks()
    {
        await using var host = await HostFixture.StartAsync(remote: true);
        Assert.IsTrue(File.Exists(host.CredentialPath));
        if (!OperatingSystem.IsWindows())
        {
            var expected = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.AreEqual(expected, File.GetUnixFileMode(host.CredentialPath));

            var symlinkPath = host.CredentialPath + ".link";
            File.CreateSymbolicLink(symlinkPath, host.CredentialPath);
            try
            {
                Assert.Throws<UnauthorizedAccessException>(() => new RemoteCredentialStore(symlinkPath));
            }
            finally
            {
                File.Delete(symlinkPath);
            }

            try
            {
                File.SetUnixFileMode(host.CredentialPath, expected | UnixFileMode.GroupRead);
                Assert.Throws<UnauthorizedAccessException>(() => new RemoteCredentialStore(host.CredentialPath));
            }
            finally
            {
                File.SetUnixFileMode(host.CredentialPath, expected);
            }

            try
            {
                File.SetUnixFileMode(host.CredentialPath, UnixFileMode.UserRead);
                var readOnly = new RemoteCredentialStore(host.CredentialPath);
                Assert.AreEqual(host.Credential, readOnly.Credential, "0400 must be accepted");
            }
            finally
            {
                File.SetUnixFileMode(host.CredentialPath, expected);
            }

            var looseDirectory = Path.Combine(Path.GetDirectoryName(host.CredentialPath)!, "loose");
            Directory.CreateDirectory(looseDirectory);
            File.SetUnixFileMode(looseDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupWrite);
            Assert.Throws<UnauthorizedAccessException>(() =>
                new RemoteCredentialStore(Path.Combine(looseDirectory, "credential")));

            var linkedDirectory = Path.Combine(Path.GetDirectoryName(host.CredentialPath)!, "linked");
            Directory.CreateSymbolicLink(linkedDirectory, looseDirectory);
            Assert.Throws<UnauthorizedAccessException>(() =>
                new RemoteCredentialStore(Path.Combine(linkedDirectory, "credential")));
        }

        var reloaded = new RemoteCredentialStore(host.CredentialPath);
        Assert.AreEqual(host.Credential, reloaded.Credential, "credential must persist across reloads");
    }

    [Test]
    public async Task SessionStoreBoundsSessionsAndRejectsForgedAndExpiredTokens()
    {
        await using var host = await HostFixture.StartAsync(remote: true);
        var store = host.Credentials;
        var tokens = Enumerable.Range(0, 9).Select(_ => store.IssueSession()).ToArray();
        Assert.IsFalse(store.ValidateSession("forged-session"));
        Assert.IsTrue(store.ValidateSession(tokens[^1]));
        Assert.IsFalse(store.ValidateSession(tokens[0]), "oldest session is evicted above the cap");

        store.ExpireAllSessionsForTest();
        Assert.IsFalse(store.ValidateSession(tokens[^1]), "expired session must be rejected");
        Assert.AreEqual(0, store.SessionOrderCountForTest(), "expired sessions must be pruned on access");

        var fresh = Enumerable.Range(0, 9).Select(_ => store.IssueSession()).ToArray();
        Assert.IsFalse(store.ValidateSession(fresh[0]), "the oldest fresh session is evicted above the cap");
        Assert.IsTrue(store.ValidateSession(fresh[^1]));
        Assert.AreEqual(8, store.SessionOrderCountForTest());
    }

    [Test]
    public void CredentialSymlinkedLeafFailsAtStartup()
    {
        var roots = TestRoots.New("cred-leaf-link");
        var target = Path.Combine(roots.Parent, "target-credential");
        File.WriteAllText(target, new string('A', 64));
        // The target itself is a valid credential, so only the leaf link can cause rejection.
        File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var link = Path.Combine(roots.Parent, "state", "credential-link");
        File.CreateSymbolicLink(link, target);
        WithLoopbackRemote(() =>
        {
            try
            {
                Assert.Throws<UnauthorizedAccessException>(
                    () => StudioHost.Build(CredentialBuilder(roots, link)),
                    "a symlinked credential leaf must fail startup instead of loading its target");
            }
            finally
            {
                roots.Delete();
            }
        });
    }

    [Test]
    public void CredentialSymlinkedParentFailsAtStartup()
    {
        var roots = TestRoots.New("cred-parent-link");
        var safeDirectory = Path.Combine(roots.Parent, "safe-state");
        Directory.CreateDirectory(safeDirectory);
        File.SetUnixFileMode(safeDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var link = Path.Combine(roots.Parent, "state", "parent-link");
        Directory.CreateSymbolicLink(link, safeDirectory);
        WithLoopbackRemote(() =>
        {
            try
            {
                Assert.Throws<UnauthorizedAccessException>(
                    () => StudioHost.Build(CredentialBuilder(roots, Path.Combine(link, "credential"))),
                    "a symlinked credential parent must fail startup instead of following the link");
            }
            finally
            {
                roots.Delete();
            }
        });
    }

    [Test]
    public void CredentialSymlinkedRootContainingPathFailsAtStartup()
    {
        var roots = TestRoots.New("cred-root-link");
        var realResults = Path.Combine(roots.Parent, "results-real");
        Directory.CreateDirectory(realResults);
        // An otherwise-safe credential directory: only canonical-root containment can reject it.
        File.SetUnixFileMode(realResults,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var linkedResults = Path.Combine(roots.Parent, "results-link");
        Directory.CreateSymbolicLink(linkedResults, realResults);
        WithLoopbackRemote(() =>
        {
            try
            {
                Assert.Throws<InvalidOperationException>(
                    () => StudioHost.Build(CredentialBuilder(
                        roots, Path.Combine(realResults, "credential"), linkedResults)),
                    "containment must use the resolver's canonical root, not the lexical link path");
            }
            finally
            {
                roots.Delete();
            }
        });
    }

    [Test]
    public void LooseCredentialParentFailsOnReloadAtStartup()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix directory modes are required for this test.");
        }
        var roots = TestRoots.New("cred-reload");
        var credential = Path.Combine(roots.Parent, "state", "credential");
        var directory = Path.GetDirectoryName(credential)!;
        var ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        WithLoopbackRemote(() =>
        {
            try
            {
                using (StudioHost.Build(CredentialBuilder(roots, credential)))
                {
                }
                Assert.IsTrue(File.Exists(credential));
                File.SetUnixFileMode(directory, ownerOnly | UnixFileMode.GroupWrite);
                Assert.Throws<UnauthorizedAccessException>(
                    () => StudioHost.Build(CredentialBuilder(roots, credential)),
                    "an existing loose credential parent must be rejected on reload too");
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    File.SetUnixFileMode(directory, ownerOnly);
                }
                roots.Delete();
            }
        });
    }

    [Test]
    public async Task EncodedDotSegmentsAndEncodedQuestionMarkFailClosedInBothModes()
    {
        var targets = new[]
        {
            "/%2e%2e/api/probe", "/api/%2e/probe", "/%2E/api/probe",
            "/.%2e/api/probe", "/api/%3f/%2e%2e/probe"
        };
        foreach (var remote in new[] { false, true })
        {
            await using var host = await HostFixture.StartAsync(remote);
            foreach (var target in targets)
            {
                var (status, body) = await SendRawWithBodyAsync(host, target);
                Assert.AreEqual(HttpStatusCode.BadRequest, status, $"remote={remote} target={target}");
                StringAssert.Contains("invalid request path", body,
                    $"Studio must reject the raw target itself: remote={remote} target={target}");
            }
        }
    }

    [Test]
    public async Task RawTargetGuardRunsBeforeEndpointSelection()
    {
        var policy = new RecordingMatcherPolicy();
        await using var host = await HostFixture.StartAsync(remote: false, matcherPolicy: policy);

        var allowed = await host.Client.GetAsync("/api/probe");
        Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Greater(Volatile.Read(ref policy.Invocations), 0,
            "the test-only matcher policy must observe routing for an allowed request");

        var before = Volatile.Read(ref policy.Invocations);
        var rejected = await SendRawAsync(host, "/./api/probe");
        Assert.AreEqual(HttpStatusCode.BadRequest, rejected);
        Assert.AreEqual(before, Volatile.Read(ref policy.Invocations),
            "a guard-rejected request must never enter endpoint selection");
    }

    [Test]
    public void SymlinkHopBudgetCountsTotalRealDirectoryLinks()
    {
        var scratch = TestRoots.New("budget-real");
        try
        {
            var segments = new List<string>();
            var directory = scratch.Results;
            for (var index = 1; index <= 17; index++)
            {
                var name = "L" + index.ToString(CultureInfo.InvariantCulture);
                var link = Path.Combine(directory, name);
                var target = Path.Combine(directory, "d" + index.ToString(CultureInfo.InvariantCulture));
                Directory.CreateDirectory(target);
                Directory.CreateSymbolicLink(link, target);
                segments.Add(name);
                directory = target;
            }

            var resolver = new RootedPathResolver(scratch.Paths);
            Assert.Throws<UnauthorizedAccessException>(
                () => resolver.Resolve("Results", string.Join('/', segments)),
                "17 directory links share one hop budget even though every walk is one level deep");
            var canonical = resolver.Resolve("Results", string.Join('/', segments.Take(16)));
            StringAssert.StartsWith(scratch.Results, canonical, "exactly 16 links must still pass");
        }
        finally
        {
            scratch.Delete();
        }
    }

    [Test]
    public void NestedLinkDotDotIsWalkedFromTheLinkParent()
    {
        var scratch = TestRoots.New("dotdot-depth");
        try
        {
            var root = scratch.Results;
            Directory.CreateDirectory(Path.Combine(root, "a"));
            Directory.CreateDirectory(Path.Combine(root, "outside"));
            File.WriteAllText(Path.Combine(root, "outside", "secret.txt"), "in-root");

            // linkA points to a shallower depth; collapsing '..' lexically stays in the root,
            // while walking linkA first escapes it.
            File.CreateSymbolicLink(Path.Combine(root, "a", "linkA"), root);
            File.CreateSymbolicLink(Path.Combine(root, "a", "ref"), "linkA/../../outside/secret.txt");
            var lexicalTarget = Path.GetFullPath(Path.Combine(
                root, "a", "linkA", "..", "..", "outside", "secret.txt"));
            StringAssert.StartsWith(root, lexicalTarget, "lexical resolution would stay inside the root");

            var resolver = new RootedPathResolver(scratch.Paths);
            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "a/ref"),
                "the nested link must be walked from its own parent before '..' is applied");
        }
        finally
        {
            scratch.Delete();
        }
    }

    private static WebApplicationBuilder CredentialBuilder(
        TestRoots roots, string credentialPath, string results = null)
    {
        var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Studio:RemoteAccessEnabled"] = "true",
            ["Studio:RemoteBind"] = "127.0.0.1",
            ["Studio:Port"] = "0",
            ["Studio:CredentialPath"] = credentialPath,
            ["Studio:Roots:LeanCheckout"] = roots.Lean,
            ["Studio:Roots:StrategyWorkspace"] = roots.Strategy,
            ["Studio:Roots:Data"] = roots.Data,
            ["Studio:Roots:Results"] = results ?? roots.Results
        });
        return builder;
    }

    private static void WithLoopbackRemote(Action action)
    {
        var previous = StudioBinding.AllowLoopbackInRemoteMode;
        StudioBinding.AllowLoopbackInRemoteMode = true;
        try
        {
            action();
        }
        finally
        {
            StudioBinding.AllowLoopbackInRemoteMode = previous;
        }
    }

    private sealed class RecordingMatcherPolicy : MatcherPolicy, IEndpointSelectorPolicy
    {
        public int Invocations;

        public override int Order => 0;

        public bool AppliesToEndpoints(IReadOnlyList<Microsoft.AspNetCore.Http.Endpoint> endpoints) => true;

        public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
        {
            Interlocked.Increment(ref Invocations);
            return Task.CompletedTask;
        }
    }

    private static string StudioProjectRoot()
    {
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "WLStyle.Studio"));
    }

    private sealed class TestRoots
    {
        public string Parent { get; init; } = string.Empty;
        public string Lean { get; init; } = string.Empty;
        public string Strategy { get; init; } = string.Empty;
        public string Data { get; init; } = string.Empty;
        public string Results { get; init; } = string.Empty;

        public StudioRootPaths Paths => new(Lean, Strategy, Data, Results);

        public static TestRoots New(string name)
        {
            var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "tmp", "lean-p5", "tests", name + "-" + Guid.NewGuid().ToString("N"));
            var roots = new TestRoots
            {
                Parent = parent,
                Lean = Path.Combine(parent, "lean"),
                Strategy = Path.Combine(parent, "strategies"),
                Data = Path.Combine(parent, "data"),
                Results = Path.Combine(parent, "results")
            };
            foreach (var path in new[] { roots.Lean, roots.Strategy, roots.Data, roots.Results })
            {
                Directory.CreateDirectory(path);
            }
            var stateDirectory = Directory.CreateDirectory(Path.Combine(parent, "state"));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(stateDirectory.FullName,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            return roots;
        }

        public void Delete()
        {
            if (Directory.Exists(Parent))
            {
                Directory.Delete(Parent, recursive: true);
            }
        }
    }

    private sealed class HostFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly TestRoots _roots;
        private readonly bool _previousRemoteHook;

        private HostFixture(WebApplication app, HttpClient client, TestRoots roots,
            CapturingLoggerProvider logs, string credentialPath, string origin, bool previousRemoteHook)
        {
            _app = app;
            _roots = roots;
            Client = client;
            Logs = logs;
            CredentialPath = credentialPath;
            Origin = origin;
            _previousRemoteHook = previousRemoteHook;
            Credentials = app.Services.GetService<RemoteCredentialStore>();
        }

        public HttpClient Client { get; }
        public string BaseUrl { get; private init; } = string.Empty;
        public CapturingLoggerProvider Logs { get; }
        public string CredentialPath { get; }
        public string CredentialDirectory => Path.GetDirectoryName(CredentialPath)!;
        public string Origin { get; }
        public int Port => new Uri(BaseUrl).Port;
        public RemoteCredentialStore Credentials { get; }
        public string Credential => Credentials.Credential;

        public static async Task<HostFixture> StartAsync(bool remote, bool useDefaultOrigins = false,
            MatcherPolicy matcherPolicy = null)
        {
            var roots = TestRoots.New(remote ? "remote" : "local");
            var previousHook = StudioBinding.AllowLoopbackInRemoteMode;
            StudioBinding.AllowLoopbackInRemoteMode = remote;
            try
            {
                var credentialPath = Path.Combine(roots.Parent, "state", "credential");
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
                var settings = new Dictionary<string, string>
                {
                    ["Studio:Bind"] = "127.0.0.1",
                    ["Studio:Port"] = port.ToString(CultureInfo.InvariantCulture),
                    ["Studio:RemoteAccessEnabled"] = remote ? "true" : "false",
                    ["Studio:RemoteBind"] = remote ? "127.0.0.1" : string.Empty,
                    ["Studio:CredentialPath"] = credentialPath,
                    ["Studio:Roots:LeanCheckout"] = roots.Lean,
                    ["Studio:Roots:StrategyWorkspace"] = roots.Strategy,
                    ["Studio:Roots:Data"] = roots.Data,
                    ["Studio:Roots:Results"] = roots.Results
                };
                if (!useDefaultOrigins)
                {
                    settings["Studio:AllowedOrigins:0"] = "http://localhost";
                }
                builder.Configuration.AddInMemoryCollection(settings);
                var logs = new CapturingLoggerProvider();
                builder.Logging.ClearProviders();
                builder.Logging.AddProvider(logs);
                if (matcherPolicy != null)
                {
                    builder.Services.AddSingleton(matcherPolicy);
                }
                var app = StudioHost.Build(builder, a =>
                {
                    a.MapGet("/api/probe", () => Results.Ok(new { ok = true }));
                    a.MapMethods("/api/probe-mutate", new[] { "POST", "PUT", "DELETE" },
                        () => Results.Ok(new { ok = true }));
                });
                await app.StartAsync();
                var baseUrl = app.Urls.First();
                var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
                var origin = useDefaultOrigins
                    ? new Uri(baseUrl).GetLeftPart(UriPartial.Authority)
                    : "http://localhost";
                return new HostFixture(app, client, roots, logs, credentialPath, origin, previousHook)
                {
                    BaseUrl = baseUrl
                };
            }
            catch
            {
                StudioBinding.AllowLoopbackInRemoteMode = previousHook;
                roots.Delete();
                throw;
            }
        }

        // PR4: the root now redirects, and an auto-following client would not see the
        // redirect response's Set-Cookie; /api/health issues the same cookie without a redirect.
        public async Task<string> CsrfAsync(string path = "/api/health")
        {
            var response = await Client.GetAsync(path);
            return Uri.UnescapeDataString(
                Cookies.Value(response, StudioSecurityMiddleware.CsrfCookie).Split(';')[0].Split('=', 2)[1]);
        }

        public Task<HttpResponseMessage> LoginAsync(string csrf, string credential, string origin, string token)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { credential })
            };
            request.Headers.Add("Cookie", StudioSecurityMiddleware.CsrfCookie + "=" + csrf);
            request.Headers.Add(StudioSecurityMiddleware.CsrfHeader, token);
            if (!string.IsNullOrEmpty(origin))
            {
                request.Headers.Add("Origin", origin);
            }
            return Client.SendAsync(request);
        }

        public Task<HttpResponseMessage> GetAsync(string path, string session)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (session != null)
            {
                request.Headers.Add("Cookie", StudioSecurityMiddleware.SessionCookie + "=" + SessionValue(session));
            }
            return Client.SendAsync(request);
        }

        public Task<HttpResponseMessage> MutateAsync(HttpMethod method, string csrf, string origin, string session,
            string path = "/api/probe-mutate", string headerToken = null, string body = null)
        {
            var request = new HttpRequestMessage(method, path);
            if (body != null)
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }
            request.Headers.Add("Cookie",
                StudioSecurityMiddleware.CsrfCookie + "=" + csrf
                + (session == null ? string.Empty : "; " + StudioSecurityMiddleware.SessionCookie + "=" + SessionValue(session)));
            request.Headers.Add(StudioSecurityMiddleware.CsrfHeader, headerToken ?? csrf);
            if (!string.IsNullOrEmpty(origin))
            {
                request.Headers.Add("Origin", origin);
            }
            return Client.SendAsync(request);
        }

        private static string SessionValue(string cookie) => Uri.UnescapeDataString(cookie.Split(';')[0].Split('=', 2)[1]);

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            StudioBinding.AllowLoopbackInRemoteMode = _previousRemoteHook;
            _roots.Delete();
        }
    }

    /// <summary>
    /// Sends the exact request target bytes so HttpClient cannot unescape %61 before the wire.
    /// </summary>
    private static async Task<HttpStatusCode> SendRawAsync(HostFixture host, string target)
    {
        var (status, _) = await SendRawWithBodyAsync(host, target);
        return status;
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendRawWithBodyAsync(
        HostFixture host, string target)
    {
        try
        {
            using var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, host.Port);
            using var stream = socket.GetStream();
            var request = Encoding.ASCII.GetBytes(
                $"GET {target} HTTP/1.1\r\nHost: 127.0.0.1:{host.Port}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(request);
            using var reader = new StreamReader(stream, Encoding.ASCII);
            var statusLine = await reader.ReadLineAsync();
            if (string.IsNullOrEmpty(statusLine) || statusLine.Split(' ').Length < 2)
            {
                return (0, string.Empty);
            }
            var status = (HttpStatusCode)int.Parse(statusLine.Split(' ')[1], CultureInfo.InvariantCulture);
            return (status, await reader.ReadToEndAsync());
        }
        catch (IOException)
        {
            return (0, string.Empty);
        }
    }

    private static class Cookies
    {
        public static string Value(HttpResponseMessage response, string name)
        {
            foreach (var header in response.Headers.GetValues("Set-Cookie"))
            {
                if (header.StartsWith(name + "=", StringComparison.Ordinal))
                {
                    return header;
                }
            }
            throw new AssertionException($"No {name} cookie in response.");
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public string[] Snapshot() => _lines.ToArray();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger : ILogger
        {
            private readonly CapturingLoggerProvider _owner;

            public CapturingLogger(CapturingLoggerProvider owner) => _owner = owner;

            public IDisposable BeginScope<TState>(TState state) => NullScope.Instance;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception exception, Func<TState, Exception, string> formatter)
            {
                _owner._lines.Enqueue(formatter(state, exception));
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose()
            {
            }
        }
    }
}
