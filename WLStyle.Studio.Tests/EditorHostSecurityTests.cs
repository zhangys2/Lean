#nullable enable
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Security;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public sealed class EditorHostSecurityTests
{
    [TestCase("LeanCheckout")]
    [TestCase("StrategyWorkspace")]
    [TestCase("Data")]
    [TestCase("Results")]
    public void ConfiguredBuildRootInsideProtectedRootsIsRejected(string rootName)
    {
        var roots = TestRoots.New("build-root");
        var protectedRoot = rootName switch
        {
            "LeanCheckout" => roots.Lean,
            "StrategyWorkspace" => roots.Strategy,
            "Data" => roots.Data,
            "Results" => roots.Results,
            _ => throw new ArgumentOutOfRangeException(nameof(rootName))
        };
        WebApplication? app = null;
        try
        {
            var builder = CreateBuilder(roots, Path.Combine(protectedRoot, "generated-build"));
            Assert.Throws<InvalidOperationException>(() => app = StudioHost.Build(builder),
                $"BuildRoot beneath {rootName} must be rejected");
        }
        finally
        {
            if (app is not null)
            {
                app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            roots.Delete();
        }
    }

    [Test]
    public async Task OversizedCompileBodyIsRejectedBeforeTheSingleFlightGate()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("The isolated fake dotnet launcher is Linux-only.");
            return;
        }

        var roots = TestRoots.New("compile-body");
        WebApplication? app = null;
        Task<HttpResponseMessage>? firstCompile = null;
        using var firstCompileCancellation = new CancellationTokenSource();
        try
        {
            var markerPath = Path.Combine(roots.State, "compile-started");
            var fakeDotnet = Path.Combine(roots.State, "fake-dotnet.sh");
            File.WriteAllText(fakeDotnet,
                "#!/bin/sh\nprintf started > " + ShellQuote(markerPath) + "\nexec /usr/bin/sleep 30\n");
#pragma warning disable CA1416
            File.SetUnixFileMode(fakeDotnet,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416

            var port = ReserveLoopbackPort();
            var builder = CreateBuilder(roots, Path.Combine(roots.Parent, "build"), new Dictionary<string, string?>
            {
                ["Studio:Port"] = port.ToString(CultureInfo.InvariantCulture),
                ["Studio:AllowedOrigins:0"] = "http://localhost",
                ["Studio:Editor:DotnetPath"] = fakeDotnet
            });
            app = StudioHost.Build(builder);
            await app.StartAsync();

            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            using var health = await client.GetAsync("/api/health");
            var csrfCookie = health.Headers.GetValues("Set-Cookie")
                .First(value => value.StartsWith(StudioSecurityMiddleware.CsrfCookie + "=", StringComparison.Ordinal));
            var csrf = Uri.UnescapeDataString(csrfCookie.Split(';')[0].Split('=', 2)[1]);
            const string origin = "http://localhost";

            firstCompile = SendMutationAsync(client, "/api/editor/compile", "{}", csrf, origin,
                firstCompileCancellation.Token);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!File.Exists(markerPath) && !firstCompile.IsCompleted && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }

            Assert.That(File.Exists(markerPath), Is.True, "the first compile must hold the single-flight gate");

            var oversizedBody = "{\"sourceHash\":null,\"ignored\":\"" +
                                new string('x', EditorRequestBodyReader.MaxRequestBytes) + "\"}";
            using var oversizedResponse = await SendMutationAsync(client, "/api/editor/compile", oversizedBody, csrf, origin);
            Assert.That(oversizedResponse.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge),
                await oversizedResponse.Content.ReadAsStringAsync());
        }
        finally
        {
            firstCompileCancellation.Cancel();
            if (firstCompile is not null)
            {
                try
                {
                    using var firstResponse = await firstCompile;
                }
                catch (OperationCanceledException)
                {
                    // The client cancellation closes the in-flight request and terminates its child process.
                }
            }

            if (app is not null)
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
            roots.Delete();
        }
    }

    private static WebApplicationBuilder CreateBuilder(
        TestRoots roots, string buildRoot, IReadOnlyDictionary<string, string?>? extraSettings = null)
    {
        var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
        var settings = new Dictionary<string, string?>
        {
            ["Studio:Bind"] = "127.0.0.1",
            ["Studio:Port"] = "0",
            ["Studio:CredentialPath"] = Path.Combine(roots.State, "credential"),
            ["Studio:Roots:LeanCheckout"] = roots.Lean,
            ["Studio:Roots:StrategyWorkspace"] = roots.Strategy,
            ["Studio:Roots:Data"] = roots.Data,
            ["Studio:Roots:Results"] = roots.Results,
            ["Studio:Editor:BuildRoot"] = buildRoot
        };
        if (extraSettings is not null)
        {
            foreach (var (key, value) in extraSettings)
            {
                settings[key] = value;
            }
        }
        builder.Configuration.AddInMemoryCollection(settings);
        return builder;
    }

    private static async Task<HttpResponseMessage> SendMutationAsync(
        HttpClient client, string path, string body, string csrf, string origin,
        CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Cookie", StudioSecurityMiddleware.CsrfCookie + "=" + csrf);
        request.Headers.Add(StudioSecurityMiddleware.CsrfHeader, csrf);
        request.Headers.Add("Origin", origin);
        return await client.SendAsync(request, cancellationToken);
    }

    private static int ReserveLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string StudioProjectRoot() => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "WLStyle.Studio"));

    private sealed class TestRoots
    {
        private TestRoots(string parent)
        {
            Parent = parent;
            Lean = Path.Combine(parent, "lean");
            Strategy = Path.Combine(parent, "strategies");
            Data = Path.Combine(parent, "data");
            Results = Path.Combine(parent, "results");
            State = Path.Combine(parent, "state");
            foreach (var path in new[] { Lean, Strategy, Data, Results, State })
            {
                Directory.CreateDirectory(path);
            }
        }

        public string Parent { get; }
        public string Lean { get; }
        public string Strategy { get; }
        public string Data { get; }
        public string Results { get; }
        public string State { get; }

        public static TestRoots New(string name) => new(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tmp", "lean-p5", "tests",
            name + "-" + Guid.NewGuid().ToString("N")));

        public void Delete()
        {
            if (Directory.Exists(Parent))
            {
                Directory.Delete(Parent, recursive: true);
            }
        }
    }
}
