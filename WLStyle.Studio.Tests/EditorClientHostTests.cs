#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public sealed class EditorClientHostTests
{
    [Test]
    public async Task EditorClientSendsCsrfForSaveAndCompileAgainstTheRealHost()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("The isolated fake dotnet launcher is Linux-only.");
            return;
        }

        var roots = TestRoots.New();
        WebApplication? app = null;
        try
        {
            File.WriteAllText(Path.Combine(roots.Strategy, "AlphaOne.cs"), "public class AlphaOne { }\n");
            var fakeDotnet = Path.Combine(roots.State, "fake-dotnet.sh");
            File.WriteAllText(fakeDotnet, "#!/bin/sh\nexit 0\n");
#pragma warning disable CA1416
            File.SetUnixFileMode(fakeDotnet,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416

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

            var node = new ProcessStartInfo("node")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            node.ArgumentList.Add("--experimental-default-type=module");
            node.ArgumentList.Add(Path.Combine(TestProjectRoot(), "editor-client-host-smoke.mjs"));
            node.ArgumentList.Add(app.Urls.First());
            node.ArgumentList.Add(origin);
            node.ArgumentList.Add(csrfCookie);
            node.ArgumentList.Add(Path.Combine(StudioProjectRoot(), "wwwroot", "editor", "editor.js"));

            using var process = Process.Start(node)
                ?? throw new AssertionException("Unable to start Node for the editor API smoke test.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new AssertionException("The editor API smoke test exceeded its 30-second timeout.");
            }

            Assert.That(process.ExitCode, Is.Zero,
                $"Editor client request failed. stdout: {await stdout}; stderr: {await stderr}");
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

    private static string TestProjectRoot() => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "WLStyle.Studio.Tests"));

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
            LeanReferenceTestFixtures.Create(Lean, "Debug", "Release");
        }

        public string Parent { get; }
        public string Lean { get; }
        public string Strategy { get; }
        public string Data { get; }
        public string Results { get; }
        public string State { get; }

        public static TestRoots New() => new(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tmp", "lean-p5", "tests",
            "editor-client-" + Guid.NewGuid().ToString("N")));

        public void Delete()
        {
            if (Directory.Exists(Parent)) Directory.Delete(Parent, recursive: true);
        }
    }
}
