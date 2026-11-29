using System.Net;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>One tiny synthetic Lean output, written once and never modified by the tests under test.</summary>
internal sealed record HistoryRunSpec(
    string Id,
    string Strategy = "local",
    string Status = "Completed",
    string Start = "2013-10-07T00:00:00Z",
    string End = "2013-10-07T23:59:59Z",
    string ConfigStart = "2013-10-07T00:00:00Z",
    string ConfigEnd = "2013-10-07T23:59:59Z",
    string Capital = "100000",
    IReadOnlyDictionary<string, string> Parameters = null,
    IReadOnlyDictionary<string, string> Statistics = null,
    IReadOnlyList<HistoryCurveSpec> Curve = null);

internal sealed record HistoryCurveSpec(
    string TimeUtc, decimal Equity, decimal Drawdown, decimal? DrawdownPercent = null);

internal static class HistoryTestSupport
{
    public static ScratchRoots NewScratch() => ResultsTestSupport.NewScratch();

    public static string Stage(ScratchRoots scratch, HistoryRunSpec spec)
    {
        var run = Path.Combine(scratch.Results, spec.Id);
        Directory.CreateDirectory(run);
        var parameters = spec.Parameters ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var statistics = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Start Equity"] = spec.Capital
        };
        if (spec.Statistics != null)
        {
            foreach (var pair in spec.Statistics)
            {
                statistics[pair.Key] = pair.Value;
            }
        }

