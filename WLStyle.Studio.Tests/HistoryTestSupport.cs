using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
    IReadOnlyList<HistoryCurveSpec> Curve = null,
    string ManifestStatus = null,
    string AccountCurrency = "USD",
    IReadOnlyList<HistoryTradeSpec> Trades = null);

internal sealed record HistoryCurveSpec(
    string TimeUtc, decimal Equity, decimal Drawdown, decimal? DrawdownPercent = null);

internal sealed record HistoryTradeSpec(
    string Symbol, string Entry, string Exit, decimal Quantity,
    decimal NetProfit, decimal Fees, int BarsHeld = 1, decimal? ReturnPercent = null,
    decimal EntryPrice = 1m, decimal ExitPrice = 1m, decimal EntryBasis = 1m,
    decimal? Mae = null, decimal? Mfe = null, decimal? MaePercent = null, decimal? MfePercent = null,
    HistorySourceSpec EntrySource = null, HistorySourceSpec ExitSource = null);

/// <summary>One recorded strategy source of a synthetic trade row, written as the producer writes it.</summary>
internal sealed record HistorySourceSpec(string File, int Line);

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
                ["AccountCurrency"] = spec.AccountCurrency ?? string.Empty
            },
            ["Statistics"] = statistics,
            ["RuntimeStatistics"] = new Dictionary<string, object>(StringComparer.Ordinal),
            ["TotalPerformance"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["ClosedTrades"] = Array.Empty<object>()
            }
        };
        File.WriteAllText(Path.Combine(run, "result.json"), Serialize(result));
        if (spec.ManifestStatus != null)
        {
            WriteOwnership(run, spec.Id, spec.ManifestStatus);
        }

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
            var trades = spec.Trades?.Select(trade =>
            {
                var row = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["Symbol"] = trade.Symbol, ["EntryTimeUtc"] = trade.Entry,
                    ["ExitTimeUtc"] = trade.Exit, ["Quantity"] = trade.Quantity,
                    ["EntryPrice"] = trade.EntryPrice, ["ExitPrice"] = trade.ExitPrice,
                    ["Fees"] = trade.Fees, ["EntryBasis"] = trade.EntryBasis,
                    ["NetProfit"] = trade.NetProfit, ["BarsHeld"] = trade.BarsHeld,
                    ["ReturnPercent"] = trade.ReturnPercent, ["Direction"] = "Long"
                };
                // Absent stays omitted. A written 0 is a recorded excursion, which the importer
                // must not collapse into "not recorded".
                if (trade.Mae.HasValue) row["Mae"] = trade.Mae.Value;
                if (trade.Mfe.HasValue) row["Mfe"] = trade.Mfe.Value;
                if (trade.MaePercent.HasValue) row["MaePercent"] = trade.MaePercent.Value;
                if (trade.MfePercent.HasValue) row["MfePercent"] = trade.MfePercent.Value;
                if (trade.EntrySource != null) row["EntrySource"] = Source(trade.EntrySource);
                if (trade.ExitSource != null) row["ExitSource"] = Source(trade.ExitSource);
                return row;
            }).ToArray() ?? Array.Empty<object>();
            File.WriteAllText(Path.Combine(storage, "closed-trades.json"), Serialize(trades));
            File.WriteAllText(Path.Combine(storage, "nsf-positions.json"), "[]");
        }
        return run;
    }

    private static Dictionary<string, object> Source(HistorySourceSpec source) =>
        new(StringComparer.Ordinal) { ["File"] = source.File, ["Line"] = source.Line };

    /// <summary>
    /// The P5-B on-disk contract (RunStore): an empty <c>.run-owned</c> sentinel and a separate
    /// web-cased <c>manifest.json</c> whose lowercase status uses RunStatus's values.
    /// </summary>
    public static void WriteOwnership(string run, string id, string status, bool writeManifest = true)
    {
        File.WriteAllBytes(Path.Combine(run, ".run-owned"), Array.Empty<byte>());
        if (writeManifest)
        {
            File.WriteAllText(Path.Combine(run, "manifest.json"), JsonSerializer.Serialize(
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["schemaVersion"] = 2, ["id"] = id, ["status"] = status, ["phase"] = status,
                    ["strategy"] = "local", ["resultId"] = status == "completed" ? id : string.Empty,
                    ["failureCode"] = "none", ["events"] = Array.Empty<object>()
                }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    /// <summary>
    /// Artifact identity under the results root, excluding reserved Studio/P5-B root entries
    /// (any relative path whose first segment starts with <c>.</c>, including
    /// <c>.studio-runner.lock</c> and <c>.studio-trash/</c>). Those are not run artifacts and the
    /// live runner lock is held <c>FileShare.None</c>, so hashing must not open it.
    /// </summary>
    public static Dictionary<string, string> HashTree(ScratchRoots scratch)
    {
        var root = scratch.Results;
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            var first = relative.Split('/', 2)[0];
            if (first.StartsWith('.'))
            {
                continue;
            }
            using var sha = System.Security.Cryptography.SHA256.Create();
            using var stream = File.OpenRead(path);
            hashes[relative] = Convert.ToHexString(sha.ComputeHash(stream));
        }
        return hashes;
    }

    public static JsonElement Parse(string body) => JsonDocument.Parse(body).RootElement.Clone();

    public static JsonElement Get(this JsonElement element, string name)
    {
        Assert.IsTrue(element.TryGetProperty(name, out var value), $"Missing JSON property '{name}'.");
        return value;
    }

    public static string[] Strings(this JsonElement array) =>
        array.EnumerateArray().Select(item => item.GetString()).ToArray();

    /// <summary>Reflective seams keep new behavioural tests compilable against the reviewed commit.</summary>
    public static void SetSeam(Type type, string name, object value)
    {
        var property = type.GetProperty(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.IsNotNull(property, $"Seam {type.Name}.{name} is absent.");
        property.SetValue(null, value);
    }

    public static T GetSeam<T>(Type type, string name)
    {
        var property = type.GetProperty(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.IsNotNull(property, $"Seam {type.Name}.{name} is absent.");
        return (T)property.GetValue(null);
    }

    private static string Serialize(object value) =>
        JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = false });

    /// <summary>Real Kestrel host on an OS-assigned port, with the origin gate pointed at it.</summary>
    internal sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private Host(WebApplication app, HttpClient client, ScratchRoots scratch, bool ownsScratch)
        {
            _app = app;
            _ownsScratch = ownsScratch;
            Client = client;
            Scratch = scratch;
            BaseUrl = app.Urls.First();
        }

        private readonly bool _ownsScratch;
        private CookieContainer _cookies = new();

        public HttpClient Client { get; }
        public ScratchRoots Scratch { get; }
        public string BaseUrl { get; }
        /// <summary>A1's local-mode default origin for port 0; deterministic with an OS-assigned port.</summary>
        public string Origin => "http://localhost:0";

        public static async Task<Host> StartAsync(ScratchRoots scratch = null, string contentRoot = null,
            bool remote = false)
        {
            var owns = scratch == null;
            scratch ??= NewScratch();
            var previousHook = StudioBinding.AllowLoopbackInRemoteMode;
            WebApplication app = null;
            try
            {
                // After P5-B, Studio always loads BacktestRunOptions at host start. History tests
                // never launch a run; use an executable launcher kind so DotnetPath is not required
                // on PATH, and still pin an absolute DotnetPath for any code path that reads it.
                var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
                if (string.IsNullOrWhiteSpace(dotnetRoot))
                {
                    dotnetRoot = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
                }
                var settings = new Dictionary<string, string>
                {
                    ["Studio:Bind"] = "127.0.0.1",
                    ["Studio:Port"] = "0",
                    ["Studio:RemoteAccessEnabled"] = remote ? "true" : "false",
                    ["Studio:Roots:LeanCheckout"] = scratch.Lean,
                    ["Studio:Roots:StrategyWorkspace"] = scratch.Strategy,
                    ["Studio:Roots:Data"] = scratch.Data,
                    ["Studio:Roots:Results"] = scratch.Results,
                    ["Studio:Backtests:LauncherKind"] = "executable",
                    ["Studio:Backtests:LauncherAssembly"] = "fixtures/history-no-launch.py",
                    ["Studio:Backtests:WorkingDirectory"] = "fixtures",
                    ["Studio:Backtests:DotnetPath"] = Path.Combine(dotnetRoot, "dotnet")
                };
                if (remote)
                {
                    // A1's remote mode on loopback, through its own test hook. The credential sits
                    // outside every root and outside the content root.
                    StudioBinding.AllowLoopbackInRemoteMode = true;
                    contentRoot ??= Directory.CreateDirectory(Path.Combine(scratch.Parent, "content")).FullName;
                    settings["Studio:RemoteBind"] = "127.0.0.1";
                    settings["Studio:CredentialPath"] = Path.Combine(scratch.Parent, "state", "credential");
                    settings["Studio:AllowedOrigins:0"] = "http://localhost:0";
                }
                var builder = StudioHost.CreateBuilder(Array.Empty<string>(), contentRoot ?? scratch.ContentRoot);
                builder.Configuration.AddInMemoryCollection(settings);
                app = StudioHost.Build(builder);
                await app.StartAsync();
                // Port 0 is OS-assigned. A1's default local origins include http://localhost:0,
                // which tests send explicitly, so no port reservation race is needed.
                var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true };
                var client = new HttpClient(handler) { BaseAddress = new Uri(app.Urls.First()) };
                var host = new Host(app, client, scratch, owns)
                {
                    _remote = remote,
                    _previousRemoteHook = previousHook
                };
                host._cookies = handler.CookieContainer;
                return host;
            }
            catch
            {
                StudioBinding.AllowLoopbackInRemoteMode = previousHook;
                if (app != null)
                {
                    await app.DisposeAsync();
                }
                if (owns && Directory.Exists(scratch.Parent))
                {
                    Directory.Delete(scratch.Parent, recursive: true);
                }
                throw;
            }
        }

        private bool _remote;
        private bool _previousRemoteHook;

        /// <summary>Remote mode only: signs in with the generated credential; the cookie jar keeps the session.</summary>
        public async Task<HttpStatusCode> LoginAsync()
        {
            var credential = _app.Services.GetRequiredService<RemoteCredentialStore>().Credential;
            var csrf = await CsrfAsync();
            using var request = Mutate(HttpMethod.Post, "/api/auth/login", csrf, body: new { credential });
            var response = await Client.SendAsync(request);
            return response.StatusCode;
        }

        /// <summary>
        /// Remote mode: a second cookie jar + login so delete-token session binding can be proven
        /// across two authenticated principals on the same host.
        /// </summary>
        public async Task<(HttpClient Client, Func<HttpMethod, string, string, string, object, HttpRequestMessage> Mutate, Func<Task<string>> Csrf)>
            LoginSecondSessionAsync()
        {
            var credential = _app.Services.GetRequiredService<RemoteCredentialStore>().Credential;
            var cookies = new CookieContainer();
            var handler = new HttpClientHandler { CookieContainer = cookies, UseCookies = true };
            var client = new HttpClient(handler) { BaseAddress = new Uri(BaseUrl) };
            await client.GetAsync("/api/health");
            var csrfCookie = cookies.GetCookies(new Uri(BaseUrl))
                .Cast<Cookie>().First(cookie => cookie.Name == StudioSecurityMiddleware.CsrfCookie).Value;
            using (var login = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login"))
            {
                login.Headers.Add(StudioSecurityMiddleware.CsrfHeader, csrfCookie);
                login.Headers.Add("Origin", Origin);
                login.Content = JsonContent.Create(new { credential });
                var response = await client.SendAsync(login);
                Assert.IsTrue(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent,
                    await response.Content.ReadAsStringAsync());
            }
            await client.GetAsync("/api/health");
            async Task<string> Csrf()
            {
                var stored = cookies.GetCookies(new Uri(BaseUrl))
                    .Cast<Cookie>().FirstOrDefault(cookie =>
                        cookie.Name == StudioSecurityMiddleware.CsrfCookie);
                Assert.IsNotNull(stored);
                return stored.Value;
            }
            HttpRequestMessage Mutate(HttpMethod method, string path, string csrf, string confirmToken, object body)
            {
                var request = new HttpRequestMessage(method, path);
                request.Headers.Add(StudioSecurityMiddleware.CsrfHeader, csrf);
                request.Headers.Add("Origin", Origin);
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
            return (client, Mutate, Csrf);
        }

        /// <summary>Sends an unnormalized request target so A1's raw guard can be exercised.</summary>
        public async Task<HttpStatusCode> SendRawPostAsync(string target, string csrf)
        {
            var port = new Uri(BaseUrl).Port;
            using var socket = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await socket.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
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
            await stream.WriteAsync(bytes, timeout.Token);
            var line = new StringBuilder();
            var one = new byte[1];
            while (!line.ToString().Contains("\r\n", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(one, timeout.Token);
                if (read == 0 || line.Length > 512)
                {
                    break;
                }
                line.Append((char)one[0]);
            }
            var parts = line.ToString().Split(' ', 3);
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
            try
            {
                await _app.StopAsync();
                await _app.DisposeAsync();
            }
            finally
            {
                if (_remote)
                {
                    StudioBinding.AllowLoopbackInRemoteMode = _previousRemoteHook;
                }
            }
            if (_ownsScratch)
            {
                Directory.Delete(Scratch.Parent, recursive: true);
            }
        }
    }
}
