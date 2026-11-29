using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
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
    public void BindingRejectsWildcardsAndRequiresExplicitRemoteAddress()
    {
        foreach (var wildcard in new[] { "0.0.0.0", "::", "[::]", "*", "+" })
        {
            Assert.IsTrue(StudioBinding.IsWildcard(wildcard), wildcard);
        }

        Assert.AreEqual("127.0.0.1", StudioBinding.Resolve(new StudioOptions()));
        Assert.Throws<InvalidOperationException>(() => StudioBinding.Resolve(new StudioOptions
        {
            RemoteAccessEnabled = true,
            RemoteBind = "0.0.0.0"
        }));
        Assert.AreEqual("100.64.0.5", StudioBinding.Resolve(new StudioOptions
        {
            RemoteAccessEnabled = true,
            RemoteBind = "100.64.0.5"
        }));
    }

    [Test]
    public void RootResolverRejectsTraversalAbsoluteAndSymlinkEscape()
    {
        var scratch = TestRoots.New("roots");
        var outside = Path.Combine(Directory.GetParent(scratch.Results)!.FullName, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
        Directory.CreateDirectory(Path.Combine(scratch.Results, "nested"));

        var resolver = new RootedPathResolver(scratch.Paths);
        var valid = resolver.Resolve("Results", "nested/file.json");
        Assert.IsTrue(valid.StartsWith(scratch.Results, StringComparison.Ordinal));

        Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "../outside/secret.txt"));
        Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "/etc/passwd"));
        Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "C:\\secret"));

        var link = Path.Combine(scratch.Results, "escape");
        Directory.CreateSymbolicLink(link, outside);
        Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", "escape/secret.txt"));
    }

    [Test]
    public async Task LocalHostServesPlaceholderAndPublicHealth()
    {
        await using var host = await HostFixture.StartAsync(remote: false);
        var health = await host.Client.GetAsync("/api/health");
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        var body = await health.Content.ReadAsStringAsync();
        StringAssert.Contains("\"status\":\"ok\"", body);
        StringAssert.Contains("\"remote\":false", body);

        var page = await host.Client.GetAsync("/");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        StringAssert.Contains("Local research host placeholder", await page.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task RemoteLoginSetsHttpOnlyCookieAndNeverLogsTheCredential()
    {
        await using var host = await HostFixture.StartAsync(remote: true);
        var csrf = await host.CsrfAsync();

        var protectedProbe = await host.Client.GetAsync("/api/probe");
        Assert.AreEqual(HttpStatusCode.Unauthorized, protectedProbe.StatusCode);

        var login = await host.LoginAsync(csrf, host.Credential, "http://localhost", csrf);
        Assert.AreEqual(HttpStatusCode.NoContent, login.StatusCode,
            "login: " + await login.Content.ReadAsStringAsync());
        var sessionCookie = Cookies.Value(login, StudioSecurityMiddleware.SessionCookie);
        StringAssert.Contains("studio-session=", sessionCookie);
        Assert.IsTrue(sessionCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(sessionCookie.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));

        var authenticated = new HttpRequestMessage(HttpMethod.Get, "/api/probe");
        authenticated.Headers.Add("Cookie", StudioSecurityMiddleware.SessionCookie + "=" +
            Uri.UnescapeDataString(
                Cookies.Value(login, StudioSecurityMiddleware.SessionCookie).Split(';')[0].Split('=', 2)[1]));
        var afterLogin = await host.Client.SendAsync(authenticated);
        Assert.AreEqual(HttpStatusCode.NotFound, afterLogin.StatusCode, "session gate passed; endpoint is unimplemented");

        var page = await host.Client.GetAsync("/");
        Assert.IsFalse((await page.Content.ReadAsStringAsync()).Contains(host.Credential, StringComparison.Ordinal),
            "credential was sent to the browser");

        // All requests are complete, so take an immutable snapshot before asserting.
        var lines = host.Logs.Snapshot();
        Assert.IsNotEmpty(lines, "the log capture must observe host logging");
        Assert.IsTrue(lines.Any(line => line.Contains("Studio login accepted", StringComparison.Ordinal)),
            "the login outcome must appear in the captured log");
        foreach (var line in lines)
        {
            Assert.IsFalse(line.Contains(host.Credential, StringComparison.Ordinal),
                "credential leaked into logs");
        }
    }

    [Test]
    public async Task MutatingRequestsRequireAllowedOriginAndMatchingCsrf()
    {
        await using var host = await HostFixture.StartAsync(remote: true);
        var csrf = await host.CsrfAsync();

        var noOrigin = await host.LoginAsync(csrf: csrf, credential: host.Credential, origin: null, token: csrf);
        Assert.AreEqual(HttpStatusCode.Forbidden, noOrigin.StatusCode);

        var wrongOrigin = await host.LoginAsync(csrf, host.Credential, "http://evil.example", csrf);
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongOrigin.StatusCode);

        var wrongCsrf = await host.LoginAsync(csrf, host.Credential, "http://localhost", "not-the-cookie");
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongCsrf.StatusCode);
    }

    private static string StudioProjectRoot()
    {
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "WLStyle.Studio"));
    }

    private sealed class TestRoots
    {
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
                Lean = Path.Combine(parent, "lean"),
                Strategy = Path.Combine(parent, "strategies"),
                Data = Path.Combine(parent, "data"),
                Results = Path.Combine(parent, "results")
            };
            foreach (var path in new[] { roots.Lean, roots.Strategy, roots.Data, roots.Results })
            {
                Directory.CreateDirectory(path);
            }
            return roots;
        }
    }

    private sealed class HostFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private HostFixture(WebApplication app, HttpClient client, string baseUrl,
            CapturingLoggerProvider logs, string credential)
        {
            _app = app;
            Client = client;
            BaseUrl = baseUrl;
            Logs = logs;
            Credential = credential;
        }

        public HttpClient Client { get; }
        public string BaseUrl { get; }
        public CapturingLoggerProvider Logs { get; }
        public string Credential { get; }

        public static async Task<HostFixture> StartAsync(bool remote)
        {
            var roots = TestRoots.New(remote ? "remote" : "local");
            var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Studio:Bind"] = "127.0.0.1",
                ["Studio:Port"] = "0",
                ["Studio:RemoteAccessEnabled"] = remote ? "true" : "false",
                ["Studio:RemoteBind"] = remote ? "127.0.0.1" : string.Empty,
                ["Studio:Roots:LeanCheckout"] = roots.Lean,
                ["Studio:Roots:StrategyWorkspace"] = roots.Strategy,
                ["Studio:Roots:Data"] = roots.Data,
                ["Studio:Roots:Results"] = roots.Results,
                ["Studio:AllowedOrigins:0"] = "http://localhost"
            });
            var logs = new CapturingLoggerProvider();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(logs);
            var app = StudioHost.Build(builder);
            await app.StartAsync();
            var baseUrl = app.Urls.First();
            var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
            var credential = app.Services.GetRequiredService<RemoteCredentialStore>().Credential;
            return new HostFixture(app, client, baseUrl, logs, credential);
        }

        public async Task<string> CsrfAsync()
        {
            var response = await Client.GetAsync("/");
            return Uri.UnescapeDataString(
                Cookies.Value(response, StudioSecurityMiddleware.CsrfCookie).Split(';')[0].Split('=', 2)[1]);
        }

        public Task<HttpResponseMessage> LoginAsync(string csrf, string credential, string origin, string token)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { Credential = credential })
            };
            request.Headers.Add("Cookie", StudioSecurityMiddleware.CsrfCookie + "=" + csrf);
            request.Headers.Add(StudioSecurityMiddleware.CsrfHeader, token);
            if (!string.IsNullOrEmpty(origin))
            {
                request.Headers.Add("Origin", origin);
            }
            return Client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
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