        var result = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["State"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["Name"] = spec.Strategy, ["Status"] = spec.Status,
                ["StartTime"] = spec.Start, ["EndTime"] = spec.End
            },
            ["AlgorithmConfiguration"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["Name"] = spec.Strategy, ["Parameters"] = parameters,
                ["StartDate"] = spec.ConfigStart, ["EndDate"] = spec.ConfigEnd,
                ["AccountCurrency"] = "USD"
            },
            ["Statistics"] = statistics,
            ["RuntimeStatistics"] = new Dictionary<string, object>(StringComparer.Ordinal),
            ["TotalPerformance"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["ClosedTrades"] = Array.Empty<object>()
            }
        };
        File.WriteAllText(Path.Combine(run, "result.json"), Serialize(result));

        if (spec.Curve != null)
        {
            var storage = Path.Combine(run, "storage", "wl-scorecard");
            Directory.CreateDirectory(storage);
            var points = spec.Curve.Select(point => new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["TimeUtc"] = point.TimeUtc,
                ["Equity"] = point.Equity,
                ["Drawdown"] = point.Drawdown,
                ["DrawdownPercent"] = point.DrawdownPercent
            }).ToArray();
            File.WriteAllText(Path.Combine(storage, "equity-drawdown.json"), Serialize(points));
            File.WriteAllText(Path.Combine(storage, "closed-trades.json"), "[]");
            File.WriteAllText(Path.Combine(storage, "nsf-positions.json"), "[]");
        }
        return run;
    }

    public static Dictionary<string, string> HashTree(ScratchRoots scratch) =>
        ResultsTestSupport.HashTree(scratch.Results);

    public static JsonElement Parse(string body)
    {
        var document = JsonDocument.Parse(body);
        // Callers only read the returned element; the document is kept alive by JsonElement's
        // internal reference for the lifetime of this process's test body.
        return document.RootElement.Clone();
    }

    public static JsonElement Get(this JsonElement element, string name)
    {
        Assert.IsTrue(element.TryGetProperty(name, out var value), $"Missing JSON property '{name}'.");
        return value;
    }

    public static string[] Strings(this JsonElement array) =>
        array.EnumerateArray().Select(item => item.GetString()).ToArray();

    private static string Serialize(object value) =>
        JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = false });

    /// <summary>Real Kestrel host on an OS-assigned port, same config pattern as the A2 API tests.</summary>
    internal sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly bool _ownsScratch;
        private CookieContainer _cookies = new();

        private Host(WebApplication app, HttpClient client, ScratchRoots scratch, bool ownsScratch)
        {
            _app = app;
            _ownsScratch = ownsScratch;
            Client = client;
            Scratch = scratch;
            BaseUrl = app.Urls.First();
        }

        public HttpClient Client { get; }
        public ScratchRoots Scratch { get; }
        public string BaseUrl { get; }
        public string Origin => new Uri(BaseUrl).GetLeftPart(UriPartial.Authority);

        public static async Task<Host> StartAsync(ScratchRoots scratch = null, string contentRoot = null)
        {
            var owns = scratch == null;
            scratch ??= NewScratch();
            var builder = StudioHost.CreateBuilder(
                Array.Empty<string>(), contentRoot ?? scratch.ContentRoot);
            // A1 derives allowed origins from the configured port, so reserve a real free port
            // instead of port 0 (which would make every mutating request fail the origin gate).
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Studio:Bind"] = "127.0.0.1",
                ["Studio:Port"] = port.ToString(CultureInfo.InvariantCulture),
                ["Studio:RemoteAccessEnabled"] = "false",
                ["Studio:Roots:LeanCheckout"] = scratch.Lean,
                ["Studio:Roots:StrategyWorkspace"] = scratch.Strategy,
                ["Studio:Roots:Data"] = scratch.Data,
                ["Studio:Roots:Results"] = scratch.Results
            });
            var app = StudioHost.Build(builder);
            await app.StartAsync();
            var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true };
            var client = new HttpClient(handler) { BaseAddress = new Uri(app.Urls.First()) };
            var host = new Host(app, client, scratch, owns);
            host._cookies = handler.CookieContainer;
            return host;
        }

        /// <summary>Sends an unnormalized request target so A1's raw guard can be exercised.</summary>
        public async Task<HttpStatusCode> SendRawPostAsync(string target, string csrf)
        {
            var port = new Uri(BaseUrl).Port;
            using var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, port);
            using var stream = socket.GetStream();
            var body = "{}";
            var request = new StringBuilder()
                .Append("POST ").Append(target).Append(" HTTP/1.1\r\n")
                .Append("Host: 127.0.0.1:").Append(port).Append("\r\n")
                .Append("Origin: ").Append(Origin).Append("\r\n")
                .Append("X-CSRF-Token: ").Append(csrf).Append("\r\n")
                .Append("Cookie: studio-csrf=").Append(csrf).Append("\r\n")
                .Append("Content-Type: application/json\r\n")
                .Append("Content-Length: ").Append(body.Length).Append("\r\n")
                .Append("Connection: close\r\n\r\n")
                .Append(body).ToString();
            var bytes = Encoding.ASCII.GetBytes(request);
            await stream.WriteAsync(bytes);
            var header = new byte[512];
            var read = await stream.ReadAsync(header);
            var line = Encoding.ASCII.GetString(header, 0, read).Split("\r\n")[0];
            var parts = line.Split(' ', 3);
            return (HttpStatusCode)int.Parse(parts[1], CultureInfo.InvariantCulture);
        }

        public async Task<string> CsrfAsync()
        {
            await Client.GetAsync("/api/health");
            var stored = _cookies.GetCookies(new Uri(BaseUrl))
                .Cast<Cookie>().FirstOrDefault(cookie =>
                    cookie.Name == StudioSecurityMiddleware.CsrfCookie);
            if (stored != null)
            {
                return stored.Value;
            }
            var response = await Client.GetAsync("/api/health");
            var csrf = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(
                StudioSecurityMiddleware.CsrfCookie + "=", StringComparison.Ordinal));
            return Uri.UnescapeDataString(csrf.Split(';')[0].Split('=', 2)[1]);
        }

        public HttpRequestMessage Mutate(
            HttpMethod method, string path, string csrf, string origin = null,
            string confirmToken = null, object body = null)
        {
            var request = new HttpRequestMessage(method, path);
            if (csrf != null)
            {
                request.Headers.Add(StudioSecurityMiddleware.CsrfHeader, csrf);
            }
            request.Headers.Add("Origin", origin ?? Origin);
            if (confirmToken != null)
            {
                request.Headers.Add("X-Confirm-Token", confirmToken);
            }
            if (body != null)
            {
                request.Content = JsonContent.Create(body);
            }
            return request;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            if (_ownsScratch)
            {
                Directory.Delete(Scratch.Parent, recursive: true);
            }
        }
    }
}
