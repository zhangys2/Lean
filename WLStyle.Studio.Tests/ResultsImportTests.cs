using System.Text.Json;
using NUnit.Framework;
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
}
