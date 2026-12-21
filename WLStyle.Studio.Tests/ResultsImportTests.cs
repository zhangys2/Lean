using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Configuration;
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
            foreach (var section in new[] { document.MonthlyReturns, document.AnnualReturns })
            {
                Assert.AreEqual("percent", section.Unit);
                Assert.IsEmpty(section.Values);
                StringAssert.Contains("not recorded", section.Reason);
                Assert.IsEmpty(section.Periods);
            }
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
    public void OldReturnJsonKeepsBothPositionalShapesAndDefaults()
    {
        var old = JsonSerializer.Deserialize<Contract.ReturnSeriesSection>(
            """{"availability":"available","unit":"percent","values":[{"periodStart":"2024-01-01","return":10}]}""",
            JsonSerializerOptions.Web);
        var json = JsonSerializer.SerializeToNode(old, JsonSerializerOptions.Web);
        var (status, unit, points) = json.Deserialize<Contract.ReturnSeriesSection>(JsonSerializerOptions.Web);
        var (date, value) = points.Single();
        Assert.AreEqual(("available", "percent", new DateOnly(2024, 1, 1), 10m), (status, unit, date, value));
        foreach (var key in new[] { "reason", "timeZoneId", "enablementTimeZoneId", "tzdbVersion", "provenance", "coverage" })
            Assert.IsTrue(json.AsObject().ContainsKey(key) && json[key] == null, key);
        Assert.IsEmpty(json["periods"].AsArray());
    }

    internal static string PeriodJson(string id, bool gap = true)
    {
        var root = JsonNode.Parse("""
            {"SchemaVersion":1,"Provenance":"ScoreCard","TimeZoneId":"UTC","EnablementTimeZoneId":"UTC","TzdbVersion":"2025a",
             "ConfiguredStartLocal":"2024-01-01T00:00:00","ConfiguredEndLocal":"2024-01-31T23:59:59.9999999",
             "StartingEquity":100,"StartingEquityTimeUtc":"2024-01-01T00:00:00+00:00",
             "ObservedStartTimeUtc":"2024-01-30T20:00:00Z","ObservedEndTimeUtc":"2024-01-30T20:00:00Z",
             "RatioOptions":{"MonthlyMinimumAcceptableReturn":0.01,"MonthlyRiskFreeReturns":{"2024-01-01T00:00:00":0.002}},
             "Diagnostics":{"EligiblePointCount":1,"WarmupSliceCount":2,"MissingBarSliceCount":0,"FillForwardOnlySliceCount":0,
                            "NonIncreasingTimestampCount":0,"RejectedTimestamps":[]},
             "Monthly":{"Availability":"available","Reason":null,"Unit":"fraction","Rows":[
                {"PeriodStart":"2024-01-01","PeriodEnd":"2024-01-31","Return":0.1,"Reason":null,
                 "PreviousCloseTimeUtc":"2024-01-01T00:00:00Z","PreviousCloseEquity":100,
                 "CloseTimeUtc":"2024-01-30T20:00:00Z","CloseEquity":110,"IsPartial":false,"Warnings":[]}]}}
            """);
        root["StudioRunId"] = id;
        root["AlgorithmId"] = BacktestTestSupport.Strategy;
        var year = root["Annual"] = root["Monthly"].DeepClone();
        year["Availability"] = "partial";
        year["Rows"][0]["PeriodEnd"] = "2024-12-31";
        year["Rows"][0]["IsPartial"] = true;
        if (gap)
        {
            root["ConfiguredEndLocal"] = "2024-02-29T23:59:59.9999999";
            root["Monthly"]["Availability"] = "partial";
            year["Rows"][0]["Warnings"] = new JsonArray("missing-monthly-boundary", "reconciliation-exception");
            root["Monthly"]["Rows"].AsArray().Add(JsonNode.Parse("""
                {"PeriodStart":"2024-02-01","PeriodEnd":"2024-02-29","Return":null,"Reason":"missing-current-close",
                 "PreviousCloseTimeUtc":"2024-01-30T20:00:00Z","PreviousCloseEquity":110,"CloseTimeUtc":null,
                 "CloseEquity":null,"IsPartial":false,"Warnings":["reconciliation-exception"]}
                """));
        }
        return root.ToJsonString();
    }

    private sealed class PeriodRun : IDisposable
    {
        private readonly ScratchRoots _scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        public string Folder => Path.Combine(_scratch.Results, ResultsTestSupport.Populated);
        public string FileName => Path.Combine(Folder, "storage", "wl-scorecard", "period-returns.json");
        public string Manifest => Path.Combine(Folder, "manifest.json");
        public ResultImporter Importer { get; }
        public PeriodRun(string option = null, string limit = null)
        {
            var type = BacktestTestSupport.Strategy;
            File.WriteAllText(Manifest, JsonSerializer.Serialize(new { strategy = type, builtType = type }));
            var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
            if (option != null) config["Studio:Results:" + option] = limit;
            Importer = new ResultImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths), config);
        }
        public Contract.StudioResultDocument Import() => Importer.Import(ResultsTestSupport.Populated);
        public void Dispose() => Directory.Delete(_scratch.Parent, true);
    }

    [Test]
    public void PeriodArrivalAndEditsInvalidateEvenWithIdenticalStats()
    {
        using var run = new PeriodRun();
        var json = PeriodJson(ResultsTestSupport.Populated);
        File.WriteAllText(Path.Combine(run.Folder, "storage", "period-returns.json"), json);
        Assert.IsEmpty(run.Import().MonthlyReturns.Values);
        File.WriteAllText(run.FileName, json);
        var first = run.Import();
        Assert.AreEqual("partial", first.MonthlyReturns.Availability);
        Assert.AreEqual(2, first.MonthlyReturns.Coverage.Diagnostics.WarmupSliceCount);
        Assert.AreEqual(0.002m, first.AnnualReturns.Coverage.RatioOptions.MonthlyRiskFreeReturns.Values.Single());
        Assert.AreEqual("missing-monthly-boundary", first.AnnualReturns.Coverage.Warnings[0]);
        Assert.AreSame(first, run.Import());
        var stamp = File.GetLastWriteTimeUtc(run.FileName);
        File.WriteAllText(run.FileName, json.Replace("0.1", "0.2").Replace("110", "120"));
        File.SetLastWriteTimeUtc(run.FileName, stamp);
        Assert.AreEqual(0.2m, run.Import().MonthlyReturns.Values.Single().Return);
        File.WriteAllText(run.FileName, PeriodJson(ResultsTestSupport.Populated, false).Replace("\"Rows\"", "\"rows\""));
        Assert.AreEqual("available", run.Import().MonthlyReturns.Availability);
        stamp = File.GetLastWriteTimeUtc(run.Manifest);
        File.WriteAllText(run.Manifest, File.ReadAllText(run.Manifest).Replace("Regression", "RegressioX"));
        File.SetLastWriteTimeUtc(run.Manifest, stamp);
        Assert.AreEqual(ResultImporter.NotAttributable, run.Import().MonthlyReturns.Reason);
    }

    [TestCase("StudioRunId", null), TestCase("StudioRunId", "other")]
    [TestCase("AlgorithmId", null), TestCase("AlgorithmId", "other")]
    [TestCase("strategy", "other"), TestCase("builtType", "other"), TestCase("manifest", null)]
    public void ForeignPeriodsAreNeverAttributed(string field, string value)
    {
        using var run = new PeriodRun();
        File.WriteAllText(run.FileName, PeriodJson(ResultsTestSupport.Populated));
        var file = field is "StudioRunId" or "AlgorithmId" ? run.FileName : run.Manifest;
        var node = JsonNode.Parse(File.ReadAllText(file)).AsObject();
        if (value == null) node.Remove(field); else node[field] = value;
        if (field == "manifest") File.Delete(file); else File.WriteAllText(file, node.ToJsonString());
        var doc = run.Import();
        foreach (var series in new[] { doc.MonthlyReturns, doc.AnnualReturns })
        {
            Assert.IsEmpty(series.Values);
            Assert.AreEqual(ResultImporter.NotAttributable, series.Reason);
            Assert.IsEmpty(series.Periods);
        }
    }

    [TestCase("\"StudioRunId\":", "\"studioRunId\":\"other\",\"StudioRunId\":")]
    [TestCase("\"SchemaVersion\":1", "\"schemaVersion\":1,\"SchemaVersion\":1")]
    [TestCase("\"Return\":0.1", "\"return\":0.1,\"Return\":0.1")]
    [TestCase("\"WarmupSliceCount\":2", "\"warmupSliceCount\":2,\"WarmupSliceCount\":2")]
    [TestCase("\"SchemaVersion\":1", "\"SchemaVersion\":2"), TestCase("fraction", "percent")]
    [TestCase("\"ScoreCard\"", "\"Studio-derived\""), TestCase("missing-current-close", "")]
    [TestCase("\"IsPartial\":false,", ""), TestCase("20:00:00Z", "20:00:00"), TestCase("}", "")]
    public void MalformedPeriodsAreIsolated(string original, string replacement)
    {
        using var run = new PeriodRun();
        File.WriteAllText(run.FileName, PeriodJson(ResultsTestSupport.Populated).Replace(original, replacement));
        var doc = run.Import();
        Assert.AreEqual("available", doc.ScoreCard.Availability);
        Assert.AreEqual("unavailable", doc.MonthlyReturns.Availability);
        StringAssert.Contains("period-returns.json", doc.AnnualReturns.Reason);
    }

    [TestCase("period-returns.json", false)]
    [TestCase("manifest.json", false)]
    [TestCase("manifest.json", true)]
    public void MalformedPeriodInputNamesOnlyTheBrokenFile(string file, bool duplicate)
    {
        using var run = new PeriodRun();
        File.WriteAllText(run.FileName, PeriodJson(ResultsTestSupport.Populated));
        var path = file == "manifest.json" ? run.Manifest : run.FileName;
        var truncated = File.ReadAllText(path)[..^1];
        File.WriteAllText(path, duplicate ? truncated + ",\"Strategy\":\"other\"}" : truncated);

        var series = run.Import().MonthlyReturns;
        Assert.AreEqual("unavailable", series.Availability);
        Assert.AreEqual($"malformed artifact: {file}", series.Reason);
    }

    [TestCase("period-returns.json", '[', ']')]
    [TestCase("manifest.json", '{', '}')]
    public void PeriodInputOverDepthLimitNamesTheDeepFile(string file, char open, char close)
    {
        using var run = new PeriodRun();
        File.WriteAllText(run.FileName, PeriodJson(ResultsTestSupport.Populated));
        var prefix = open == '[' ? "[" : "{\"a\":";
        File.WriteAllText(file == "manifest.json" ? run.Manifest : run.FileName,
            string.Concat(Enumerable.Repeat(prefix, 65)) + "0" + new string(close, 65));

        var series = run.Import().MonthlyReturns;
        Assert.AreEqual("unavailable", series.Availability);
        StringAssert.Contains($"{file} exceeds the JSON depth limit of 64", series.Reason);
    }

    [TestCase("MaxArtifactBytes", "800", "800 byte limit"), TestCase("MaxRows", "2", "2 row limit")]
    public void PeriodArtifactLimitsCoverBothSeries(string option, string limit, string expected)
    {
        using var run = new PeriodRun(option, limit);
        File.WriteAllText(run.FileName, PeriodJson(ResultsTestSupport.Populated));
        var series = run.Import().MonthlyReturns;
        Assert.IsEmpty(series.Values);
        StringAssert.Contains(expected, series.Reason);
    }

    [Test]
    public void NoNumericPeriodsKeepRowsAndRecoverAfterTransientReadFailure()
    {
        using var run = new PeriodRun();
        var json = JsonNode.Parse(PeriodJson(ResultsTestSupport.Populated, false));
        json["StartingEquity"] = 0;
        foreach (var group in new[] { json["Monthly"], json["Annual"] })
        {
            group["Availability"] = "unavailable";
            group["Reason"] = "no-numeric-period-returns";
            var row = group["Rows"][0];
            row["PreviousCloseEquity"] = 0;
            row["Return"] = null;
            row["Reason"] = "non-positive-previous-equity";
        }
        File.WriteAllText(run.FileName, json.ToJsonString());
        ResultsTestSupport.SetImporterSeam(run.Importer, "ReadStreamTransform", (Func<Stream, Stream>)(s =>
            ((FileStream)s).Name == run.FileName ? throw new IOException() : s));
        Assert.AreEqual(ResultImporter.ScoreCardReadFailedReason, run.Import().MonthlyReturns.Reason);
        ResultsTestSupport.SetImporterSeam(run.Importer, "ReadStreamTransform", null);
        var series = run.Import().MonthlyReturns;
        Assert.AreEqual(("unavailable", "fraction", 0), (series.Availability, series.Unit, series.Values.Count));
        Assert.AreEqual("non-positive-previous-equity", series.Periods.Single().Reason);
    }

    [Test]
    public void UnreadablePeriodsBypassCacheAndAliasedStorageIsNeverOpened()
    {
        using var run = new PeriodRun();
        File.WriteAllText(run.FileName, PeriodJson(ResultsTestSupport.Populated));
        Assert.AreEqual("partial", run.Import().MonthlyReturns.Availability);
        File.SetUnixFileMode(run.FileName, UnixFileMode.None);
        Assert.AreEqual(ResultImporter.ScoreCardReadFailedReason, run.Import().MonthlyReturns.Reason);
        File.SetUnixFileMode(run.FileName, UnixFileMode.UserRead);
        Assert.AreEqual("partial", run.Import().MonthlyReturns.Availability);
        var storage = Path.Combine(run.Folder, "storage");
        Directory.Move(storage, storage + "-other");
        Directory.CreateSymbolicLink(storage, storage + "-other");
        ResultsTestSupport.SetImporterSeam(run.Importer, "ReadStreamTransform", (Func<Stream, Stream>)(s =>
            ((FileStream)s).Name.Contains("/storage/") ? throw new InvalidOperationException() : s));
        Assert.AreEqual(ResultImporter.NotAttributable, run.Import().AnnualReturns.Reason);
    }

    [Test]
    public void MissingTradeExcursionsAreNotRecordedAndNeverZero()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var document = importer.Import(ResultsTestSupport.Populated);

            // The captured P4 artifact predates T9: every row must still load.
            Assert.AreEqual("available", document.ScoreCard.ClosedTrades.Availability);
            var trade = document.ScoreCard.ClosedTrades.Value[0];
            Assert.AreEqual(-2.08646266m, trade.NetProfit, "existing fields are unchanged");
            Assert.AreEqual("Long", trade.Direction.Value);
            foreach (var excursion in new[] { trade.Mae, trade.Mfe, trade.MaePercent, trade.MfePercent })
            {
                Assert.IsNull(excursion.Value, "an absent excursion is not a zero");
                Assert.AreEqual(ResultImporter.NotRecorded, excursion.Reason);
            }
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void RecordedTradeExcursionsAreImportedVerbatim()
    {
        var scratch = ResultsTestSupport.NewScratch("excursions", ResultsTestSupport.Populated);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var recorded = importer.Import("excursions").ScoreCard.ClosedTrades.Value[0];

            Assert.AreEqual(-1.4409m, recorded.Mae.Value);
            Assert.AreEqual(0.7240m, recorded.Mfe.Value);
            Assert.AreEqual(-0.9954m, recorded.MaePercent.Value);
            Assert.AreEqual(0.5001m, recorded.MfePercent.Value);
            foreach (var excursion in new[] { recorded.Mae, recorded.Mfe, recorded.MaePercent, recorded.MfePercent })
            {
                Assert.IsNull(excursion.Reason);
            }

            // The same tree without the fields stays distinguishable from a recorded zero.
            var legacy = importer.Import(ResultsTestSupport.Populated).ScoreCard.ClosedTrades.Value[0];
            Assert.IsNull(legacy.Mae.Value);
            Assert.AreEqual(ResultImporter.NotRecorded, legacy.Mae.Reason);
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
            var error = Assert.Throws<ResultImportException>(() => importer.Import(ResultsTestSupport.Malformed));
            StringAssert.Contains("Malformed JSON", error.Message);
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
        // The contract now types margin as SourceValue<decimal?>; read the sample as JSON because
        // this fixture predates the nullable contract and still writes a literal null.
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
            var exception = Assert.Throws<ResultLimitException>(() => importer.Import("probe"));
            StringAssert.Contains("1048576 byte limit", exception.Message);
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
            var exception = Assert.Throws<ResultLimitException>(() => importer.Import("deep"));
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
    [TestCase("closed-trades.json", "excursion", "malformed artifact: closed-trades.json row 0 field Mae")]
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
                case "excursion":
                    // Present but unparsable excursions are malformed, not absent.
                    var excursionTrades = JsonNode.Parse(File.ReadAllText(path));
                    excursionTrades[0]["Mae"] = "not-a-number";
                    File.WriteAllText(path, excursionTrades.ToJsonString());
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

    // ---- A2 fix round 3 regressions (each must fail on 11c9c58cc) ----

    [Test]
    public void AnotherRunsStorageIsNotAttributedToThisRun()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var run = Path.Combine(scratch.Results, ResultsTestSupport.Populated);
            var otherRun = Path.Combine(scratch.Results, "other-run");
            Directory.CreateDirectory(otherRun);
            var realStorage = Path.Combine(run, "storage");
            var movedStorage = Path.Combine(otherRun, "storage");
            Directory.Move(realStorage, movedStorage);
            Directory.CreateSymbolicLink(realStorage, movedStorage);

            var summary = Path.Combine(run, "summary.json");
            var node = JsonNode.Parse(File.ReadAllText(summary));
            node["Statistics"]["WL_ProbeKey"] = "keep-me";
            File.WriteAllText(summary, node.ToJsonString());

            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var document = importer.Import(ResultsTestSupport.Populated);
            Assert.AreEqual("unavailable", document.ScoreCard.Availability);
            Assert.AreEqual(ResultImporter.NotAttributable, document.ScoreCard.Reason);
            Assert.IsNull(document.ScoreCard.StartingEquity);
            Assert.IsNull(document.ScoreCard.EndingEquity);
            Assert.IsNull(document.ScoreCard.NetProfit);
            Assert.IsNull(document.ScoreCard.TradeCount);
            Assert.IsNull(document.ScoreCard.NsfCount);
            Assert.IsNull(document.ScoreCard.EquityAndDrawdownCurve.Value);
            Assert.AreEqual("-2.086462660", document.WLStatistics.Values["WL_NetProfit"]);
            Assert.AreEqual("keep-me", document.AdditionalStatistics["WL_ProbeKey"],
                "summary statistics must survive an unavailable ScoreCard");
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void RequiredArtifactNumberWithThousandsSeparatorRejectsSection()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var path = Path.Combine(scratch.Results, ResultsTestSupport.Populated,
                "storage", "wl-scorecard", "nsf-positions.json");
            var row = JsonNode.Parse(
                "{\"Symbol\":\"SPY\",\"SignalTimeUtc\":\"2024-01-01T00:00:00Z\"," +
                "\"Reason\":\"probe\",\"Quantity\":\"1,2\"}");
            File.WriteAllText(path, new JsonArray(row).ToJsonString());

            var document = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths))
                .Import(ResultsTestSupport.Populated);
            Assert.AreEqual("unavailable", document.ScoreCard.NsfPositions.Availability);
            Assert.AreEqual("malformed artifact: nsf-positions.json row 0 field Quantity",
                document.ScoreCard.NsfPositions.Reason);
            Assert.IsNull(document.ScoreCard.NsfPositions.Value);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void PresentInvalidOptionalArtifactNumberRejectsSection()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var path = Path.Combine(scratch.Results, ResultsTestSupport.Populated,
                "storage", "wl-scorecard", "equity-drawdown.json");
            var rows = JsonNode.Parse(File.ReadAllText(path));
            rows[0]["DrawdownPercent"] = "not-a-number";
            File.WriteAllText(path, rows.ToJsonString());

            var document = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths))
                .Import(ResultsTestSupport.Populated);
            Assert.AreEqual("unavailable", document.ScoreCard.EquityAndDrawdownCurve.Availability);
            Assert.AreEqual("malformed artifact: equity-drawdown.json row 0 field DrawdownPercent",
                document.ScoreCard.EquityAndDrawdownCurve.Reason);
            Assert.IsNull(document.ScoreCard.EquityAndDrawdownCurve.Value);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void ValidArtifactRowFollowedByBadRowRejectsWholeSection()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var path = Path.Combine(scratch.Results, ResultsTestSupport.Populated,
                "storage", "wl-scorecard", "equity-drawdown.json");
            var node = JsonNode.Parse(File.ReadAllText(path));
            var good = node[0].DeepClone();
            var bad = node[0].DeepClone();
            bad["Drawdown"] = "1,2";
            var rows = new JsonArray(good, bad);
            File.WriteAllText(path, rows.ToJsonString());

            var document = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths))
                .Import(ResultsTestSupport.Populated);
            Assert.AreEqual("unavailable", document.ScoreCard.EquityAndDrawdownCurve.Availability);
            Assert.AreEqual("malformed artifact: equity-drawdown.json row 1 field Drawdown",
                document.ScoreCard.EquityAndDrawdownCurve.Reason);
            Assert.IsNull(document.ScoreCard.EquityAndDrawdownCurve.Value,
                "one bad row must not publish an abbreviated curve");
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void ResultsRootThroughDirectoryAliasImportsAndStillRejectsOutside()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var aliasParent = Path.Combine(scratch.Parent, "alias-parent");
            Directory.CreateDirectory(aliasParent);
            var alias = Path.Combine(aliasParent, "results-alias");
            Directory.CreateSymbolicLink(alias, scratch.Results);
            var aliased = new StudioRootPaths(scratch.Lean, scratch.Strategy, scratch.Data, alias);
            var resolver = new RootedPathResolver(aliased);
            var importer = new ResultImporter(aliased, resolver);

            var document = importer.Import(ResultsTestSupport.Populated);
            Assert.AreEqual("available", document.ScoreCard.Availability);
            Assert.AreEqual(1, importer.List().Count);

            var outside = Path.Combine(scratch.Parent, "outside-result.json");
            File.Copy(Path.Combine(scratch.Results, ResultsTestSupport.Populated, "result.json"), outside);
            File.Delete(Path.Combine(scratch.Results, ResultsTestSupport.Populated, "result.json"));
            File.CreateSymbolicLink(
                Path.Combine(scratch.Results, ResultsTestSupport.Populated, "result.json"), outside);
            Assert.Throws<UnauthorizedAccessException>(() => importer.Import(ResultsTestSupport.Populated));
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void ResultJsonCannotGrowPastTheByteBudgetDuringRead()
    {
        var scratch = ResultsTestSupport.NewScratch();
        try
        {
            var run = Path.Combine(scratch.Results, "growing");
            Directory.CreateDirectory(run);
            File.WriteAllText(Path.Combine(run, "result.json"),
                new string(' ', 400) + "{\"state\":{\"Status\":\"Completed\"}}");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string> { ["Studio:Results:MaxResultJsonBytes"] = "128" }).Build();
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths), configuration);
            ResultsTestSupport.SetImporterSeam(importer, "ReadStreamTransform",
                (Func<Stream, Stream>)(stream => new ResultsTestSupport.ShortLengthStream(stream, 8)));

            var exception = Assert.Throws<ResultLimitException>(() => importer.Import("growing"));
            StringAssert.Contains("128 byte limit", exception.Message);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void OnlyCandidateOverProbeCapReportsTheLimitNotNoResult()
    {
        var scratch = ResultsTestSupport.NewScratch();
        try
        {
            var run = Path.Combine(scratch.Results, "probe-valid");
            Directory.CreateDirectory(run);
            File.WriteAllText(Path.Combine(run, "candidate.json"),
                "{\"State\":{}}" + new string(' ', (1024 * 1024) + 1));
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var exception = Assert.Throws<ResultLimitException>(() => importer.Import("probe-valid"));
            StringAssert.Contains("1048576 byte limit", exception.Message);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void OpenedHandleContainmentIsVerifiedIndependentlyOfTheRequestedName()
    {
        var scratch = ResultsTestSupport.NewScratch();
        try
        {
            var inside = Path.Combine(scratch.Results, "inside.json");
            var outside = Path.Combine(scratch.Parent, "outside.json");
            File.WriteAllText(inside, "{}");
            File.WriteAllText(outside, "{}");
            using var outsideStream = new FileStream(outside, FileMode.Open, FileAccess.Read);
            var access = typeof(ResultImporter).Assembly.GetType(
                "QuantConnect.WLStyle.Studio.ResultImport.ResultFileAccess");
            var invocation = Assert.Throws<TargetInvocationException>(() =>
                ResultsTestSupport.CallInternalStatic(
                    access, "VerifyOpenedHandle",
                    new[] { typeof(FileStream), typeof(string), typeof(string) },
                    outsideStream, inside, scratch.Results));
            Assert.IsInstanceOf<UnauthorizedAccessException>(invocation.InnerException);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void MixedCaseStateAndStatusNormalizeWhileRawValueSurvives()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var path = Path.Combine(scratch.Results, ResultsTestSupport.Populated, "summary.json");
            var node = JsonNode.Parse(File.ReadAllText(path)).AsObject();
            var state = ((JsonObject)node["State"].DeepClone());
            state["Status"] = "cOmPlEtEd";
            var renamedState = new JsonObject();
            foreach (var property in state)
            {
                renamedState[property.Key == "Status" ? "status" : property.Key] = property.Value?.DeepClone();
            }
            var renamed = new JsonObject();
            foreach (var property in node)
            {
                renamed[property.Key == "State" ? "STATE" : property.Key] = property.Value?.DeepClone();
            }
            renamed["STATE"] = renamedState;
            File.WriteAllText(path, renamed.ToJsonString());

            var document = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths))
                .Import(ResultsTestSupport.Populated);
            Assert.AreEqual("Completed", document.Run.Status);
            Assert.AreEqual("cOmPlEtEd", document.AdditionalStatistics["state.status (raw)"]);
            Assert.IsNull(document.Strategy.SourceRevision.Value);
            Assert.AreEqual(ResultImporter.NotRecorded, document.Strategy.SourceRevision.Reason);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void EncodedAndDotIdsAreRejectedByA1ResolverItself()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var resolver = new RootedPathResolver(scratch.Paths);
            foreach (var decoded in new[] { "../outside", "/etc/passwd", "..\\outside", "." })
            {
                Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("Results", decoded), decoded);
            }
            var importer = new ResultImporter(scratch.Paths, resolver);
            Assert.AreEqual(new[] { ResultsTestSupport.Populated },
                importer.List().Select(entry => entry.Id).ToArray(),
                "list must enumerate the canonical root without resolving '.'");
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void InRootRunAliasIsSkippedByListAndRejectedByDirectLookup()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            Directory.CreateSymbolicLink(
                Path.Combine(scratch.Results, "alias"),
                Path.Combine(scratch.Results, ResultsTestSupport.Populated));
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            Assert.AreEqual(new[] { ResultsTestSupport.Populated },
                importer.List().Select(entry => entry.Id).ToArray());
            Assert.Throws<UnauthorizedAccessException>(() => importer.Import("alias"));
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void SymlinkedScoreCardArtifactLeavesItsSectionUnavailable()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var run = Path.Combine(scratch.Results, ResultsTestSupport.Populated);
            var other = Path.Combine(scratch.Results, "other");
            Directory.CreateDirectory(other);
            var fileName = "equity-drawdown.json";
            var borrowed = Path.Combine(other, "borrowed.json");
            var target = Path.Combine(run, "storage", "wl-scorecard", fileName);
            File.Copy(target, borrowed);
            File.Delete(target);
            File.CreateSymbolicLink(target, borrowed);

            var document = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths))
                .Import(ResultsTestSupport.Populated);
            Assert.AreEqual("unavailable", document.ScoreCard.EquityAndDrawdownCurve.Availability);
            Assert.IsNull(document.ScoreCard.EquityAndDrawdownCurve.Value);
            Assert.AreEqual("available", document.ScoreCard.ClosedTrades.Availability,
                "only the aliased section is rejected; the run's own artifacts remain usable");
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void ClosedTradeSerializesItsOrderSourcesAsTheApiServesThem()
    {
        // The sources are ordinary members, so the API's web serializer must still emit them next to the
        // positional fields and read them back.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var row = new Contract.ClosedTrade(
            "SPY", DateTime.UnixEpoch, DateTime.UnixEpoch, 2m, 100m, 104m, 0.5m, 200m, 7.5m, 3, 3.75m,
            new Contract.SourceValue<string>("Long", null),
            new Contract.SourceValue<decimal?>(-4m, null),
            new Contract.SourceValue<decimal?>(8m, null),
            new Contract.SourceValue<decimal?>(-2m, null),
            new Contract.SourceValue<decimal?>(4m, null))
        {
            EntrySource = new Contract.OrderSource("SmaCrossWLStyle.cs", 42),
            ExitSource = new Contract.OrderSource("SmaCrossWLStyle.cs", 57)
        };

        var json = JsonSerializer.Serialize(row, options);
        StringAssert.Contains("\"entrySource\":{\"file\":\"SmaCrossWLStyle.cs\",\"line\":42}", json);
        StringAssert.Contains("\"exitSource\":{\"file\":\"SmaCrossWLStyle.cs\",\"line\":57}", json);

        var roundTripped = JsonSerializer.Deserialize<Contract.ClosedTrade>(json, options);
        Assert.AreEqual(row, roundTripped);
        Assert.AreEqual(42, roundTripped.EntrySource.Line);
        Assert.AreEqual(57, roundTripped.ExitSource.Line);
    }

    [Test]
    public void CapturedChartsAreReportedAsAvailableByTheResultDocument()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.ChartComplete);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var document = importer.Import(ResultsTestSupport.ChartComplete);
            var reference = document.Artifacts.Single(artifact => artifact.Kind == "price-bars");
            // The same run's charts are served by the chart list route, so the document must not report
            // the captured artifacts as absent.
            var list = new StudioChartReader(scratch.Paths, importer, new ResultImportOptions())
                .List(ResultsTestSupport.ChartComplete);

            Assert.AreEqual("available", list.Availability);
            Assert.AreEqual(1, list.Symbols.Count);
            Assert.AreEqual("available", reference.Availability);
            Assert.AreEqual("charts", reference.Path, "the document points at the route that serves them");
            Assert.AreEqual("chart-list-route", reference.PathKind);
            Assert.IsNull(reference.Reason);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void LegacyResultWithoutCapturedChartsKeepsTheChartReferenceUnavailable()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.ChartMissing);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var document = importer.Import(ResultsTestSupport.ChartMissing);
            var reference = document.Artifacts.Single(artifact => artifact.Kind == "price-bars");
            var list = new StudioChartReader(scratch.Paths, importer, new ResultImportOptions())
                .List(ResultsTestSupport.ChartMissing);

            Assert.AreEqual("unavailable", list.Availability, "this run captured nothing to list");
            Assert.AreEqual("unavailable", reference.Availability);
            Assert.AreEqual("charts", reference.Path);
            StringAssert.Contains("no per-symbol chart artifact was captured", reference.Reason);
            Assert.IsFalse(reference.Reason.Contains("not emitted"),
                "the reference states what this run has, not that charts are never emitted");
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void ChartArtifactsAppearingLaterInvalidateTheCachedDocument()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.ChartMissing);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var before = importer.Import(ResultsTestSupport.ChartMissing)
                .Artifacts.Single(artifact => artifact.Kind == "price-bars");
            Assert.AreEqual("unavailable", before.Availability);

            var charts = Path.Combine(
                scratch.Results, ResultsTestSupport.ChartMissing, "storage", "wl-studio-chart");
            Directory.CreateDirectory(charts);
            File.Copy(
                Path.Combine(ResultsTestSupport.FixturesDirectory, "charts", "complete", "SPY_R735QTJ8XC9X.json"),
                Path.Combine(charts, "SPY_R735QTJ8XC9X.json"));

            var after = importer.Import(ResultsTestSupport.ChartMissing)
                .Artifacts.Single(artifact => artifact.Kind == "price-bars");
            Assert.AreEqual("available", after.Availability,
                "the chart folder a result reads is part of the import cache key");
            Assert.IsNull(after.Reason);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void ChartFolderHoldingOnlyFilesTheListRouteDropsHasNoSymbols()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.ChartMissing);
        try
        {
            var charts = Path.Combine(
                scratch.Results, ResultsTestSupport.ChartMissing, "storage", "wl-studio-chart");
            Directory.CreateDirectory(charts);
            File.WriteAllText(Path.Combine(charts, "budget-exhausted.json"), """{"status":"budget-exhausted"}""");
            File.WriteAllText(Path.Combine(charts, "not a symbol.json"), "{}");

            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var document = importer.Import(ResultsTestSupport.ChartMissing);
            var reference = document.Artifacts.Single(artifact => artifact.Kind == "price-bars");
            var list = new StudioChartReader(scratch.Paths, importer, new ResultImportOptions())
                .List(ResultsTestSupport.ChartMissing);

            Assert.AreEqual("unavailable", reference.Availability,
                "the budget marker and an unusable stem are not symbols the list route would show");
            StringAssert.Contains("no per-symbol chart artifact was captured", reference.Reason);
            Assert.AreEqual(reference.Availability, list.Availability,
                "the chart route and the result document must agree about the same folder");
            Assert.AreEqual(0, list.Symbols.Count);
            Assert.AreEqual(reference.Reason, list.Reason,
                "an empty list says the run captured nothing, not that a list is available");
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void ChartFolderReplacedByASymlinkIsNotReadThrough()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.ChartComplete);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var before = importer.Import(ResultsTestSupport.ChartComplete)
                .Artifacts.Single(artifact => artifact.Kind == "price-bars");
            Assert.AreEqual("available", before.Availability);

            var run = Path.Combine(scratch.Results, ResultsTestSupport.ChartComplete);
            var charts = Path.Combine(run, "storage", "wl-studio-chart");
            var elsewhere = Path.Combine(scratch.Parent, "chart-store");
            // The move keeps every name, length and UTC write time: only the link bit changes.
            Directory.Move(charts, elsewhere);
            Directory.CreateSymbolicLink(charts, elsewhere);

            var after = importer.Import(ResultsTestSupport.ChartComplete)
                .Artifacts.Single(artifact => artifact.Kind == "price-bars");
            Assert.AreEqual("unavailable", after.Availability,
                "a chart folder replaced by a symlink is not a chart the run still has");
            StringAssert.Contains("no per-symbol chart artifact was captured", after.Reason);
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [TestCase("io")]
    [TestCase("denied")]
    public void ChartListingFailureMarksOnlyThatArtifactUnavailable(string failure)
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.ChartComplete);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            Exception thrown = failure == "io"
                ? new IOException("must-not-leak")
                : new UnauthorizedAccessException("must-not-leak");
            ResultsTestSupport.SetImporterSeam(importer, "ChartListingHook", (Action)(() => throw thrown));

            var document = importer.Import(ResultsTestSupport.ChartComplete);
            Assert.AreEqual(ResultsTestSupport.ChartComplete, document.Run.Id, "the result still imports");
            var reference = document.Artifacts.Single(artifact => artifact.Kind == "price-bars");
            Assert.AreEqual("unavailable", reference.Availability);
            StringAssert.Contains("could not be listed", reference.Reason);
            StringAssert.DoesNotContain("must-not-leak", reference.Reason,
                "the reason must not echo the framework's message");
            Assert.AreEqual("available", document.ScoreCard.ClosedTrades.Availability,
                "only the chart reference is affected");
            Assert.AreEqual("available", document.LeanStatistics.Availability);

            // A listing failure depends on the moment, not on the file stats: the next import must
            // list the folder again rather than serve the failed document from the cache.
            ResultsTestSupport.SetImporterSeam(importer, "ChartListingHook", null);
            var after = importer.Import(ResultsTestSupport.ChartComplete)
                .Artifacts.Single(artifact => artifact.Kind == "price-bars");
            Assert.AreEqual("available", after.Availability,
                "a failed listing must not be pinned by the import cache");
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void ATransientlyUnreadableArtifactIsNotCached()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        var artifact = Path.Combine(
            scratch.Results, ResultsTestSupport.Populated, "storage", "wl-scorecard", "closed-trades.json");
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            File.SetUnixFileMode(artifact, UnixFileMode.None);
            try
            {
                var document = importer.Import(ResultsTestSupport.Populated);
                Assert.AreEqual("unavailable", document.ScoreCard.ClosedTrades.Availability);
                Assert.AreEqual(ResultImporter.ScoreCardReadFailedReason, document.ScoreCard.ClosedTrades.Reason,
                    "an unreadable artifact is a read failure, not corrupt JSON or a foreign object store");
                Assert.AreEqual("available", document.ScoreCard.EquityAndDrawdownCurve.Availability,
                    "the unreadable artifact is isolated to its own section");
            }
            finally
            {
                File.SetUnixFileMode(artifact, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            var after = importer.Import(ResultsTestSupport.Populated);
            Assert.AreEqual("available", after.ScoreCard.ClosedTrades.Availability,
                "an I/O failure must not be pinned by the import cache");
        }
        finally
        {
            try
            {
                File.SetUnixFileMode(artifact, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (IOException)
            {
            }
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public void ClosedTradeKeepsThePositionalShapeCallersDeconstructed()
    {
        // A consumer written before order sources existed destructures the sixteen positional values in
        // order. The two sources are set afterwards, so that code keeps compiling against the same
        // arity and the same field order.
        var row = new Contract.ClosedTrade(
            "SPY", DateTime.UnixEpoch, DateTime.UnixEpoch, 2m, 100m, 104m, 0.5m, 200m, 7.5m, 3, 3.75m,
            new Contract.SourceValue<string>("Long", null),
            new Contract.SourceValue<decimal?>(-4m, null),
            new Contract.SourceValue<decimal?>(8m, null),
            new Contract.SourceValue<decimal?>(-2m, null),
            new Contract.SourceValue<decimal?>(4m, null))
        {
            EntrySource = new Contract.OrderSource("SmaCrossWLStyle.cs", 42),
            ExitSource = new Contract.OrderSource("SmaCrossWLStyle.cs", 57)
        };

        var (symbol, entryTimeUtc, exitTimeUtc, quantity, entryPrice, exitPrice, fees, entryBasis,
            netProfit, barsHeld, returnPercent, direction, mae, mfe, maePercent, mfePercent) = row;

        Assert.AreEqual("SPY", symbol);
        Assert.AreEqual(DateTime.UnixEpoch, entryTimeUtc);
        Assert.AreEqual(DateTime.UnixEpoch, exitTimeUtc);
        Assert.AreEqual(2m, quantity);
        Assert.AreEqual(100m, entryPrice);
        Assert.AreEqual(104m, exitPrice);
        Assert.AreEqual(0.5m, fees);
        Assert.AreEqual(200m, entryBasis);
        Assert.AreEqual(7.5m, netProfit);
        Assert.AreEqual(3, barsHeld);
        Assert.AreEqual(3.75m, returnPercent);
        Assert.AreEqual("Long", direction.Value);
        Assert.AreEqual(-4m, mae.Value);
        Assert.AreEqual(8m, mfe.Value);
        Assert.AreEqual(-2m, maePercent.Value);
        Assert.AreEqual(4m, mfePercent.Value);
        Assert.AreEqual(42, row.EntrySource.Line, "the sources ride along without widening the deconstruction");
        Assert.AreEqual(57, row.ExitSource.Line);
    }

    [Test]
    public void RecordedOrderSourcesAreImportedWithBothSpellings()
    {
        var run = EditedRun.With(row =>
        {
            row["EntrySource"] = new JsonObject { ["File"] = "SmaCrossWLStyle.cs", ["Line"] = 42 };
            row["ExitSource"] = new JsonObject { ["file"] = "DualMomentumRotationWLStyle.cs", ["line"] = 7 };
        });
        try
        {
            var trade = run.Import().ScoreCard.ClosedTrades.Value[0];
            Assert.AreEqual("SmaCrossWLStyle.cs", trade.EntrySource.File);
            Assert.AreEqual(42, trade.EntrySource.Line);
            Assert.AreEqual("DualMomentumRotationWLStyle.cs", trade.ExitSource.File,
                "the camelCase spelling the API serializes is read too");
            Assert.AreEqual(7, trade.ExitSource.Line);
        }
        finally
        {
            run.Dispose();
        }
    }

    [Test]
    public void AbsentAndNullOrderSourcesAreBothMissingRatherThanMalformed()
    {
        var absent = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var trade = new ResultImporter(absent.Paths, new RootedPathResolver(absent.Paths))
                .Import(ResultsTestSupport.Populated).ScoreCard.ClosedTrades.Value[0];
            Assert.IsNull(trade.EntrySource, "an artifact written before this ticket has no source");
            Assert.IsNull(trade.ExitSource);
        }
        finally
        {
            Directory.Delete(absent.Parent, recursive: true);
        }

        var nulled = EditedRun.With(row =>
        {
            row["EntrySource"] = null;
            row["ExitSource"] = null;
        });
        try
        {
            var trade = nulled.Import().ScoreCard.ClosedTrades.Value[0];
            Assert.IsNull(trade.EntrySource, "a null source is an unknown source, not a rejection");
            Assert.IsNull(trade.ExitSource);
        }
        finally
        {
            nulled.Dispose();
        }
    }

    /// <summary>
    /// Every hostile value a producer could publish: a path, a traversal, a separator lookalike, an
    /// oversized or non-positive line, a control character, and the wrong JSON type. Each one must
    /// reject the closed-trade section instead of being displayed, and the reported reason must name
    /// the field rather than echo the value.
    /// </summary>
    [TestCase("/etc/passwd", 1, TestName = "OrderSourceRejects(AbsolutePath)")]
    [TestCase("..\\SmaCrossWLStyle.cs", 1, TestName = "OrderSourceRejects(BackslashPath)")]
    [TestCase(".", 1, TestName = "OrderSourceRejects(Dot)")]
    [TestCase("..", 1, TestName = "OrderSourceRejects(DotDot)")]
    [TestCase(" SmaCrossWLStyle.cs", 1, TestName = "OrderSourceRejects(LeadingSpace)")]
    [TestCase("SmaCrossWLStyle.cs ", 1, TestName = "OrderSourceRejects(TrailingSpace)")]
    [TestCase("Sma\u0001Cross.cs", 1, TestName = "OrderSourceRejects(ControlCharacter)")]
    [TestCase("Sma\u202eCross.cs", 1, TestName = "OrderSourceRejects(BidiOverride)")]
    [TestCase("Sma\u2215Cross.cs", 1, TestName = "OrderSourceRejects(DivisionSlash)")]
    [TestCase("Sma\uff0fCross.cs", 1, TestName = "OrderSourceRejects(FullwidthSolidus)")]
    [TestCase("SmaCrossWLStyle.cs", 0, TestName = "OrderSourceRejects(ZeroLine)")]
    [TestCase("SmaCrossWLStyle.cs", -1, TestName = "OrderSourceRejects(NegativeLine)")]
    [TestCase("SmaCrossWLStyle.cs", 2147483648, TestName = "OrderSourceRejects(LineBeyondInt32)")]
    public void OrderSourceRejectsValuesThatAreNotAPlainFileNameAndLine(string file, long line)
    {
        var run = EditedRun.With(row =>
        {
            row["EntrySource"] = new JsonObject { ["File"] = file, ["Line"] = line };
        });
        try
        {
            var document = run.Import();
            Assert.AreEqual("unavailable", document.ScoreCard.ClosedTrades.Availability, $"file '{file}' line {line}");
            StringAssert.Contains("EntrySource", document.ScoreCard.ClosedTrades.Reason);
            StringAssert.Contains("malformed artifact: closed-trades.json", document.ScoreCard.ClosedTrades.Reason);
            Assert.IsNull(document.ScoreCard.ClosedTrades.Value);
            if (file.Length > 5)
            {
                StringAssert.DoesNotContain(file, document.ScoreCard.ClosedTrades.Reason,
                    "the rejection reason must not echo the rejected value");
            }
            Assert.AreEqual("available", document.ScoreCard.EquityAndDrawdownCurve.Availability,
                "only the closed-trade section is rejected");
        }
        finally
        {
            run.Dispose();
        }
    }

    [Test]
    public void OrderSourceRejectsAWrongShapeAndAnAmbiguousSpelling()
    {
        var shapes = new (string Name, JsonNode Value)[]
        {
            ("name is a number", new JsonObject { ["File"] = 12, ["Line"] = 1 }),
            ("line is a string", new JsonObject { ["File"] = "SmaCrossWLStyle.cs", ["Line"] = "12" }),
            ("file is null", new JsonObject { ["File"] = null, ["Line"] = 1 }),
            ("line is missing", new JsonObject { ["File"] = "SmaCrossWLStyle.cs" }),
            ("source is a string", JsonValue.Create("SmaCrossWLStyle.cs:12")),
            ("source is an array", new JsonArray("SmaCrossWLStyle.cs", 12)),
            ("both spellings disagree", new JsonObject
            {
                ["File"] = "SmaCrossWLStyle.cs",
                ["file"] = "DualMomentumRotationWLStyle.cs",
                ["Line"] = 12
            })
        };

        foreach (var (name, value) in shapes)
        {
            var run = EditedRun.With(row => row["ExitSource"] = value);
            try
            {
                var document = run.Import();
                Assert.AreEqual("unavailable", document.ScoreCard.ClosedTrades.Availability, name);
                StringAssert.Contains("ExitSource", document.ScoreCard.ClosedTrades.Reason, name);
            }
            finally
            {
                run.Dispose();
            }
        }
    }

    [Test]
    public void OrderSourceRejectsAnOverlongFileName()
    {
        var run = EditedRun.With(row =>
        {
            row["EntrySource"] = new JsonObject { ["File"] = new string('a', 256) + ".cs", ["Line"] = 1 };
        });
        try
        {
            Assert.AreEqual("unavailable", run.Import().ScoreCard.ClosedTrades.Availability);
        }
        finally
        {
            run.Dispose();
        }
    }

    [Test]
    public void OrderSourceAcceptsWellFormedSupplementaryPlaneFileNames()
    {
        // A supplementary scalar is stored as a surrogate pair, and a real strategy file may carry
        // one. It is a character, so it is a plain file name and the section stays available.
        const string emoji = "Sma\uD83D\uDE00CrossWLStyle.cs";
        const string cjkExtensionB = "\uD840\uDC00MomentumWLStyle.cs";
        var run = EditedRun.With(row =>
        {
            row["EntrySource"] = new JsonObject { ["File"] = emoji, ["Line"] = 42 };
            row["ExitSource"] = new JsonObject { ["File"] = cjkExtensionB, ["Line"] = 7 };
        });
        try
        {
            var document = run.Import();
            Assert.AreEqual("available", document.ScoreCard.ClosedTrades.Availability,
                "a supplementary-plane character is not an unpaired surrogate");
            var trade = document.ScoreCard.ClosedTrades.Value[0];
            Assert.AreEqual(emoji, trade.EntrySource.File);
            Assert.AreEqual(cjkExtensionB, trade.ExitSource.File);
        }
        finally
        {
            run.Dispose();
        }
    }

    [Test]
    public void PlainFileNameJudgesScalarsRatherThanUtf16CodeUnits()
    {
        // The predicate decodes one scalar at a time: a valid pair is a character, and an unpaired
        // surrogate, a control, a format character, a private-use character and an unassigned
        // character are not names.
        object Judged(string name) => ResultsTestSupport.CallInternalStatic(
            typeof(ResultImporter), "IsPlainFileName", new[] { typeof(string) }, name);

        Assert.IsTrue((bool)Judged("Sma\uD83D\uDE00CrossWLStyle.cs"));
        Assert.IsTrue((bool)Judged("\uD840\uDC00MomentumWLStyle.cs"));
        Assert.IsTrue((bool)Judged("СмаКросс\u00a0.cs"));
        Assert.IsFalse((bool)Judged("Sma\uD800CrossWLStyle.cs"), "unpaired high surrogate");
        Assert.IsFalse((bool)Judged("Sma\uDC00CrossWLStyle.cs"), "unpaired low surrogate");
        Assert.IsFalse((bool)Judged("Sma\u202ECrossWLStyle.cs"), "format character");
        Assert.IsFalse((bool)Judged("Sma\uE000CrossWLStyle.cs"), "private-use character");
        Assert.IsFalse((bool)Judged("Sma\uDBFF\uDFFFCrossWLStyle.cs"), "unassigned U+10FFFF");
        Assert.IsFalse((bool)Judged("Sma\u0085CrossWLStyle.cs"), "control character");
        Assert.IsFalse((bool)Judged("Sma\uD83D\uDE00\u2215CrossWLStyle.cs"), "lookalike after a pair");
    }

    [Test]
    public void OrderSourceRejectsAnEscapedUnpairedSurrogate()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var path = Path.Combine(
                scratch.Results, ResultsTestSupport.Populated, "storage", "wl-scorecard", "closed-trades.json");
            var rows = JsonNode.Parse(File.ReadAllText(path)).AsArray();
            rows[0].AsObject()["EntrySource"] = new JsonObject { ["File"] = "Sma@@UNPAIRED@@Cross.cs", ["Line"] = 1 };
            // System.Text.Json writes an unpaired surrogate as U+FFFD, so the escape is put into the
            // artifact directly: this is the shape a hostile producer could publish.
            File.WriteAllText(path, rows.ToJsonString().Replace("@@UNPAIRED@@", "\\ud800", StringComparison.Ordinal));

            var document = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths))
                .Import(ResultsTestSupport.Populated);
            Assert.AreEqual("unavailable", document.ScoreCard.ClosedTrades.Availability);
            StringAssert.Contains("EntrySource", document.ScoreCard.ClosedTrades.Reason);
            StringAssert.Contains("malformed artifact: closed-trades.json", document.ScoreCard.ClosedTrades.Reason);
            Assert.IsFalse(document.ScoreCard.ClosedTrades.Reason.Contains("surrogate", StringComparison.OrdinalIgnoreCase),
                "the rejection reason must not echo the host decoder's message");
            Assert.AreEqual("available", document.ScoreCard.EquityAndDrawdownCurve.Availability,
                "only the closed-trade section is rejected");
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    /// <summary>
    /// One scratch run whose closed-trade artifact has been rewritten, so each case states only the
    /// fields it is about. The other artifacts stay exactly as the producer captured them.
    /// </summary>
    private sealed class EditedRun : IDisposable
    {
        private readonly ScratchRoots _scratch;

        private EditedRun(ScratchRoots scratch) => _scratch = scratch;

        public static EditedRun With(Action<JsonObject> edit)
        {
            var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
            var path = ArtifactPath(scratch);
            var rows = JsonNode.Parse(File.ReadAllText(path)).AsArray();
            edit(rows[0].AsObject());
            File.WriteAllText(path, rows.ToJsonString());
            return new EditedRun(scratch);
        }

        public Contract.StudioResultDocument Import() =>
            new ResultImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths))
                .Import(ResultsTestSupport.Populated);

        private static string ArtifactPath(ScratchRoots scratch) => Path.Combine(
            scratch.Results, ResultsTestSupport.Populated, "storage", "wl-scorecard", "closed-trades.json");

        public void Dispose() => Directory.Delete(_scratch.Parent, recursive: true);
    }
}
