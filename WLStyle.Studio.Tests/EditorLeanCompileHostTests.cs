#nullable enable
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public sealed class EditorLeanCompileHostTests
{
    [Test]
    public async Task RealHostCompilesQcAlgorithmSourceWithLeanReferences()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("The isolated real-host compile test is Linux-only.");
            return;
        }

        var roots = TestRoots.New();
        WebApplication? app = null;
        try
        {
            const string strategy = "using QuantConnect;\nusing QuantConnect.Algorithm;\n" +
                "public sealed class HostCompileRegressionAlgorithm : QCAlgorithm\n" +
                "{\n" +
                "    public override void Initialize()\n" +
                "    {\n" +
                "        AddEquity(\"SPY\", Resolution.Daily);\n" +
                "    }\n" +
                "}\n";
            File.WriteAllText(Path.Combine(roots.Strategy, "LeanStrategy.cs"), strategy);

            var port = ReserveLoopbackPort();
            var origin = $"http://127.0.0.1:{port}";
            var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Studio:Bind"] = "127.0.0.1",
                ["Studio:Port"] = port.ToString(CultureInfo.InvariantCulture),
                ["Studio:AllowedOrigins:0"] = origin,
                ["Studio:CredentialPath"] = Path.Combine(roots.State, "credential"),
                ["Studio:Roots:LeanCheckout"] = LeanProjectRoot(),
                ["Studio:Roots:StrategyWorkspace"] = roots.Strategy,
                ["Studio:Roots:Data"] = roots.Data,
                ["Studio:Roots:Results"] = roots.Results,
                ["Studio:Editor:BuildRoot"] = Path.Combine(roots.Parent, "build"),
                ["Studio:Editor:DotnetPath"] = ResolveDotnet(),
                ["Studio:Editor:Configuration"] = TestConfiguration()
            });
            app = StudioHost.Build(builder);
            await app.StartAsync();

            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            using var health = await client.GetAsync("/api/health");
            Assert.That(health.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var csrfCookie = health.Headers.GetValues("Set-Cookie")
                .First(value => value.StartsWith(StudioSecurityMiddleware.CsrfCookie + "=", StringComparison.Ordinal))
                .Split(';')[0];

            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/editor/compile")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Cookie", csrfCookie);
            request.Headers.Add("X-CSRF-Token", csrfCookie[(csrfCookie.IndexOf('=') + 1)..]);
            using var response = await client.SendAsync(request);
            var responseBody = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseBody);
            using var document = JsonDocument.Parse(responseBody);
            Assert.That(document.RootElement.GetProperty("success").GetBoolean(), Is.True, responseBody);
        }
        finally
        {
            if (app is not null)
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
            roots.Delete();
        }
    }

    [Test]
    public async Task RealHostCompileReportsClearOverCapSnapshotError()
    {
        var roots = TestRoots.New();
        WebApplication? app = null;
        try
        {
            for (var index = 0; index < 8; index++)
            {
                File.WriteAllBytes(Path.Combine(roots.Strategy, $"File{index}.cs"), new byte[1_048_576]);
            }
            File.WriteAllBytes(Path.Combine(roots.Strategy, "Growth.cs"), new byte[16]);
            Assert.That(Directory.EnumerateFiles(roots.Strategy, "*.cs")
                .Sum(path => new FileInfo(path).Length), Is.EqualTo(8L * 1_048_576 + 16));

            var port = ReserveLoopbackPort();
            var origin = $"http://127.0.0.1:{port}";
            var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Studio:Bind"] = "127.0.0.1",
                ["Studio:Port"] = port.ToString(CultureInfo.InvariantCulture),
                ["Studio:AllowedOrigins:0"] = origin,
                ["Studio:CredentialPath"] = Path.Combine(roots.State, "credential"),
                ["Studio:Roots:LeanCheckout"] = LeanProjectRoot(),
                ["Studio:Roots:StrategyWorkspace"] = roots.Strategy,
                ["Studio:Roots:Data"] = roots.Data,
                ["Studio:Roots:Results"] = roots.Results,
                ["Studio:Editor:BuildRoot"] = Path.Combine(roots.Parent, "build"),
                ["Studio:Editor:DotnetPath"] = Path.Combine(roots.State, "dotnet-not-launched"),
                ["Studio:Editor:Configuration"] = TestConfiguration()
            });
            app = StudioHost.Build(builder);
            await app.StartAsync();

            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            using var health = await client.GetAsync("/api/health");
            var csrfCookie = health.Headers.GetValues("Set-Cookie")
                .First(value => value.StartsWith(StudioSecurityMiddleware.CsrfCookie + "=", StringComparison.Ordinal))
                .Split(';')[0];
            var csrf = csrfCookie[(csrfCookie.IndexOf('=') + 1)..];
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/editor/compile")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Cookie", csrfCookie);
            request.Headers.Add("X-CSRF-Token", csrf);
            using var response = await client.SendAsync(request);
            var responseBody = await response.Content.ReadAsStringAsync();

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody);
            using var document = JsonDocument.Parse(responseBody);
            Assert.That(document.RootElement.GetProperty("error").GetString(),
                Does.Contain("workspace is over the size limit, shrink it"));
        }
        finally
        {
            if (app is not null)
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
            roots.Delete();
        }
    }

    private static string TestConfiguration() =>
        Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))?.Name
        ?? throw new InvalidOperationException("Could not determine test build configuration.");

    private static int ReserveLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string ResolveDotnet() => Path.Combine(
        Environment.GetEnvironmentVariable("DOTNET_ROOT") ??
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/.dotnet",
        "dotnet");

    private static string StudioProjectRoot() => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "WLStyle.Studio"));

    private static string LeanProjectRoot() => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", ".."));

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
            foreach (var path in new[] { Lean, Strategy, Data, Results, State }) Directory.CreateDirectory(path);
        }

        public string Parent { get; }
        public string Lean { get; }
        public string Strategy { get; }
        public string Data { get; }
        public string Results { get; }
        public string State { get; }

        public static TestRoots New() => new(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tmp", "lean-p5", "tests",
            "editor-lean-compile-" + Guid.NewGuid().ToString("N")));

        public void Delete()
        {
            if (Directory.Exists(Parent)) Directory.Delete(Parent, recursive: true);
        }
    }
}
