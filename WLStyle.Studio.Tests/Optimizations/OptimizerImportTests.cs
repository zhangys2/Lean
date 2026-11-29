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

    [Test]
    public void InclusiveGridAndRawParameterStringsArePreserved()
    {
        var document = Stage(OptimizerFixture.Synthetic);
        Assert.AreEqual("Statistics.Net Profit", document.ObjectiveName);
        Assert.AreEqual("USD", document.ObjectiveUnit);
        CollectionAssert.Contains(document.ParameterNames, "Period");
        CollectionAssert.Contains(document.ParameterNames, "FastPeriod");
        CollectionAssert.Contains(document.NumericAxes, "Period");
        CollectionAssert.Contains(document.NumericAxes, "FastPeriod");
        var first = document.Attempts[0];
        Assert.AreEqual("1", first.Parameters["Period"]);
        Assert.AreEqual("2", first.Parameters["FastPeriod"]);
        Assert.AreEqual("1.2", first.Metrics["SharpeRatio"]);
        Assert.AreEqual(100m, first.ObjectiveValue);
        Assert.AreEqual("provisional-pr-9", document.ContractStatus);
        StringAssert.Contains("in-sample", document.NativeSelectionWarning);
    }

    [Test]
    public void FailedAndInfeasibleRowsAreFlaggedAndNeverRankedFirst()
    {
        var attempts = Stage(OptimizerFixture.Synthetic).Attempts;
        Assert.IsFalse(attempts[0].IsFlagged, "the first displayed row must be a successful candidate");
        var flagged = attempts.Where(row => row.IsFlagged).ToArray();
        var successful = attempts.Where(row => !row.IsFlagged).ToArray();
        Assert.AreEqual(3, flagged.Length, "failed, infeasible and out-of-sample rows are all flagged");
        Assert.IsTrue(flagged.All(row => row.DisplayOrder > successful.Max(row => row.DisplayOrder)));
        var failed = flagged.Single(row => row.IsFailed);
        var infeasible = flagged.Single(row => row.IsInfeasible);
        Assert.AreEqual(3, failed.Rank);
        Assert.AreEqual(4, infeasible.Rank);
        Assert.IsNull(failed.ObjectiveValue);
        Assert.IsNull(infeasible.ObjectiveValue);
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
        var attempts = Stage(OptimizerFixture.Synthetic).Attempts;
        var oos = attempts.Single(row => row.IsOutOfSample);
        Assert.AreEqual(0, oos.Rank, "producer rank is retained verbatim");
        Assert.AreEqual(60m, oos.ObjectiveValue);
        Assert.IsTrue(oos.DisplayOrder > attempts.Where(row => !row.IsOutOfSample).Max(row => row.DisplayOrder));
    }

    [Test]
    public void WalkForwardKeepsBothEndsAndSeparatesOutOfSample()
    {
        var windows = Stage(OptimizerFixture.Synthetic).WalkForwardWindows;
        Assert.AreEqual(2, windows.Count);
        CollectionAssert.AreEqual(new[] { 0, 1 }, windows.Select(window => window.Index));
        var first = windows[0];
        Assert.AreEqual(new DateOnly(2024, 1, 31), first.InSampleLeanEnd);
        Assert.AreEqual(new DateOnly(2024, 2, 1), first.InSampleEndExclusive);
        Assert.AreEqual(new DateOnly(2024, 2, 14), first.OutOfSampleLeanEnd);
        Assert.AreEqual(new DateOnly(2024, 2, 15), first.OutOfSampleEndExclusive);
        Assert.AreEqual("1", first.SelectedParameters["Period"]);
        Assert.AreEqual(0.04m, first.OutOfSampleAnnualReturn);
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
