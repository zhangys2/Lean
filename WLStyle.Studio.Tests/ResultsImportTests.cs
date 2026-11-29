using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class ResultsImportTests
{
    [Test]
    public void PopulatedFixtureNormalizesScoreCardRun()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var document = importer.Import(ResultsTestSupport.Populated);

            Assert.AreEqual(1, document.SchemaVersion);
            Assert.AreEqual(ResultsTestSupport.Populated, document.Run.Id);
            Assert.AreEqual("Completed", document.Run.Status);
            Assert.IsTrue(document.Run.StartedUtc.HasValue);
            Assert.AreEqual("local", document.Strategy.Name);
            Assert.IsNull(document.Strategy.TypeName.Value);
            Assert.AreEqual(ResultImporter.NotRecorded, document.Strategy.TypeName.Reason);
            Assert.AreEqual("10", document.Strategy.Parameters["ema-fast"]);

            Assert.IsNull(document.Configuration.Dataset.Value);
            Assert.IsNull(document.Configuration.Resolution.Value);
            Assert.AreEqual(ResultImporter.NotRecorded, document.Configuration.MarginFactor.Reason);
            Assert.AreEqual("USD", document.Configuration.AccountCurrency);
            Assert.AreEqual("100000", document.Configuration.StartingCapital.Value);
            StringAssert.Contains("derived from result events/trades", document.Configuration.Symbols.Reason);
            Assert.IsTrue(document.Configuration.Symbols.Value.Contains("SPY"));

            Assert.AreEqual("available", document.LeanStatistics.Availability);
            var fees = document.LeanStatistics.Values["Total Fees"];
            Assert.AreEqual("$2.00", fees.RawValue);
            Assert.AreEqual(2m, fees.ParsedValue);
            Assert.AreEqual("currency", fees.Unit);
            var drawdown = document.LeanStatistics.Values["Drawdown"];
            Assert.AreEqual("0%", drawdown.RawValue);
            Assert.AreEqual(0m, drawdown.ParsedValue);
            Assert.AreEqual("percent", drawdown.Unit);
            Assert.IsNull(document.LeanStatistics.Values["Lowest Capacity Asset"].ParsedValue);

            Assert.AreEqual("available", document.WLStatistics.Availability);
            Assert.AreEqual("-2.086462660", document.WLStatistics.Values["WL_NetProfit"]);
            Assert.AreEqual("1", document.WLStatistics.Values["WL_TradeCount"]);
            Assert.IsFalse(document.WLStatistics.Values.ContainsKey("WL_SharpeRatio"));
            Assert.AreEqual(0, document.AdditionalStatistics.Count);

            Assert.AreEqual("available", document.ScoreCard.Availability);
            Assert.AreEqual(-2.086462660m, document.ScoreCard.NetProfit);
            Assert.AreEqual(4, document.ScoreCard.EquityAndDrawdownCurve.Value.Count);
            Assert.AreEqual(100000m, document.ScoreCard.EquityAndDrawdownCurve.Value[0].Equity);
            Assert.AreEqual(1, document.ScoreCard.ClosedTrades.Value.Count);
            Assert.AreEqual("SPY R735QTJ8XC9X", document.ScoreCard.ClosedTrades.Value[0].Symbol);
            Assert.AreEqual("Long", document.ScoreCard.ClosedTrades.Value[0].Direction.Value);
            Assert.IsNull(document.ScoreCard.ClosedTrades.Value[0].Direction.Reason);
            Assert.AreEqual("available", document.ScoreCard.NsfPositions.Availability);
            Assert.AreEqual(0, document.ScoreCard.NsfPositions.Value.Count);

            Assert.AreEqual("unavailable", document.MonthlyReturns.Availability);
            Assert.AreEqual("unavailable", document.AnnualReturns.Availability);
            Assert.AreEqual("unavailable", document.Optimizer.Availability);
            Assert.AreEqual(ResultImporter.ProvisionalOptimizer, document.Optimizer.ContractStatus);
            Assert.AreEqual("unavailable", document.PriceChart.Availability);
            Assert.IsTrue(document.Artifacts.Any(artifact =>
                artifact.Kind == "scorecard-closed-trades" && artifact.Availability == "available"
                && artifact.Path == "storage/wl-scorecard/closed-trades.json"));
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void MissingTradeDirectionIsNullAndNeverInferred()
    {
        var scratch = ResultsTestSupport.NewScratch("no-direction");
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var document = importer.Import("no-direction");
            var direction = document.ScoreCard.ClosedTrades.Value[0].Direction;
            Assert.IsNull(direction.Value);
            Assert.AreEqual(ResultImporter.NotRecorded, direction.Reason);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void PartialFixtureKeepsAvailableArtifactsAndReportsMissingCurve()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Partial);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var document = importer.Import(ResultsTestSupport.Partial);

            Assert.AreEqual("available", document.ScoreCard.Availability);
            Assert.AreEqual("unavailable", document.ScoreCard.EquityAndDrawdownCurve.Availability);
            Assert.AreEqual(ResultImporter.NotPersisted, document.ScoreCard.EquityAndDrawdownCurve.Reason);
            Assert.IsNull(document.ScoreCard.EquityAndDrawdownCurve.Value);
            Assert.AreEqual("available", document.ScoreCard.ClosedTrades.Availability);
            Assert.AreEqual(1, document.ScoreCard.ClosedTrades.Value.Count);
            Assert.AreEqual("available", document.ScoreCard.NsfPositions.Availability);
            Assert.AreEqual(0, document.ScoreCard.NsfPositions.Value.Count);
            Assert.IsTrue(document.Artifacts.Any(artifact =>
                artifact.Kind == "scorecard-equity-drawdown" && artifact.Availability == "unavailable"));
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void TruncatedFixtureThrowsAndLeavesSourceBytesUnchanged()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Malformed);
        var source = Path.Combine(ResultsTestSupport.FixturesDirectory, "malformed");
        var before = ResultsTestSupport.HashTree(source);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            Assert.Throws<ResultImportException>(() => importer.Import(ResultsTestSupport.Malformed));
            Assert.AreEqual(before, ResultsTestSupport.HashTree(source));
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void SampleContractFixtureKeepsUnavailableSections()
    {
        // Read as JSON: SourceValue<decimal>.Value is non-nullable in v1 while the fixture writes null.
        using var document = JsonDocument.Parse(File.ReadAllText(ResultsTestSupport.SampleFixturePath));
        var root = document.RootElement;

        Assert.AreEqual(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual("df5cebfd-6454-4103-b576-e6bc2d7c2243",
            root.GetProperty("run").GetProperty("id").GetString());
        foreach (var section in new[] { "monthlyReturns", "annualReturns", "priceChart" })
        {
            Assert.AreEqual("unavailable", root.GetProperty(section).GetProperty("availability").GetString());
        }
        Assert.AreEqual("provisional", root.GetProperty("optimizer").GetProperty("availability").GetString());
    }

    [Test]
    public void TraversalAbsoluteAndNestedIdsAreRejected()
    {
        var scratch = ResultsTestSupport.NewScratch();
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            Assert.Throws<UnauthorizedAccessException>(() => importer.Import("../outside"));
            Assert.Throws<UnauthorizedAccessException>(() => importer.Import("/etc/passwd"));
            Assert.Throws<UnauthorizedAccessException>(() => importer.Import("nested/run"));
            Assert.Throws<UnauthorizedAccessException>(() => importer.Import("..\\outside"));
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void OutOfRootFixturePathIsRejectedByResolver()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(ResultsTestSupport.FixturesDirectory, "malformed", "out-of-root.json")));
        var artifactPath = document.RootElement.GetProperty("artifactPath").GetString();
        var scratch = ResultsTestSupport.NewScratch();
        try
        {
            var resolver = new RootedPathResolver(scratch.Paths);
            Assert.AreEqual("../../outside/equity-drawdown.json", artifactPath);
            Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", artifactPath));
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void OptimizerArtifactsStayUnavailableUntilPr9Merges()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Optimizer);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var document = importer.Import(ResultsTestSupport.Optimizer);
            Assert.AreEqual("unavailable", document.Optimizer.Availability);
            Assert.AreEqual(ResultImporter.ProvisionalOptimizer, document.Optimizer.ContractStatus);
            Assert.AreEqual(0, document.Optimizer.Candidates.Count);
            Assert.AreEqual(0, document.Optimizer.WalkForwardWindows.Count);
            Assert.IsTrue(document.Artifacts.Any(artifact =>
                artifact.Kind == "optimizer-table" && artifact.Availability == "unavailable"));
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void ImportNeverWritesToFixtureSources()
    {
        var sources = new[]
        {
            Path.Combine(ResultsTestSupport.FixturesDirectory, "p4-scorecard"),
            Path.Combine(ResultsTestSupport.FixturesDirectory, "malformed"),
            Path.Combine(ResultsTestSupport.TestsDirectory, "TestData", "optimizer-run")
        };
        var before = sources.ToDictionary(path => path, path => ResultsTestSupport.HashTree(path));
        var scratch = ResultsTestSupport.NewScratch(
            ResultsTestSupport.Populated, ResultsTestSupport.Malformed, ResultsTestSupport.Optimizer);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            importer.TryImport(ResultsTestSupport.Populated, out _);
            importer.TryImport(ResultsTestSupport.Malformed, out _);
            importer.TryImport(ResultsTestSupport.Optimizer, out _);
            foreach (var path in sources)
            {
                Assert.AreEqual(before[path], ResultsTestSupport.HashTree(path));
            }
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void NoStorageFixtureClearsScoreCardScalarsButKeepsWlStatistics()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            Directory.Delete(Path.Combine(scratch.Results, ResultsTestSupport.Populated, "storage"), recursive: true);
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var document = importer.Import(ResultsTestSupport.Populated);

            Assert.AreEqual("unavailable", document.ScoreCard.Availability);
            Assert.AreEqual(ResultImporter.NotAttributable, document.ScoreCard.Reason);
            Assert.IsNull(document.ScoreCard.StartingEquity);
            Assert.IsNull(document.ScoreCard.EndingEquity);
            Assert.IsNull(document.ScoreCard.NetProfit);
            Assert.IsNull(document.ScoreCard.SharpeRatio);
            Assert.IsNull(document.ScoreCard.TradeCount);
            Assert.IsNull(document.ScoreCard.NsfCount);
            Assert.IsNull(document.ScoreCard.EquityAndDrawdownCurve.Value);
            Assert.IsNull(document.ScoreCard.ClosedTrades.Value);

            Assert.AreEqual("available", document.WLStatistics.Availability);
            Assert.AreEqual("-2.086462660", document.WLStatistics.Values["WL_NetProfit"]);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void SourceKeysStayVerbatimAndMixedCaseCollisionIsAmbiguous()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var summaryPath = Path.Combine(scratch.Results, ResultsTestSupport.Populated, "summary.json");
            var text = File.ReadAllText(summaryPath).Replace(
                "\"Total Fees\": \"$2.00\"",
                "\"Total Fees\": \"$2.00\", \"total fees\": \"$9.00\"",
                StringComparison.Ordinal);
            Assert.AreNotEqual(File.ReadAllText(summaryPath), text);
            File.WriteAllText(summaryPath, text);

            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var values = importer.Import(ResultsTestSupport.Populated).LeanStatistics.Values;
            var verbatim = (VerbatimMetricDictionary<Contract.LeanMetricValue>)values;

            Assert.AreEqual(2, values.Count(pair =>
                string.Equals(pair.Key, "Total Fees", StringComparison.OrdinalIgnoreCase)));
            Assert.AreEqual("$2.00", values["Total Fees"].RawValue, "an exact spelling wins");
            Assert.AreEqual("$9.00", values["total fees"].RawValue);
            Assert.IsTrue(verbatim.AmbiguousKeys.Contains("TOTAL FEES"));
            Assert.IsFalse(verbatim.TryGetValue("TOTAL FEES", out _),
                "a mixed-case collision must not silently choose a value");
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void RuleMetadataAndUnitParsingBoundaries()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var document = importer.Import(ResultsTestSupport.Populated);

            Assert.IsNull(document.Strategy.TypeName.Value);
            Assert.AreEqual(ResultImporter.NotRecorded, document.Strategy.TypeName.Reason);
            Assert.IsNull(document.Configuration.Dataset.Value);
            Assert.AreEqual(ResultImporter.NotRecorded, document.Configuration.Dataset.Reason);
            Assert.IsNull(document.Configuration.Resolution.Value);
            Assert.AreEqual(ResultImporter.NotRecorded, document.Configuration.Resolution.Reason);
            Assert.AreEqual(ResultImporter.NotRecorded, document.Configuration.MarginFactor.Reason);
            Assert.AreEqual("Completed", document.Run.Status);

            var runtimePath = Path.Combine(scratch.Results, ResultsTestSupport.Populated, "summary.json");
            var node = JsonNode.Parse(File.ReadAllText(runtimePath));
            var statistics = node["Statistics"].AsObject();
            statistics["UnitProbe"] = "12";
            statistics["PercentProbe"] = "12%";
            statistics["MoneyProbe"] = "$1,234.50";
            statistics["OnlyPercent"] = "%";
            statistics["OnlyDollar"] = "$";
            File.WriteAllText(runtimePath, node.ToJsonString());

            var updated = importer.Import(ResultsTestSupport.Populated).LeanStatistics.Values;
            Assert.IsNull(updated["UnitProbe"].ParsedValue);
            Assert.IsNull(updated["UnitProbe"].Unit);
            Assert.AreEqual(12m, updated["PercentProbe"].ParsedValue);
            Assert.AreEqual("percent", updated["PercentProbe"].Unit);
            Assert.AreEqual(1234.50m, updated["MoneyProbe"].ParsedValue);
            Assert.AreEqual("currency", updated["MoneyProbe"].Unit);
            Assert.IsNull(updated["OnlyPercent"].ParsedValue);
            Assert.IsNull(updated["OnlyDollar"].ParsedValue);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void UndocumentedWlKeysStayInAdditionalStatistics()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var path = Path.Combine(scratch.Results, ResultsTestSupport.Populated, "summary.json");
            var node = JsonNode.Parse(File.ReadAllText(path));
            var runtime = node["RuntimeStatistics"].AsObject();
            runtime["WL_GateWarmupObserved"] = "True";
            File.WriteAllText(path, node.ToJsonString());

            var document = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths))
                .Import(ResultsTestSupport.Populated);
            Assert.IsFalse(document.WLStatistics.Values.ContainsKey("WL_GateWarmupObserved"));
            Assert.AreEqual("True", document.AdditionalStatistics["WL_GateWarmupObserved"]);
            Assert.AreEqual("WL_GateWarmupObserved", document.AdditionalStatistics.Keys.Single());
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void EncodedIdsReachTheResolverAndAreRejected()
    {
        var scratch = ResultsTestSupport.NewScratch();
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            foreach (var encoded in new[] { "%2e%2e%2foutside", "..%2foutside", "%2fetc%2fpasswd", "nested%2frun" })
            {
                var decoded = Uri.UnescapeDataString(encoded);
                Assert.Throws<UnauthorizedAccessException>(() => importer.Import(decoded), encoded);
            }
            Assert.IsTrue(ResultsEndpoints.IsSafeId("run-1.2_a"));
            Assert.IsFalse(ResultsEndpoints.IsSafeId(new string('a', ResultsEndpoints.MaxReflectedIdLength + 1)));
            Assert.IsFalse(ResultsEndpoints.IsSafeId("a/b"));
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void SymlinkedRunAndArtifactAreRejected()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
        try
        {
            var outside = Path.Combine(scratch.Parent, "outside");
            Directory.CreateDirectory(outside);
            File.Copy(Path.Combine(scratch.Results, ResultsTestSupport.Populated, "result.json"),
                Path.Combine(outside, "result.json"));
            Directory.CreateSymbolicLink(
                Path.Combine(scratch.Results, "linked-run"), outside);
            Assert.Throws<UnauthorizedAccessException>(() => importer.Import("linked-run"));

            var run = Path.Combine(scratch.Results, ResultsTestSupport.Populated);
            File.Delete(Path.Combine(run, "result.json"));
            File.CreateSymbolicLink(Path.Combine(run, "result.json"), Path.Combine(outside, "result.json"));
            Assert.Throws<UnauthorizedAccessException>(() => importer.Import(ResultsTestSupport.Populated));
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void OversizedResultJsonIsRejectedByNameAndLimitsAreConfigurable()
    {
        var scratch = ResultsTestSupport.NewScratch();
        try
        {
            var run = Path.Combine(scratch.Results, "huge");
            Directory.CreateDirectory(run);
            using (var file = File.Create(Path.Combine(run, "result.json")))
            {
                file.SetLength(65L * 1024 * 1024);
            }

            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var exception = Assert.Throws<ResultLimitException>(() => importer.Import("huge"));
            StringAssert.Contains((64L * 1024 * 1024).ToString(), exception.Message);

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Studio:Results:MaxResultJsonBytes"] = "128"
            }).Build();
            var bounded = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths), configuration);
            var boundedException = Assert.Throws<ResultLimitException>(() => bounded.Import("huge"));
            StringAssert.Contains("128 byte limit", boundedException.Message);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void OversizedCandidateProbeIsSkippedWithoutReadingIt()
    {
        var scratch = ResultsTestSupport.NewScratch();
        try
        {
            var run = Path.Combine(scratch.Results, "probe");
            Directory.CreateDirectory(run);
            using (var file = File.Create(Path.Combine(run, "candidate.json")))
            {
                file.SetLength((1024 * 1024) + 1);
            }
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var exception = Assert.Throws<ResultImportException>(() => importer.Import("probe"));
            StringAssert.Contains("has no Lean result JSON", exception.Message);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void ArtifactRowLimitIsConfigurable()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Studio:Results:MaxRows"] = "2"
            }).Build();
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths), configuration);
            var document = importer.Import(ResultsTestSupport.Populated);
            Assert.AreEqual("unavailable", document.ScoreCard.EquityAndDrawdownCurve.Availability);
            StringAssert.Contains("2 row limit", document.ScoreCard.EquityAndDrawdownCurve.Reason);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void DeepResultJsonIsRejectedByName()
    {
        var scratch = ResultsTestSupport.NewScratch();
        try
        {
            var run = Path.Combine(scratch.Results, "deep");
            Directory.CreateDirectory(run);
            File.WriteAllText(Path.Combine(run, "result.json"),
                string.Concat(Enumerable.Repeat("{\"a\":", 70)) + "0" + new string('}', 70));
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var exception = Assert.Throws<ResultImportException>(() => importer.Import("deep"));
            StringAssert.Contains("JSON depth limit of 64",
                exception.Message + " | " + exception.InnerException?.Message);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void OversizedArtifactMakesOnlyThatSectionUnavailable()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var path = Path.Combine(scratch.Results, ResultsTestSupport.Populated,
                "storage", "wl-scorecard", "equity-drawdown.json");
            using (var file = File.Create(path))
            {
                file.SetLength(65L * 1024 * 1024);
            }
            var document = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths))
                .Import(ResultsTestSupport.Populated);

            Assert.AreEqual("available", document.ScoreCard.Availability, "other artifacts remain usable");
            Assert.AreEqual("unavailable", document.ScoreCard.EquityAndDrawdownCurve.Availability);
            StringAssert.Contains((64L * 1024 * 1024).ToString(),
                document.ScoreCard.EquityAndDrawdownCurve.Reason);
            Assert.IsNull(document.ScoreCard.EquityAndDrawdownCurve.Value);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [TestCase("equity-drawdown.json", "missing", "malformed artifact: equity-drawdown.json row 0 field Drawdown")]
    [TestCase("closed-trades.json", "timestamp", "malformed artifact: closed-trades.json row 0 field EntryTimeUtc")]
    [TestCase("nsf-positions.json", "decimal", "malformed artifact: nsf-positions.json row 0 field Quantity")]
    public void MalformedArtifactRowRejectsWholeSection(string file, string defect, string expectedReason)
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var path = Path.Combine(scratch.Results, ResultsTestSupport.Populated,
                "storage", "wl-scorecard", file);
            switch (defect)
            {
                case "missing":
                    File.WriteAllText(path, "[{\"TimeUtc\":\"2024-01-01T00:00:00Z\",\"Equity\":100000}]");
                    break;
                case "timestamp":
                    var trades = JsonNode.Parse(File.ReadAllText(path));
                    trades[0]["EntryTimeUtc"] = "not-a-date";
                    File.WriteAllText(path, trades.ToJsonString());
                    break;
                default:
                    File.WriteAllText(path,
                        "[{\"Symbol\":\"SPY\",\"SignalTimeUtc\":\"2024-01-01T00:00:00Z\"," +
                        "\"Reason\":\"probe\",\"Quantity\":\"1e1000\"}]");
                    break;
            }

            var document = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths))
                .Import(ResultsTestSupport.Populated);
            var section = file == "equity-drawdown.json"
                ? document.ScoreCard.EquityAndDrawdownCurve.Availability
                : file == "closed-trades.json"
                    ? document.ScoreCard.ClosedTrades.Availability
                    : document.ScoreCard.NsfPositions.Availability;
            var reason = file == "equity-drawdown.json"
                ? document.ScoreCard.EquityAndDrawdownCurve.Reason
                : file == "closed-trades.json"
                    ? document.ScoreCard.ClosedTrades.Reason
                    : document.ScoreCard.NsfPositions.Reason;

            Assert.AreEqual("unavailable", section);
            Assert.AreEqual(expectedReason, reason);
            Assert.IsTrue(document.Artifacts.Any(artifact => artifact.Reason == expectedReason));
            if (file == "equity-drawdown.json")
            {
                Assert.IsNull(document.ScoreCard.EquityAndDrawdownCurve.Value);
            }
            else if (file == "closed-trades.json")
            {
                Assert.IsNull(document.ScoreCard.ClosedTrades.Value);
            }
            else
            {
                Assert.IsNull(document.ScoreCard.NsfPositions.Value);
            }
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void ImportedScratchTreeIsUnchangedOnSuccessAndFailure()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated, ResultsTestSupport.Malformed);
        var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
        var before = ResultsTestSupport.HashTree(scratch.Results);
        try
        {
            Assert.IsTrue(importer.TryImport(ResultsTestSupport.Populated, out _));
            Assert.IsFalse(importer.TryImport(ResultsTestSupport.Malformed, out _));
            Assert.AreEqual(before, ResultsTestSupport.HashTree(scratch.Results));
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }
}
