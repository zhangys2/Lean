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
public sealed class LeanReferencePreflightHostTests
{
    [Test]
    public async Task MissingLeanReferenceReturnsOneDiagnosticWithoutLaunchingDotnet()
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
            var configuration = TestConfiguration();
            var launchMarker = Path.Combine(roots.Parent, "dotnet-launched");
            var fakeDotnet = Path.Combine(roots.Parent, "fake-dotnet.sh");
            File.WriteAllText(fakeDotnet, $"#!/bin/sh\nprintf launched > '{launchMarker}'\nexit 0\n");
            File.SetUnixFileMode(fakeDotnet,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute);

            var port = ReserveLoopbackPort();
            var origin = $"http://127.0.0.1:{port}";
            var builder = StudioHost.CreateBuilder(Array.Empty<string>(), StudioProjectRoot());
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Studio:Bind"] = "127.0.0.1",
                ["Studio:Port"] = port.ToString(CultureInfo.InvariantCulture),
                ["Studio:AllowedOrigins:0"] = origin,
                ["Studio:CredentialPath"] = Path.Combine(roots.State, "credential"),
                ["Studio:Roots:LeanCheckout"] = roots.Lean,
                ["Studio:Roots:StrategyWorkspace"] = roots.Strategy,
                ["Studio:Roots:Data"] = roots.Data,
                ["Studio:Roots:Results"] = roots.Results,
                ["Studio:Editor:BuildRoot"] = Path.Combine(roots.Parent, "build"),
                ["Studio:Editor:DotnetPath"] = fakeDotnet,
                ["Studio:Editor:Configuration"] = configuration
            });
            app = StudioHost.Build(builder);
            await app.StartAsync();

            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            using var health = await client.GetAsync("/api/health");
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
            Assert.That(document.RootElement.GetProperty("success").GetBoolean(), Is.False, responseBody);
            var diagnostics = document.RootElement.GetProperty("diagnostics");
            Assert.That(diagnostics.GetArrayLength(), Is.EqualTo(1), responseBody);
            var diagnostic = diagnostics[0];
            Assert.That(diagnostic.GetProperty("code").GetString(), Is.EqualTo("STUDIO004"), responseBody);
            var message = diagnostic.GetProperty("message").GetString()!;
            Assert.That(message, Does.Contain(configuration), responseBody);
            Assert.That(message, Does.Contain("QuantConnect.Algorithm.WLStyle.dll"), responseBody);
            Assert.That(message, Does.Not.Contain(roots.Lean), responseBody);
            Assert.That(File.Exists(launchMarker), Is.False, "dotnet must not launch without Lean references");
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
            foreach (var path in new[] { Lean, Strategy, Data, Results, State }) Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(Strategy, "Alpha.cs"), "public sealed class Alpha { }\n");
        }

        public string Parent { get; }
        public string Lean { get; }
        public string Strategy { get; }
        public string Data { get; }
        public string Results { get; }
        public string State { get; }

        public static TestRoots New() => new(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tmp", "lean-p5", "p5-d-fix4-tests",
            "missing-reference-" + Guid.NewGuid().ToString("N")));

        public void Delete()
        {
            if (Directory.Exists(Parent)) Directory.Delete(Parent, recursive: true);
        }
    }
}
