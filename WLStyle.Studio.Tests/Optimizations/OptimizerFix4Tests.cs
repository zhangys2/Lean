using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.OptimizerImport;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

[TestFixture]
public class OptimizerFix4Tests
{
    private ScratchRoots _scratch;

    [SetUp]
    public void SetUp() => _scratch = ResultsTestSupport.NewScratch();

    [TearDown]
    public void TearDown() => Directory.Delete(_scratch.Parent, recursive: true);

    [Test]
    public void ImportsWindowTablesInsteadOfIgnoringThemWhenRootTableExists()
    {
        const string id = "multi-window";
        var run = Path.Combine(_scratch.Results, id);
        Directory.CreateDirectory(run);
        WriteWindow(run, "window-3", 3, "table warning 3");
        WriteWindow(run, "wl-window-20", 20, "table warning 20");
        WriteWindow(run, "wl-window-100", 100, "table warning 100");
        // Window artifacts are the walk-forward source; a root table is only the non-window fallback.
        File.Copy(Path.Combine(run, "window-3", "wl-optimization-table.json"),
            Path.Combine(run, "wl-optimization-table.json"));
        File.WriteAllText(Path.Combine(run, "wl-walk-forward-summary.json"), JsonSerializer.Serialize(new[]
        {
            Summary(100), Summary(3), Summary(20)
        }));

        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths));
        var document = importer.Import(id);

        Assert.That(document.Attempts.Select(attempt => attempt.Parameters["Window"]).ToArray(),
            Is.EqualTo(new[] { "3", "20", "100" }));
        Assert.That(document.WalkForwardWindows.Select(window => window.Index).ToArray(),
            Is.EqualTo(new[] { 3, 20, 100 }));

        var windowIndex = typeof(OptimizerAttempt).GetProperty("WindowIndex");
        Assert.That(windowIndex, Is.Not.Null, "attempts must retain their source window index");
        Assert.That(document.Attempts.Select(attempt => windowIndex.GetValue(attempt)).ToArray(),
            Is.EqualTo(new object[] { 3, 20, 100 }));

        var warning = typeof(WalkForwardWindow).GetProperty("NativeSelectionWarning");
        Assert.That(warning, Is.Not.Null, "each summary window must retain its native-selection warning");
        Assert.That(document.WalkForwardWindows.Select(window => warning.GetValue(window)).ToArray(),
            Is.EqualTo(new object[] { "summary warning 3", "summary warning 20", "summary warning 100" }));

        var page = importer.ImportPage(id, 0, 10);
        Assert.That(page.Total, Is.EqualTo(3));
        Assert.That(page.Rows.Select(attempt => attempt.Parameters["Window"]).ToArray(),
            Is.EqualTo(new[] { "3", "20", "100" }));
        Assert.That(importer.ImportMetadata(id).CandidateCount, Is.EqualTo(3));
    }

    [Test]
    public void Fix5RealWalkForwardAttemptsRetainWindowAndRunId()
    {
        const string id = "fix5-real-walk-forward";
        OptimizerFixture.StageRealWalkForward(_scratch, id);
        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths));

        var winners = importer.ImportPage(id, 0, 100).Rows
            .Where(attempt => attempt.Rank == 1)
            .OrderBy(attempt => attempt.WindowIndex)
            .ToArray();

        Assert.That(winners.Length, Is.EqualTo(2));
        Assert.That(winners.Select(attempt => attempt.WindowIndex), Is.EqualTo(new int?[] { 0, 1 }));
        Assert.That(winners.Select(attempt => attempt.ParametersText), Is.EqualTo(new[] { "Period=1", "Period=1" }));
        Assert.That(winners.Select(attempt => attempt.ObjectiveValue), Is.EqualTo(new decimal?[] { 0m, 0m }));
        var runId = typeof(OptimizerAttempt).GetProperty("RunId");
        Assert.That(runId, Is.Not.Null, "attempts must retain the producer child run id");
        Assert.That(winners.Select(attempt => runId.GetValue(attempt)),
            Is.EqualTo(new object[] { "ba7f3c9d-9db1-4a3a-95e6-3d800d2633c4", "999c80fa-9fda-4007-a002-9c801b625262" }));
    }

    [Test]
    public void Fix5AttemptSerializesCanonicalObjectiveSortValue()
    {
        const string id = "fix5-objective-sort-value";
        OptimizerFixture.Stage(_scratch, OptimizerFixture.Synthetic, id);
        var tablePath = Path.Combine(_scratch.Results, id, "wl-window-00", "wl-optimization-table.json");
        var table = JsonNode.Parse(File.ReadAllText(tablePath));
        var objective = decimal.Parse("9007199254740993.123456789123456789", CultureInfo.InvariantCulture);
        table["rows"][0]["objective"] = JsonValue.Create(objective);
        File.WriteAllText(tablePath, table.ToJsonString());
        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths));

        var attempt = importer.ImportPage(id, 0, 1).Rows.Single();
        var sortValue = typeof(OptimizerAttempt).GetProperty("ObjectiveSortValue");

        Assert.That(sortValue, Is.Not.Null, "the exact decimal sort value must survive JSON serialization");
        Assert.That(sortValue.GetValue(attempt), Is.EqualTo(objective.ToString(CultureInfo.InvariantCulture)));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(
            attempt, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.That(json.RootElement.GetProperty("objectiveSortValue").GetString(),
            Is.EqualTo(objective.ToString(CultureInfo.InvariantCulture)));
    }

    [Test]
    public void MalformedWalkForwardSummaryDoesNotHideValidTable()
    {
        OptimizerFixture.Stage(_scratch, OptimizerFixture.MalformedWindow, "malformed-window-run");
        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths));

        var imported = importer.TryImport("malformed-window-run", out var document, out var reason);

        Assert.That(imported, Is.True, reason);
        Assert.That(document.Attempts.Count, Is.EqualTo(1));
        var walkForwardReason = typeof(OptimizerDocument).GetProperty("WalkForwardReason");
        Assert.That(walkForwardReason, Is.Not.Null, "walk-forward failure must have its own reason");
        Assert.That(walkForwardReason.GetValue(document)?.ToString(), Does.Contain("date"));
    }

    [Test]
    public void MalformedGridSidecarDoesNotHideMetadata()
    {
        const string id = "malformed-grid-run";
        OptimizerFixture.Stage(_scratch, OptimizerFixture.Synthetic, id);
        File.WriteAllText(Path.Combine(_scratch.Results, id, "exported-grid.json"), "{");
        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths));

        var imported = importer.TryImportMetadata(id, out var metadata, out var reason);

        Assert.That(imported, Is.True, reason);
        Assert.That(metadata.CandidateCount, Is.EqualTo(6));
        var gridReason = typeof(OptimizerMetadata).GetProperty("GridReason");
        Assert.That(gridReason, Is.Not.Null, "grid failure must have its own reason");
        Assert.That(gridReason.GetValue(metadata)?.ToString(), Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public void MetadataOmitsNumericAxisMissingFromAnyUsableAttempt()
    {
        const string id = "missing-axis-metadata";
        OptimizerFixture.Stage(_scratch, OptimizerFixture.MissingAxis, id);
        var tablePath = Path.Combine(_scratch.Results, id, "wl-window-00", "wl-optimization-table.json");
        var table = JsonNode.Parse(File.ReadAllText(tablePath));
        table["rows"][1]["parameters"]["FastPeriod"] = "4";
        File.WriteAllText(tablePath, table.ToJsonString());

        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths));
        var document = importer.Import(id);
        var metadata = importer.ImportMetadata(id);

        Assert.That(document.NumericAxes, Does.Not.Contain("FastPeriod"));
        Assert.That(metadata.NumericAxes, Does.Not.Contain("FastPeriod"));

        const string malformedId = "malformed-parameters-metadata";
        OptimizerFixture.Stage(_scratch, OptimizerFixture.MissingAxis, malformedId);
        var malformedPath = Path.Combine(_scratch.Results, malformedId, "wl-window-00", "wl-optimization-table.json");
        var malformedTable = JsonNode.Parse(File.ReadAllText(malformedPath));
        malformedTable["rows"][0]["parameters"] = new JsonArray();
        malformedTable["rows"][1]["parameters"]["FastPeriod"] = "4";
        File.WriteAllText(malformedPath, malformedTable.ToJsonString());
        var malformedDocument = importer.Import(malformedId);
        var malformedMetadata = importer.ImportMetadata(malformedId);
        Assert.That(malformedMetadata.NumericAxes, Is.EqualTo(malformedDocument.NumericAxes));
        Assert.That(malformedMetadata.NumericAxes, Does.Contain("FastPeriod"));

        const string crossId = "cross-window-axis";
        var run = Path.Combine(_scratch.Results, crossId);
        Directory.CreateDirectory(run);
        WriteWindow(run, "wl-window-00", 0, "window 0");
        WriteWindow(run, "wl-window-01", 1, "window 1");
        var secondPath = Path.Combine(run, "wl-window-01", "wl-optimization-table.json");
        var secondTable = JsonNode.Parse(File.ReadAllText(secondPath));
        secondTable["rows"][0]["parameters"]["Window"] = "not numeric";
        File.WriteAllText(secondPath, secondTable.ToJsonString());

        var crossDocument = importer.Import(crossId);
        var crossMetadata = importer.ImportMetadata(crossId);
        Assert.That(crossDocument.NumericAxes, Does.Not.Contain("Window"));
        Assert.That(crossMetadata.NumericAxes, Is.EqualTo(crossDocument.NumericAxes));

        const string sidecarDirectionId = "sidecar-direction";
        OptimizerFixture.Stage(_scratch, OptimizerFixture.Synthetic, sidecarDirectionId);
        var sidecarDirection = importer.ImportMetadata(sidecarDirectionId);
        using var sidecarJson = JsonDocument.Parse(JsonSerializer.Serialize(sidecarDirection,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.That(sidecarJson.RootElement.GetProperty("maximize").GetBoolean(), Is.True);

        const string tableDirectionId = "table-direction";
        OptimizerFixture.StageRealGrid(_scratch, tableDirectionId);
        var exportPath = Path.Combine(_scratch.Results, tableDirectionId, "parameter-export.json");
        var export = JsonNode.Parse(File.ReadAllText(exportPath));
        export["optimization-criterion"]["extremum"] = "unknown";
        File.WriteAllText(exportPath, export.ToJsonString());
        var tableDirection = importer.ImportMetadata(tableDirectionId);
        using var tableJson = JsonDocument.Parse(JsonSerializer.Serialize(tableDirection,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.That(tableJson.RootElement.GetProperty("maximize").GetBoolean(), Is.True);
    }

    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void OptionalSidecarReadErrorsDoNotExposeFilesystemPaths()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("Unix file modes are required to exercise this failure.");
        const string id = "unreadable-sidecars";
        OptimizerFixture.Stage(_scratch, OptimizerFixture.Synthetic, id);
        var paths = new[]
        {
            Path.Combine(_scratch.Results, id, "exported-grid.json"),
            Path.Combine(_scratch.Results, id, "wl-walk-forward-summary.json")
        };
        var originalModes = paths.Select(File.GetUnixFileMode).ToArray();
        try
        {
            foreach (var path in paths) File.SetUnixFileMode(path, UnixFileMode.None);

            var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths));
            var metadata = importer.ImportMetadata(id);

            Assert.That(metadata.GridReason, Does.Contain("denied"));
            Assert.That(metadata.WalkForwardReason, Does.Contain("denied"));
            Assert.That(metadata.GridReason, Does.Not.Contain(_scratch.Results));
            Assert.That(metadata.WalkForwardReason, Does.Not.Contain(_scratch.Results));
        }
        finally
        {
            for (var index = 0; index < paths.Length; index++)
            {
                File.SetUnixFileMode(paths[index], originalModes[index]);
            }
        }
    }

    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void SymlinkedOptionalSidecarsDoNotHideValidTables()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("Symbolic links are required to exercise this failure.");
        const string id = "symlinked-sidecars";
        OptimizerFixture.Stage(_scratch, OptimizerFixture.Synthetic, id);
        var run = Path.Combine(_scratch.Results, id);
        var gridPath = Path.Combine(run, "exported-grid.json");
        var walkForwardPath = Path.Combine(run, "wl-walk-forward-summary.json");
        var gridTarget = Path.Combine(_scratch.Parent, "external-grid.json");
        var walkForwardTarget = Path.Combine(_scratch.Parent, "external-walk-forward.json");
        File.WriteAllText(gridTarget, "{}");
        File.WriteAllText(walkForwardTarget, "{}");
        File.Delete(gridPath);
        File.Delete(walkForwardPath);
        File.CreateSymbolicLink(gridPath, gridTarget);
        File.CreateSymbolicLink(walkForwardPath, walkForwardTarget);

        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths));
        var document = importer.Import(id);
        var metadata = importer.ImportMetadata(id);
        var listed = importer.List().Single(entry => entry.Id == id);

        Assert.That(document.Attempts, Is.Not.Empty);
        Assert.That(document.GridReason, Is.Not.Null);
        Assert.That(document.WalkForwardReason, Is.Not.Null);
        Assert.That(metadata.GridReason, Is.Not.Null);
        Assert.That(metadata.WalkForwardReason, Is.Not.Null);
        Assert.That(document.GridReason, Does.Contain("symlink"));
        Assert.That(document.WalkForwardReason, Does.Contain("symlink"));
        Assert.That(metadata.GridReason, Does.Contain("symlink"));
        Assert.That(metadata.WalkForwardReason, Does.Contain("symlink"));
        Assert.That(document.GridReason, Does.Not.Contain(_scratch.Results));
        Assert.That(document.WalkForwardReason, Does.Not.Contain(_scratch.Results));
        Assert.That(listed.Availability, Is.EqualTo("available"));
    }

    [Test]
    public void Fix5ListRejectsTruncatedBodyInLaterWindowWithoutMaterializingAttempts()
    {
        const string id = "fix5-truncated-second-window";
        const string emptyLaterId = "fix5-empty-later-window";
        const string missingRowsId = "fix5-missing-later-rows";
        OptimizerFixture.StageRealWalkForward(_scratch, id);
        OptimizerFixture.StageRealWalkForward(_scratch, emptyLaterId);
        OptimizerFixture.StageRealWalkForward(_scratch, missingRowsId);
        File.WriteAllText(Path.Combine(_scratch.Results, id, "window-01", "wl-optimization-table.json"),
            "{\"objective\":\"Truncated\",\"rows\":[{\"rank\":1,\"parameters\":{},\"objective\":1}");
        File.WriteAllText(Path.Combine(_scratch.Results, emptyLaterId, "window-01", "wl-optimization-table.json"),
            "{\"objective\":\"Empty later window\",\"rows\":[]}");
        File.WriteAllText(Path.Combine(_scratch.Results, missingRowsId, "window-01", "wl-optimization-table.json"),
            "{\"objective\":\"Missing rows array\"}");
        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths));

        var entries = importer.List();
        var entry = entries.Single(item => item.Id == id);
        var emptyLaterEntry = entries.Single(item => item.Id == emptyLaterId);
        var missingRowsEntry = entries.Single(item => item.Id == missingRowsId);

        Assert.That(entry.Availability, Is.EqualTo("unavailable"));
        Assert.That(emptyLaterEntry.Availability, Is.EqualTo("available"));
        Assert.That(missingRowsEntry.Availability, Is.EqualTo("unavailable"));
        Assert.That(MaterializedAttempts(importer), Is.Zero);
    }
    [Test]
    public void Fix5ListRejectsInvalidJsonAfterRowsWithoutMaterializingAttempts()
    {
        const string id = "fix5-invalid-table-body";
        const string malformedRowId = "fix5-malformed-later-row";
        var run = Path.Combine(_scratch.Results, id);
        var malformedRun = Path.Combine(_scratch.Results, malformedRowId);
        Directory.CreateDirectory(run);
        Directory.CreateDirectory(malformedRun);
        File.WriteAllText(Path.Combine(run, "wl-optimization-table.json"),
            "{\"objective\":\"Invalid body\",\"rows\":[{\"rank\":1,\"parameters\":{},\"objective\":1}]} trailing");
        File.WriteAllText(Path.Combine(malformedRun, "wl-optimization-table.json"),
            "{\"objective\":\"Bad later row\",\"rows\":[{\"rank\":1,\"status\":\"completed\",\"parameters\":{},\"objective\":1},{\"rank\":\"bad\",\"status\":\"completed\",\"parameters\":{}}]}");
        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths));

        var entries = importer.List();
        var entry = entries.Single(item => item.Id == id);
        var malformedRowEntry = entries.Single(item => item.Id == malformedRowId);

        Assert.That(entry.Availability, Is.EqualTo("unavailable"));
        Assert.That(malformedRowEntry.Availability, Is.EqualTo("unavailable"));
        Assert.That(MaterializedAttempts(importer), Is.Zero);
    }
    [Test]
    public void Fix5ListRejectsOversizedLaterWindowWithoutMaterializingAttempts()
    {
        const string id = "fix5-oversized-second-window";
        OptimizerFixture.StageRealWalkForward(_scratch, id);
        var firstTable = Path.Combine(_scratch.Results, id, "window-00", "wl-optimization-table.json");
        var secondTable = Path.Combine(_scratch.Results, id, "window-01", "wl-optimization-table.json");
        var firstLength = new FileInfo(firstTable).Length;
        var secondLength = new FileInfo(secondTable).Length;
        var limit = Math.Max(firstLength, secondLength) + 1;
        File.AppendAllText(secondTable, new string(' ', checked((int)(limit + 1 - secondLength))));
        var options = new ResultImportOptions
        {
            MaxResultJsonBytes = limit,
            MaxCandidateProbeBytes = limit + 4096
        };
        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths), options);

        var entry = importer.List().Single(item => item.Id == id);

        Assert.That(new FileInfo(firstTable).Length, Is.LessThan(limit));
        Assert.That(new FileInfo(secondTable).Length, Is.GreaterThan(limit));
        Assert.That(entry.Availability, Is.EqualTo("unavailable"));
        Assert.That(MaterializedAttempts(importer), Is.Zero);
    }

    [Test]
    public void Fix5ListRejectsOversizedTableWithoutMaterializingAttemptsAndSkipsOrdinaryFolders()
    {
        const string id = "header-only-run";
        var run = Path.Combine(_scratch.Results, id);
        Directory.CreateDirectory(run);
        File.WriteAllText(Path.Combine(run, "wl-optimization-table.json"),
            "{\"objective\":\"Header Objective\",\"rows\":[\"" + new string('x', 4096) + "\"]}");
        var ordinary = Path.Combine(_scratch.Results, "ordinary-backtest");
        Directory.CreateDirectory(ordinary);
        File.WriteAllText(Path.Combine(ordinary, "backtest.json"), "{}");

        var options = new ResultImportOptions { MaxResultJsonBytes = 128, MaxCandidateProbeBytes = 1024 };
        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths), options);
        var entries = importer.List();

        var entry = entries.Single(item => item.Id == id);
        Assert.That(entry.Availability, Is.EqualTo("unavailable"));
        Assert.That(entry.CandidateCount, Is.Null);
        Assert.That(MaterializedAttempts(importer), Is.Zero);
        Assert.That(entries.Select(item => item.Id), Does.Not.Contain("ordinary-backtest"));
    }

    [Test]
    public void InPlaceTableRewriteInvalidatesParsedTableCache()
    {
        const string id = "cached-table-run";
        OptimizerFixture.Stage(_scratch, OptimizerFixture.Synthetic, id);
        var tablePath = Path.Combine(_scratch.Results, id, "wl-window-00", "wl-optimization-table.json");
        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths));

        var before = importer.ImportMetadata(id);
        Assert.That(before.CandidateCount, Is.EqualTo(6));

        File.WriteAllText(tablePath, JsonSerializer.Serialize(new
        {
            objective = "Rewritten objective",
            rows = new[]
            {
                new
                {
                    rank = 17,
                    runId = "rewritten-run",
                    processStatus = "completed",
                    parameters = new Dictionary<string, string> { ["Period"] = "9", ["FastPeriod"] = "18" },
                    metrics = new Dictionary<string, string> { ["SharpeRatio"] = "1.5" },
                    objective = 42m
                }
            }
        }));
        File.SetLastWriteTimeUtc(tablePath, DateTime.UtcNow.AddMinutes(1));

        var after = importer.ImportMetadata(id);
        var page = importer.ImportPage(id, 0, 1);

        Assert.That(after.CandidateCount, Is.EqualTo(1));
        Assert.That(page.Total, Is.EqualTo(1));
        Assert.That(page.Rows.Single().Rank, Is.EqualTo(17));
        Assert.That(page.Rows.Single().ObjectiveValue, Is.EqualTo(42m));
        Assert.That(page.Rows.Single().Parameters["FastPeriod"], Is.EqualTo("18"));
    }

    [Test]
    public void AllowsSafeFolderNameContainingDoubleDots()
    {
        const string id = "build..output";
        OptimizerFixture.Stage(_scratch, OptimizerFixture.Synthetic, id);
        var importer = new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths));

        var document = importer.Import(id);

        Assert.That(document.Id, Is.EqualTo(id));
    }

    private static int MaterializedAttempts(OptimizerImporter importer) =>
        (int)typeof(OptimizerImporter)
            .GetProperty("AttemptsMaterialized", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(importer)!;

    private static void WriteWindow(string run, string folder, int index, string warning)
    {
        var directory = Path.Combine(run, folder);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "wl-optimization-table.json"), JsonSerializer.Serialize(new
        {
            objective = "Objective",
            nativeSelectionWarning = warning,
            rows = new[]
            {
                new
                {
                    rank = 1,
                    runId = $"run-{index}",
                    processStatus = "completed",
                    parameters = new Dictionary<string, string> { ["Window"] = index.ToString() },
                    metrics = new Dictionary<string, string>(),
                    objective = (decimal)index
                }
            }
        }));
    }

    private static object Summary(int index) => new
    {
        Index = index,
        inSample = new { start = "2024-01-02", endExclusive = "2024-02-01", leanEnd = "2024-01-31" },
        outOfSample = new { start = "2024-02-01", endExclusive = "2024-02-15", leanEnd = "2024-02-14" },
        selectedParameters = new Dictionary<string, string> { ["Window"] = index.ToString() },
        nativeSelectionWarning = $"summary warning {index}"
    };
}
