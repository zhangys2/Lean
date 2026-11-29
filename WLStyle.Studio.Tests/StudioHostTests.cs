using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    public async Task LocalHostServesShellAndHealthWithoutWritingAnyCredential()
    {
        await using var host = await HostFixture.StartAsync(remote: false);
        var before = Directory.GetFileSystemEntries(host.CredentialDirectory);

        var health = await host.Client.GetAsync("/api/health");
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        var body = await health.Content.ReadAsStringAsync();
        Assert.AreEqual("{\"status\":\"ok\"}", body.Trim());

        var page = await host.Client.GetAsync("/");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        StringAssert.Contains("Local research host placeholder", await page.Content.ReadAsStringAsync());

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
            Directory.CreateDirectory(Path.Combine(parent, "state"));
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
        public RemoteCredentialStore Credentials { get; }
        public string Credential => Credentials.Credential;

        public static async Task<HostFixture> StartAsync(bool remote, bool useDefaultOrigins = false)
        {
            var roots = TestRoots.New(remote ? "remote" : "local");
            var previousHook = StudioBinding.AllowLoopbackInRemoteMode;
            StudioBinding.AllowLoopbackInRemoteMode = remote;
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

        public async Task<string> CsrfAsync(string path = "/")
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

        public Task<HttpResponseMessage> MutateAsync(HttpMethod method, string csrf, string origin, string session)
        {
            var request = new HttpRequestMessage(method, "/api/probe-mutate");
            request.Headers.Add("Cookie",
                StudioSecurityMiddleware.CsrfCookie + "=" + csrf
                + (session == null ? string.Empty : "; " + StudioSecurityMiddleware.SessionCookie + "=" + SessionValue(session)));
            request.Headers.Add(StudioSecurityMiddleware.CsrfHeader, csrf);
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
