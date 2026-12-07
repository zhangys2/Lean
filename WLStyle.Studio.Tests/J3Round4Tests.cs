using System.Net;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// J3 round 4: only complete records may be classified, and a terminal diagnostic is never
/// published before its manifest is durable. The clipped/ordering cases fail on e17715ed0.
/// </summary>
[TestFixture]
public sealed class J3Round4Tests
{
    private const string EndRejection = "'wl-end' value 2020-01-01 cannot extend past the engine's allowed end date 2019-12-31.";
    private const string Published = "The engine rejected the end date 2020-01-01: it is past the allowed end date 2019-12-31.";
    private const string OtherRejection = "'wl-end' value 2021-02-02 cannot extend past the engine's allowed end date 2021-02-01.";
    private const string OtherPublished = "The engine rejected the end date 2021-02-02: it is past the allowed end date 2021-02-01.";

    private static Dictionary<string, string> FailLauncher(int? maxLogBytes = null)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Backtests:LauncherKind"] = "executable",
            ["Studio:Backtests:LauncherAssembly"] = "fixtures/fail-launcher.py"
        };
        if (maxLogBytes.HasValue)
        {
            values["Studio:Backtests:MaxLogBytes"] = maxLogBytes.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return values;
    }

    private static string Fixtures(BacktestRoots roots) => Path.Combine(roots.Lean, "fixtures");

    private static void WriteOutput(BacktestRoots roots, string stderr, string stdout = "")
    {
        var fixtures = Fixtures(roots);
        Directory.CreateDirectory(fixtures);
        File.WriteAllText(Path.Combine(fixtures, "failure-stderr.txt"), stderr);
        File.WriteAllText(Path.Combine(fixtures, "failure-stdout.txt"), stdout);
        foreach (var name in new[] { "failure-log.txt", "failure-hold.txt", "failure-release.txt" })
        {
            var path = Path.Combine(fixtures, name);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static async Task<(string Id, JsonElement View)> RunFailing(
        BacktestHostFixture host, BacktestRoots roots, string stderr, string stdout = "")
    {
        WriteOutput(roots, stderr, stdout);
        var response = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, text);
        using var started = JsonDocument.Parse(text);
        var id = started.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Failed, manifest.Status, manifest.FailureCode);
        Assert.AreEqual(FailureCodes.EngineError, manifest.FailureCode);
        using var responseDoc = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/" + id));
        return (id, responseDoc.RootElement.Clone());
    }

    private static string Detail(JsonElement view)
    {
        Assert.IsTrue(view.TryGetProperty("failureDetail", out var detail), "failureDetail must exist: " + view);
        return detail.ValueKind == JsonValueKind.Null ? null : detail.GetString();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static bool Wait(Task task, TimeSpan timeout) => task.Wait(timeout);

    private static string TailFixture(string name, byte[] content)
    {
        var roots = BacktestTestSupport.NewScratch(name);
        var run = Path.Combine(roots.Results, "run");
        Directory.CreateDirectory(run);
        var path = Path.Combine(run, "stderr.log");
        File.WriteAllBytes(path, content);
        return path;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var bytes = new List<byte>();
        foreach (var part in parts) bytes.AddRange(part);
        return bytes.ToArray();
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    [Test]
    public async Task ClippedPerLineRecordIsNotClassified()
    {
        var roots = BacktestTestSupport.NewScratch("j3-r4-line-clipped");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var (id, view) = await RunFailing(host, roots, EndRejection + new string('x', 5000));
        Assert.IsNull(Detail(view));
        var path = Path.Combine(roots.Results, id, "stderr.log");
        var bytes = File.ReadAllBytes(path);
        Assert.IsTrue(Array.IndexOf(bytes, (byte)0xFF) >= 0,
            "the writer must flag the per-line-clipped record as incomplete");
        Assert.IsNull(FailureDiagnostic.Classify(FailureDiagnosticReader.ReadTail(path, 64 * 1024)),
            "the real writer-to-reader contract must drop the clipped record");
    }

    [Test]
    public async Task CompleteRecordAfterClippedRecordIsStillClassified()
    {
        var roots = BacktestTestSupport.NewScratch("j3-r4-line-followed-by-complete");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var stderr = OtherRejection + new string('x', 5000) + "\n" + EndRejection + "\n";
        var (_, view) = await RunFailing(host, roots, stderr);
        Assert.AreEqual(Published, Detail(view),
            "dropping the clipped record must not drop the following complete record");
    }

    [Test]
    public async Task MaxLogBytesClippedRecordIsNotClassified()
    {
        const int maxLogBytes = 1024;
        var roots = BacktestTestSupport.NewScratch("j3-r4-total-clipped");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher(maxLogBytes));
        var (id, view) = await RunFailing(host, roots, EndRejection + new string('x', 2000));
        Assert.IsNull(Detail(view));
        var path = Path.Combine(roots.Results, id, "stderr.log");
        Assert.AreEqual(maxLogBytes, new FileInfo(path).Length,
            "the configured capture bound must be preserved");
        Assert.IsNull(FailureDiagnostic.Classify(FailureDiagnosticReader.ReadTail(path, 64 * 1024)),
            "a record clipped by MaxLogBytes must not be classified");
    }

    [Test]
    public void ReadTailKeepsRecordAtExactTailBoundary()
    {
        var record = Utf8(EndRejection + "\n");
        var suffix = new byte[65536 - record.Length];
        Array.Fill(suffix, (byte)'x'); // no newline: an incomplete trailing fragment
        var path = TailFixture("j3-r4-tail-boundary", Concat(Utf8("prefix\n"), record, suffix));
        Assert.AreEqual(Published, FailureDiagnostic.Classify(FailureDiagnosticReader.ReadTail(path, 64 * 1024)),
            "a complete record starting exactly at the tail boundary is classified");
    }

    [Test]
    public void ReadTailDropsLeadingFragmentAtTailBoundary()
    {
        var rejectionAtStart = EndRejection + new string('x', 900);
        var record = Utf8(rejectionAtStart + "\n");
        const int split = 500; // inside the padded record, not on a line boundary
        var suffix = new byte[65536 - record.Length + split];
        Array.Fill(suffix, (byte)'x');
        var path = TailFixture("j3-r4-tail-leading", Concat(Utf8("prefix\n"), record, suffix));
        Assert.IsNull(FailureDiagnostic.Classify(FailureDiagnosticReader.ReadTail(path, 64 * 1024)),
            "a sentence split by the tail window is a leading fragment and must be dropped");
    }

    [Test]
    public void NonAsciiDigitsDoNotClassify()
    {
        // Arabic-Indic digits (U+0660..) are Unicode digits: \d matches them, but ValidDate and
        // the [0-9] regex do not, so the line must not classify.
        var output = "'wl-end' value ٢٠٢٠-٠١-٠١ cannot extend past the engine's allowed end date ٢٠١٩-١٢-٣١.";
        Assert.IsNull(FailureDiagnostic.Classify(output));
    }

    [Test]
    public void ReadTailDropsIncompleteTrailingFragment()
    {
        var complete = TailFixture("j3-r4-trailing-kept", Utf8(EndRejection + "\n" + "after " + EndRejection));
        Assert.AreEqual(Published, FailureDiagnostic.Classify(FailureDiagnosticReader.ReadTail(complete, 64 * 1024)),
            "a complete record before an unterminated fragment is still classified");
        var trailing = TailFixture("j3-r4-trailing-only", Utf8("noise\n" + EndRejection));
        Assert.IsNull(FailureDiagnostic.Classify(FailureDiagnosticReader.ReadTail(trailing, 64 * 1024)),
            "a final fragment with no newline was not wholly captured");
    }

    [Test]
    public void ReadTailDropsCaptureClippedRecordBeforeAdjacentComplete()
    {
        var clipped = Utf8(OtherRejection + new string('y', 100));
        var content = Concat(clipped, new byte[] { 0xFF, (byte)'\n' }, Utf8(EndRejection + "\n"));
        var path = TailFixture("j3-r4-marker", content);
        Assert.AreEqual(Published, FailureDiagnostic.Classify(FailureDiagnosticReader.ReadTail(path, 64 * 1024)),
            "the capture-clipped record is dropped and the adjacent complete record is used");
    }

    [Test]
    public async Task ListSnapshotAdmittedRunDoesNotPublishBeforeDurableCommit()
    {
        var roots = BacktestTestSupport.NewScratch("j3-r4-list-durability");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var coordinator = (RunCoordinator)host.Services.GetService(typeof(RunCoordinator))!;
        var syncEntered = NewSignal();
        var releaseSync = NewSignal();
        var startOnce = 0;
        var terminalCommit = 0;
        string id = null;
        coordinator.PersistFault = stage =>
        {
            if (stage == "sync" && Volatile.Read(ref terminalCommit) != 0)
            {
                syncEntered.TrySetResult();
                if (!Wait(releaseSync.Task, TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("The test did not release the terminal directory-sync barrier.");
                }
            }
            return false;
        };
        coordinator.LockedGate = name =>
        {
            if (name == "commit") Volatile.Write(ref terminalCommit, 1);
            if (name == "views-snapshot" && Interlocked.Exchange(ref startOnce, 1) == 0)
            {
                id = coordinator.StartAsync(BacktestTestSupport.Settings()).GetAwaiter().GetResult().Id;
                if (!Wait(syncEntered.Task, TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("The run did not reach the visible-unsynced terminal manifest.");
                }
            }
        };
        WriteOutput(roots, EndRejection + "\n");
        try
        {
            var listTask = host.Client.GetStringAsync("/api/runs");
            Assert.IsTrue(Wait(syncEntered.Task, TimeSpan.FromSeconds(30)));
            var completedBeforeDurability = await Task.WhenAny(listTask, Task.Delay(TimeSpan.FromSeconds(2))) == listTask;
            releaseSync.TrySetResult();
            var body = await listTask;
            using var list = JsonDocument.Parse(body);
            var row = list.RootElement.EnumerateArray()
                .Single(item => item.GetProperty("id").GetString() == id);
            if (completedBeforeDurability)
            {
                Assert.AreNotEqual(RunStatus.Failed, row.GetProperty("status").GetString(),
                    "a list row must not publish the visible-but-unsynced terminal manifest");
                Assert.IsNull(Detail(row));
            }
            await BacktestTestSupport.WaitForTerminal(host, id, 60);
            using var detail = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/" + id));
            using var afterList = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs"));
            var durableRow = afterList.RootElement.EnumerateArray()
                .Single(item => item.GetProperty("id").GetString() == id);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/runs/{id}/events");
            request.Headers.Add("Last-Event-ID", "4");
            var events = await host.Client.SendAsync(request);
            var eventBody = await events.Content.ReadAsStringAsync();
            Assert.AreEqual(Published, Detail(detail.RootElement));
            Assert.AreEqual(Published, Detail(durableRow));
            Assert.IsTrue(eventBody.Contains(Published, StringComparison.Ordinal), eventBody);
            Assert.IsFalse(completedBeforeDurability,
                "the list must wait for the run's durability decision rather than project the disk snapshot");
        }
        finally
        {
            releaseSync.TrySetResult();
            coordinator.LockedGate = null;
            coordinator.PersistFault = null;
        }
    }

    [Test]
    public async Task DetailReadBetweenStateCheckAndDiskReadDoesNotPublishBeforeDurability()
    {
        var roots = BacktestTestSupport.NewScratch("j3-r4-detail-durability");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var coordinator = (RunCoordinator)host.Services.GetService(typeof(RunCoordinator))!;
        var commitWaiting = NewSignal();
        var releaseCommit = NewSignal();
        var viewChecked = NewSignal();
        var releaseView = NewSignal();
        var syncEntered = NewSignal();
        var releaseSync = NewSignal();
        var terminalCommit = 0;
        coordinator.PersistFault = stage =>
        {
            if (stage == "sync" && Volatile.Read(ref terminalCommit) != 0)
            {
                syncEntered.TrySetResult();
                if (!Wait(releaseSync.Task, TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("The test did not release the terminal directory-sync barrier.");
                }
            }
            return false;
        };
        coordinator.LockedGate = name =>
        {
            if (name == "commit-wait")
            {
                commitWaiting.TrySetResult();
                if (!Wait(releaseCommit.Task, TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("The test did not release the commit-entry barrier.");
                }
            }
            if (name == "commit") Volatile.Write(ref terminalCommit, 1);
            if (name == "view-checked")
            {
                viewChecked.TrySetResult();
                if (!Wait(releaseView.Task, TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("The test did not release the detail-view barrier.");
                }
            }
        };
        WriteOutput(roots, EndRejection + "\n");
        var started = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        var startedBody = await started.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, startedBody);
        using var startedDoc = JsonDocument.Parse(startedBody);
        var id = startedDoc.RootElement.GetProperty("id").GetString()!;
        try
        {
            Assert.IsTrue(Wait(commitWaiting.Task, TimeSpan.FromSeconds(30)), "run did not approach terminal commit");
            var detailTask = host.Client.GetStringAsync("/api/runs/" + id);
            Assert.IsTrue(Wait(viewChecked.Task, TimeSpan.FromSeconds(30)), "detail view did not pass its state check");
            releaseCommit.TrySetResult();
            Assert.IsTrue(Wait(syncEntered.Task, TimeSpan.FromSeconds(30)), "terminal manifest did not reach sync barrier");
            releaseView.TrySetResult();
            var completedBeforeDurability = await Task.WhenAny(detailTask, Task.Delay(TimeSpan.FromSeconds(2))) == detailTask;
            releaseSync.TrySetResult();
            var body = await detailTask;
            using var view = JsonDocument.Parse(body);
            if (completedBeforeDurability)
            {
                Assert.IsNull(Detail(view.RootElement),
                    "detail must not expose the terminal engine message before directory sync");
            }
            await BacktestTestSupport.WaitForTerminal(host, id, 60);
            Assert.AreEqual(Published, Detail(view.RootElement));
            Assert.IsFalse(completedBeforeDurability,
                "detail must remain behind the per-run durability decision after the disk read");
        }
        finally
        {
            releaseCommit.TrySetResult();
            releaseView.TrySetResult();
            releaseSync.TrySetResult();
            coordinator.LockedGate = null;
            coordinator.PersistFault = null;
        }
    }
}
