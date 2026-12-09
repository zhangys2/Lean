using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// The chart limits Studio sends with a capture run: they must cover the whole bar range with every
/// requested indicator family and its markers, stay inside the ranges the engine accepts, and reach
/// the run config.
/// </summary>
[TestFixture]
public sealed class ChartCaptureBudgetTests
{
    private static readonly string[] AllIndicators = { "SMA", "EMA", "BB", "RSI", "MACD", "ATR" };

    private static long Value(IReadOnlyDictionary<string, string> parameters, string key) =>
        long.Parse(parameters[key], System.Globalization.CultureInfo.InvariantCulture);

    [Test]
    public void SeriesCountFollowsWhatEachFamilyPlots()
    {
        Assert.AreEqual(1, ChartCaptureBudget.SeriesCount(new[] { "SMA" }));
        Assert.AreEqual(3, ChartCaptureBudget.SeriesCount(new[] { "BB" }));
        Assert.AreEqual(3, ChartCaptureBudget.SeriesCount(new[] { "MACD" }));
        Assert.AreEqual(10, ChartCaptureBudget.SeriesCount(AllIndicators),
            "all six families plot ten series");
        Assert.AreEqual(5, ChartCaptureBudget.SeriesCount(new[] { "SMA", "RSI", "MACD" }),
            "the five-series case: SMA, RSI, MACD line, signal and histogram");
        Assert.AreEqual(0, ChartCaptureBudget.SeriesCount(null));
        Assert.AreEqual(0, ChartCaptureBudget.SeriesCount(Array.Empty<string>()));
        Assert.AreEqual(0, ChartCaptureBudget.SeriesCount(new[] { "NOT-A-FAMILY" }),
            "an unknown name reserves nothing");
    }

    [Test]
    public void LimitsCoverEveryBarWithAllSeriesAndMarkers()
    {
        var parameters = ChartCaptureBudget.Parameters(1, AllIndicators);
        var bars = Value(parameters, "wl-charts-max-bars");
        var markers = Value(parameters, "wl-charts-max-markers");
        var indicators = Value(parameters, "wl-charts-max-indicators");
        var points = Value(parameters, "wl-charts-max-points");

        Assert.AreEqual(bars * 10, indicators,
            "one value per series per bucket: ten series for all six families");
        Assert.AreEqual(bars + markers + indicators, points,
            "points cover bars, markers and indicator values together");
        Assert.GreaterOrEqual(bars, 4000, "a five-day minute capture needs at least 1950 bars");
        Assert.LessOrEqual(points, 500_000, "the engine caps max-points at 500000");
        Assert.LessOrEqual(indicators, 200_000, "the engine caps max-indicators at 200000");
    }

    [Test]
    public void LimitsStayInsideTheEngineRanges()
    {
        foreach (var (indicators, symbols) in new[]
                 {
                     (Array.Empty<string>(), 1), (new[] { "SMA" }, 1), (AllIndicators, 8),
                     (AllIndicators, 64), (new[] { "MACD" }, 0)
                 })
        {
            var parameters = ChartCaptureBudget.Parameters(symbols, indicators);
            CollectionAssert.AreEquivalent(ChartCaptureBudget.Keys.Where(key => key.StartsWith("wl-charts-max", StringComparison.Ordinal)),
                parameters.Keys, "every per-run limit is sent");

            var bars = Value(parameters, "wl-charts-max-bars");
            var markers = Value(parameters, "wl-charts-max-markers");
            var indicatorValues = Value(parameters, "wl-charts-max-indicators");
            var points = Value(parameters, "wl-charts-max-points");
            var budgetSymbols = Value(parameters, "wl-charts-max-symbols");
            var bytes = Value(parameters, "wl-charts-max-bytes");
            var runPoints = Value(parameters, "wl-charts-max-run-points");
            var runBytes = Value(parameters, "wl-charts-max-run-bytes");

            Assert.That(bars, Is.InRange(1, 100_000));
            Assert.That(markers, Is.InRange(0, 100_000));
            Assert.That(indicatorValues, Is.InRange(0, 200_000));
            Assert.That(points, Is.InRange(1, 500_000));
            Assert.That(budgetSymbols, Is.InRange(1, 64));
            Assert.That(bytes, Is.InRange(256, 64 * 1024 * 1024));
            Assert.That(runPoints, Is.InRange(1, 1_000_000));
            Assert.That(runBytes, Is.InRange(256, 256 * 1024 * 1024));
            Assert.AreEqual(Math.Clamp(symbols, 1, ChartCaptureBudget.MaxSymbols), budgetSymbols,
                "the symbol count is clamped to what Studio allows");
            Assert.AreEqual(budgetSymbols * points, runPoints, "run points scale with the symbols");
            Assert.AreEqual(budgetSymbols * bytes, runBytes, "run bytes scale with the symbols");
        }
    }

