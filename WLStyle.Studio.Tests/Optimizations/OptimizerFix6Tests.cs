using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.OptimizerImport;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

[TestFixture]
public class OptimizerFix6Tests
{
    private ScratchRoots _scratch;

    [SetUp]
    public void SetUp() => _scratch = ResultsTestSupport.NewScratch();

    [TearDown]
    public void TearDown() => Directory.Delete(_scratch.Parent, recursive: true);

    [Test]
    public void ListRejectsAggregateRowsAcrossLegalWalkForwardTables()
    {
        const string id = "fix6-row-limit";
        OptimizerFixture.StageRealWalkForward(_scratch, id);

        var entry = Importer(maxRows: 7).List().Single(row => row.Id == id);

        Assert.That(entry.Availability, Is.EqualTo("unavailable"));
        Assert.That(entry.Reason, Is.EqualTo("optimizer table exceeds the configured 7 row limit."));
    }

    [Test]
    public void WalkForwardDisplayOrderKeepsUsableRowsWindowMajorUsingServerKeys()
    {
        const string id = "fix6-window-order";
        OptimizerFixture.StageRealWalkForward(_scratch, id);
        AddFourthUsableRow(id, 0);
        AddFourthUsableRow(id, 1);

        var rows = Importer().ImportPage(id, 0, 100).Rows
            .Where(row => !row.IsFlagged)
            .OrderBy(row => row.DisplayOrder)
            .ToArray();

        Assert.That(rows.Select(row => row.WindowIndex),
            Is.EqualTo(new int?[] { 0, 0, 0, 0, 1, 1, 1, 1 }));
        Assert.That(rows.Select(row => row.Rank), Is.EqualTo(new[] { 1, 2, 3, 4, 1, 2, 3, 4 }));
        Assert.That(rows.Select(row => row.DisplayOrder), Is.EqualTo(new long[] { 0, 1, 2, 3, 5, 6, 7, 8 }));
    }

    [Test]
    public void ListUsesLaterWindowObjectiveWhenFirstWindowNameIsNull()
    {
        const string id = "fix6-later-objective";
        OptimizerFixture.StageRealWalkForward(_scratch, id);
        var first = ReadTable(id, 0);
        first["objective"] = null;
        first["objectiveUnit"] = null;
        WriteTable(id, 0, first);
        var second = ReadTable(id, 1);
        second["objective"] = "Statistics.Net Profit";
        second["objectiveUnit"] = "USD";
        WriteTable(id, 1, second);

        var entry = Importer().List().Single(row => row.Id == id);

        Assert.That(entry.ObjectiveName, Is.EqualTo("Statistics.Net Profit"));
        Assert.That(entry.ObjectiveUnit, Is.EqualTo("USD"));
        Assert.That(entry.Label, Does.Contain("Statistics.Net Profit"));
    }

    [Test]
    public void ListMakesDisagreeingWindowObjectivesVisible()
    {
        const string id = "fix6-window-metadata";
        OptimizerFixture.StageRealWalkForward(_scratch, id);
        var first = ReadTable(id, 0);
        first["objective"] = "Statistics.Sharpe Ratio";
        first["objectiveUnit"] = "Ratio";
        WriteTable(id, 0, first);
        var second = ReadTable(id, 1);
        second["objective"] = "Statistics.Net Profit";
        second["objectiveUnit"] = "USD";
        WriteTable(id, 1, second);

        var entry = Importer().List().Single(row => row.Id == id);

        Assert.That(entry.ObjectiveName, Is.EqualTo("Statistics.Sharpe Ratio"));
        Assert.That(entry.ObjectiveUnit, Is.EqualTo("Ratio"));
        Assert.That(entry.Label, Does.Contain("conflict"));
    }

    private OptimizerImporter Importer(int? maxRows = null)
    {
        var resolver = new RootedPathResolver(_scratch.Paths);
        if (maxRows is null) return new OptimizerImporter(_scratch.Paths, resolver);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Studio:Results:MaxRows"] = maxRows.Value.ToString(CultureInfo.InvariantCulture)
            })
            .Build();
        return new OptimizerImporter(_scratch.Paths, resolver, configuration);
    }

    private string TablePath(string id, int window) => Path.Combine(
        _scratch.Results, id, $"window-{window:00}", "wl-optimization-table.json");

    private JsonObject ReadTable(string id, int window) =>
        JsonNode.Parse(File.ReadAllText(TablePath(id, window)))!.AsObject();

    private void WriteTable(string id, int window, JsonObject table) =>
        File.WriteAllText(TablePath(id, window), table.ToJsonString());

    private void AddFourthUsableRow(string id, int window)
    {
        var table = ReadTable(id, window);
        var rows = table["rows"]!.AsArray();
        var fourth = rows[2]!.DeepClone().AsObject();
        fourth["rank"] = 4;
        fourth["parameters"]!["Period"] = "4";
        fourth["runId"] = $"fix6-window-{window}-rank-4";
        rows.Insert(rows.Count - 1, fourth);
        WriteTable(id, window, table);
    }
}
