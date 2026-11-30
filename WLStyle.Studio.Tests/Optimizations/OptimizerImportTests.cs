using NUnit.Framework;
using QuantConnect.WLStyle.Studio.OptimizerImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

[TestFixture]
public class OptimizerImportTests
{
    private ScratchRoots _scratch;

    [SetUp]
    public void SetUp() => _scratch = ResultsTestSupport.NewScratch();

    [TearDown]
    public void TearDown() => Directory.Delete(_scratch.Parent, recursive: true);

    private OptimizerImporter Importer() =>
        new(_scratch.Paths, new RootedPathResolver(_scratch.Paths));

    private OptimizerDocument Stage(string fixture, string id = "synthetic-run")
    {
        OptimizerFixture.Stage(_scratch, fixture, id);
        return Importer().Import(id);
    }

    private OptimizerDocument StageRealGrid(string id = "real-grid")
    {
        OptimizerFixture.StageRealGrid(_scratch, id);
        return Importer().Import(id);
    }

    private OptimizerDocument StageRealWalkForward(string id = "real-wfo")
    {
        OptimizerFixture.StageRealWalkForward(_scratch, id);
        return Importer().Import(id);
    }

    [Test]
    public void InclusiveGridAndRawParameterStringsArePreserved()
    {
        var document = StageRealGrid();
        Assert.AreEqual("Statistics.Net Profit", document.ObjectiveName);
        CollectionAssert.Contains(document.ParameterNames, "lookback");
        CollectionAssert.Contains(document.ParameterNames, "riskPct");
        CollectionAssert.Contains(document.ParameterNames, "stopPct");
        CollectionAssert.Contains(document.NumericAxes, "riskPct");
        CollectionAssert.Contains(document.NumericAxes, "stopPct");
        Assert.AreEqual(6, document.Attempts.Count);
        var completed = document.Attempts.Single(attempt => attempt.Rank == 1);
        Assert.AreEqual("20", completed.Parameters["lookback"]);
        Assert.AreEqual("0.586", completed.Metrics["Statistics.Sharpe Ratio"]);
        Assert.AreEqual(110.376m, completed.ObjectiveValue);
        Assert.AreEqual("provisional-pr-9", document.ContractStatus);
    }

    [Test]
    public void FailedAndInfeasibleRowsAreFlaggedAndNeverRankedFirst()
    {
        var attempts = StageRealGrid().Attempts;
        Assert.IsFalse(attempts[0].IsFlagged, "the first displayed row must be a successful candidate");
        var flagged = attempts.Where(row => row.IsFlagged).ToArray();
        var successful = attempts.Where(row => !row.IsFlagged).ToArray();
        Assert.AreEqual(5, flagged.Length, "the real grid has five failed children");
        Assert.IsTrue(flagged.All(row => row.DisplayOrder > successful.Max(row => row.DisplayOrder)));
        Assert.IsTrue(flagged.All(row => row.IsFailed || row.IsInfeasible));
        Assert.IsTrue(flagged.All(row => row.ObjectiveValue == null));
    }

    [Test]
    public void TiesKeepTheProducerRankAndStableDisplayOrder()
    {
        var attempts = Stage(OptimizerFixture.Synthetic).Attempts;
        var ties = attempts.Where(row => row.Rank == 1 && !row.IsFlagged).ToArray();
        Assert.AreEqual(2, ties.Length);
        Assert.IsTrue(ties.All(row => row.ObjectiveValue == 100m));
        Assert.AreEqual(2, ties.Select(row => row.DisplayOrder).Distinct().Count(),
            "ties must remain distinct rows with a stable order");
    }

    [Test]
    public void OutOfSampleRowsNeverCompeteForRank()
    {
        var attempts = StageRealWalkForward().Attempts;
        var oos = attempts.Where(row => row.IsOutOfSample).ToArray();
        Assert.IsNotEmpty(oos);
        Assert.IsTrue(oos.All(row => row.Rank == 0), "producer rank is retained verbatim");
        Assert.IsTrue(oos.All(row => row.ObjectiveValue == 0m));
        Assert.IsTrue(oos.All(row => row.DisplayOrder > attempts.Where(row => !row.IsOutOfSample).Max(row => row.DisplayOrder)));
    }

    [Test]
    public void WalkForwardKeepsBothEndsAndSeparatesOutOfSample()
    {
        var windows = StageRealWalkForward().WalkForwardWindows;
        Assert.AreEqual(2, windows.Count);
        CollectionAssert.AreEqual(new[] { 0, 1 }, windows.Select(window => window.Index));
        var first = windows[0];
        Assert.AreEqual(new DateOnly(2013, 10, 8), first.InSampleLeanEnd);
        Assert.AreEqual(new DateOnly(2013, 10, 9), first.InSampleEndExclusive);
        Assert.AreEqual(new DateOnly(2013, 10, 9), first.OutOfSampleLeanEnd);
        Assert.AreEqual(new DateOnly(2013, 10, 10), first.OutOfSampleEndExclusive);
        Assert.AreEqual("1", first.SelectedParameters["Period"]);
        Assert.AreEqual(0m, first.OutOfSampleAnnualReturn);
    }

    [Test]
    public void MissingAxisIsNotUsableAndFailedCellsStayMissing()
    {
        var document = Stage(OptimizerFixture.MissingAxis, "missing-axis-run");
        CollectionAssert.Contains(document.ParameterNames, "FastPeriod");
        CollectionAssert.DoesNotContain(document.NumericAxes, "FastPeriod");
        CollectionAssert.Contains(document.NumericAxes, "Period");
        Assert.IsNull(document.Attempts.Single(row => row.IsFailed).ObjectiveValue);
    }

    [Test]
    public void MissingArtifactReturnsNamedUnavailableSection()
    {
        Directory.CreateDirectory(Path.Combine(_scratch.Results, "empty-run"));
        var exception = Assert.Throws<OptimizerUnavailableException>(() => Importer().Import("empty-run"));
        Assert.AreEqual("optimizerTable", exception.Section);
        Assert.AreEqual(OptimizerImporter.NoArtifacts, exception.Reason);
    }

    [Test]
    public void TraversalAndSymlinkedFoldersAreRejected()
    {
        Assert.Throws<UnauthorizedAccessException>(() => Importer().Import("../outside"));
        var outside = Path.Combine(_scratch.Parent, "outside");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(_scratch.Results, "linked-run"), outside);
        Assert.Throws<UnauthorizedAccessException>(() => Importer().Import("linked-run"));
    }

    [Test]
    public void RepeatedImportsNeverModifyFixtureSources()
    {
        var fixture = Path.Combine(OptimizerFixture.FixtureDirectory, OptimizerFixture.Synthetic);
        var before = ResultsTestSupport.HashTree(fixture);
        Stage(OptimizerFixture.Synthetic);
        for (var index = 0; index < 3; index++)
        {
            Importer().Import("synthetic-run");
        }
        Assert.AreEqual(before, ResultsTestSupport.HashTree(fixture));
    }
}