    [Test]
    public void ABudgetWithoutIndicatorsStillPlotsEveryBarAndMarker()
    {
        var parameters = ChartCaptureBudget.Parameters(1, Array.Empty<string>());
        Assert.AreEqual(0, Value(parameters, "wl-charts-max-indicators"));
        Assert.AreEqual(Value(parameters, "wl-charts-max-bars") + Value(parameters, "wl-charts-max-markers"),
            Value(parameters, "wl-charts-max-points"));
        Assert.LessOrEqual(Value(parameters, "wl-charts-max-bytes"), 4 * 1024 * 1024,
            "price and markers alone need a small ceiling");
    }

    [Test]
    public void CaptureRunCarriesTheLimitsIntoThePostedParameters()
    {
        var (catalog, _) = Build();
        var settings = BacktestTestSupport.Settings();
        var descriptor = catalog.Find(settings.Strategy);
        settings.CaptureCharts = new ChartCaptureSettings
        {
            Enabled = true, Symbols = new[] { "SPY", "QQQ" }, Indicators = new[] { "SMA", "RSI", "MACD" }
        };

        var passed = BacktestValidation.PassedParameters(settings, descriptor);
        var expected = ChartCaptureBudget.Parameters(2, settings.CaptureCharts.Indicators);
        foreach (var (key, value) in expected)
        {
            Assert.AreEqual(value, passed[key], key + " reached the run config unchanged");
        }
        Assert.AreEqual("true", passed["wl-charts"]);
        Assert.AreEqual("SPY,QQQ", passed["wl-charts-symbols"]);
        Assert.AreEqual("SMA,RSI,MACD", passed["wl-charts-indicators"]);
    }

    [Test]
    public void TheConfigWriterAcceptsTheLimitsAndNothingElseUnderThatPrefix()
    {
        var roots = BacktestTestSupport.NewScratch("chart-budget-config");
        var resolver = new RootedPathResolver(roots.Paths);
        var options = new BacktestRunOptions
        {
            LauncherConfig = "fixtures/base-config.json",
            AlgorithmAssembly = "fixtures/QuantConnect.Algorithm.CSharp.dll"
        };
        var writer = new RunConfigWriter(roots.Paths, resolver, options);
        var store = new RunStore(roots.Paths, resolver);
        store.Create(new RunManifest
        {
            Id = "run-budget", Status = RunStatus.Queued, Phase = RunStatus.Queued,
            Strategy = BacktestTestSupport.Strategy, CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow
        });

        var studio = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["wl-charts"] = "true",
            ["wl-charts-symbols"] = "SPY",
            ["wl-charts-indicators"] = "SMA"
        };
        foreach (var (key, value) in ChartCaptureBudget.Parameters(1, new[] { "SMA" }))
        {
            studio[key] = value;
        }
        var configPath = writer.Write(store, "run-budget", BacktestTestSupport.Strategy,
            store.Leaf("run-budget", "build/QuantConnect.Algorithm.CSharp.dll"),
            new Dictionary<string, string>(StringComparer.Ordinal), studio);
        using (var document = JsonDocument.Parse(File.ReadAllText(configPath)))
        {
            var parameters = document.RootElement.GetProperty("parameters");
            foreach (var (key, value) in studio)
            {
                Assert.AreEqual(value, parameters.GetProperty(key).GetString(), key + " is written to the run config");
            }
        }

        var unknown = new Dictionary<string, string>(StringComparer.Ordinal) { ["wl-charts-max-hype"] = "1" };
        var thrown = Assert.Throws<ArgumentException>(() => writer.Write(store, "run-budget",
            BacktestTestSupport.Strategy, store.Leaf("run-budget", "build/QuantConnect.Algorithm.CSharp.dll"),
            new Dictionary<string, string>(StringComparer.Ordinal), unknown));
        StringAssert.Contains("unrecognized", thrown!.Message);
    }

    private static (StrategyCatalog Catalog, RootedPathResolver Resolver) Build()
    {
        var roots = BacktestTestSupport.NewScratch("chart-budget");
        var resolver = new RootedPathResolver(roots.Paths);
        return (new StrategyCatalog(roots.Paths, resolver, BacktestTestSupport.FixtureOptions()), resolver);
    }
}
