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
public sealed class EditorSavePayloadHostTests
{
    [Test]
    public async Task NullTextIsRejectedButEmptyTextCanBeSaved()
    {
        var roots = TestRoots.New();
        WebApplication? app = null;
        try
        {
            File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), "original\n");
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
                ["Studio:Editor:BuildRoot"] = Path.Combine(roots.Parent, "build")
            });
            app = StudioHost.Build(builder);
            await app.StartAsync();

            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            using var health = await client.GetAsync("/api/health");
            var cookie = health.Headers.GetValues("Set-Cookie")
                .First(value => value.StartsWith(StudioSecurityMiddleware.CsrfCookie + "=", StringComparison.Ordinal))
                .Split(';')[0];
            using var read = await client.GetAsync("/api/editor/files/Alpha.cs");
            using var readDocument = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
            var sourceHash = readDocument.RootElement.GetProperty("sourceHash").GetString();

            using var nullText = SaveRequest(origin, cookie, "{\"text\":null,\"baseSourceHash\":\"" + sourceHash + "\"}");
            using var nullResponse = await client.SendAsync(nullText);
            Assert.That(nullResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
                await nullResponse.Content.ReadAsStringAsync());

            using var emptyText = SaveRequest(origin, cookie, "{\"text\":\"\",\"baseSourceHash\":\"" + sourceHash + "\"}");
            using var emptyResponse = await client.SendAsync(emptyText);
            Assert.That(emptyResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK),
                await emptyResponse.Content.ReadAsStringAsync());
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
    public async Task ExistingFileSaveEnforcesAggregateLimitAndAllowsShrinkWhenOverLimit()
    {
        var roots = TestRoots.New();
        WebApplication? app = null;
        try
        {
            for (var index = 0; index < 8; index++)
            {
                File.WriteAllBytes(Path.Combine(roots.Strategy, $"File{index}.cs"), new byte[1_048_576]);
            }

            var growthPath = Path.Combine(roots.Strategy, "Growth.cs");
            File.WriteAllText(growthPath, "sixteen bytes???");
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
                ["Studio:Roots:LeanCheckout"] = roots.Lean,
                ["Studio:Roots:StrategyWorkspace"] = roots.Strategy,
                ["Studio:Roots:Data"] = roots.Data,
                ["Studio:Roots:Results"] = roots.Results,
                ["Studio:Editor:BuildRoot"] = Path.Combine(roots.Parent, "build")
            });
            app = StudioHost.Build(builder);
            await app.StartAsync();

            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            using var health = await client.GetAsync("/api/health");
            var cookie = health.Headers.GetValues("Set-Cookie")
                .First(value => value.StartsWith(StudioSecurityMiddleware.CsrfCookie + "=", StringComparison.Ordinal))
                .Split(';')[0];

            using var listResponse = await client.GetAsync("/api/editor/files");
            var listBody = await listResponse.Content.ReadAsStringAsync();
            Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), listBody);
            using var listDocument = JsonDocument.Parse(listBody);
            var listedFiles = listDocument.RootElement.GetProperty("files").EnumerateArray()
                .Select(file => file.GetString());
            Assert.That(listedFiles, Does.Contain("Growth.cs"));

            using var read = await client.GetAsync("/api/editor/files/Growth.cs");
            var readBody = await read.Content.ReadAsStringAsync();
            Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), readBody);
            using var readDocument = JsonDocument.Parse(readBody);
            var sourceHash = readDocument.RootElement.GetProperty("sourceHash").GetString();
            Assert.That(readDocument.RootElement.GetProperty("text").GetString(), Is.EqualTo("sixteen bytes???"));

            using var shrinkRequest = SaveRequest(origin, cookie,
                JsonSerializer.Serialize(new { text = "x", baseSourceHash = sourceHash }), "Growth.cs");
            using var shrinkResponse = await client.SendAsync(shrinkRequest);
            var shrinkBody = await shrinkResponse.Content.ReadAsStringAsync();
            Assert.That(shrinkResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), shrinkBody);
            Assert.That(await File.ReadAllTextAsync(growthPath), Is.EqualTo("x"));
            using var shrinkDocument = JsonDocument.Parse(shrinkBody);
            var shrinkHash = shrinkDocument.RootElement.GetProperty("sourceHash").GetString();

            using var growthRequest = SaveRequest(origin, cookie,
                JsonSerializer.Serialize(new { text = "xx", baseSourceHash = shrinkHash }), "Growth.cs");
            using var growthResponse = await client.SendAsync(growthRequest);
            var growthBody = await growthResponse.Content.ReadAsStringAsync();
            Assert.That(growthResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), growthBody);
            Assert.That(growthBody, Does.Contain("aggregate limit"));
            Assert.That(await File.ReadAllTextAsync(growthPath), Is.EqualTo("x"));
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

    private static HttpRequestMessage SaveRequest(string origin, string cookie, string body, string path = "Alpha.cs")
    {
        var token = cookie[(cookie.IndexOf('=') + 1)..];
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/editor/files/{Uri.EscapeDataString(path)}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add("X-CSRF-Token", token);
        return request;
    }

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
        }

        public string Parent { get; }
        public string Lean { get; }
        public string Strategy { get; }
        public string Data { get; }
        public string Results { get; }
        public string State { get; }

        public static TestRoots New() => new(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tmp", "lean-p5", "tests",
            "editor-save-payload-" + Guid.NewGuid().ToString("N")));

        public void Delete()
        {
            if (Directory.Exists(Parent)) Directory.Delete(Parent, recursive: true);
        }
    }
}
