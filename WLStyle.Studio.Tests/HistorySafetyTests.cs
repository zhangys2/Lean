using System.Diagnostics;
using System.Net;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.History;
using static QuantConnect.WLStyle.Studio.Tests.HistoryTestSupport;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// Destructive-path invariants. New production internals are reached by reflection only, so
/// this file also compiles against the pre-fix commit for the old-code proof.
/// </summary>
[TestFixture]
public class HistorySafetyTests
{
    internal static readonly IReadOnlyList<HistoryCurveSpec> Curve = new[]
    {
        new HistoryCurveSpec("2013-10-07T10:00:00Z", 100000m, 0m, 0m),
        new HistoryCurveSpec("2013-10-07T10:05:00Z", 100100m, -5m, -0.005m)
    };

    internal static Task<HttpResponseMessage> Post(Host host, string id, string csrf) =>
        host.Client.SendAsync(host.Mutate(HttpMethod.Post, $"/api/history/{id}/delete-token", csrf, body: new { }));

    internal static Task<HttpResponseMessage> Delete(Host host, string id, string csrf, string token) =>
        host.Client.SendAsync(host.Mutate(HttpMethod.Delete, $"/api/history/{id}", csrf, confirmToken: token));

    internal static async Task<string> Issue(Host host, string id, string csrf)
    {
        var response = await Post(host, id, csrf);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return Parse(await response.Content.ReadAsStringAsync()).Get("token").GetString();
    }

    internal static async Task<string> Code(HttpResponseMessage response) =>
        Parse(await response.Content.ReadAsStringAsync()).Get("error").GetString();

    internal static Type Internal(string name)
    {
        var type = typeof(RunFolderDeleter).Assembly.GetType("QuantConnect.WLStyle.Studio.History." + name);
        Assert.IsNotNull(type, $"History.{name} is absent from this build.");
        return type;
    }

    private static string Trash(Host host) => Path.Combine(host.Scratch.Results, ".studio-trash");

    private static int TrashEntries(Host host) =>
        Directory.Exists(Trash(host)) ? Directory.GetFileSystemEntries(Trash(host)).Length : 0;

    // ---- N5: the P5-B ownership contract ------------------------------------------------------

    [Test]
    public async Task OwnedRunsFollowTheP5BSentinelAndManifestContract()
    {
        await using var host = await Host.StartAsync();
        var csrf = await host.CsrfAsync();
        foreach (var status in new[] { "completed", "failed", "cancelled", "interrupted" })
        {
            Stage(host.Scratch, new HistoryRunSpec("owned-" + status, Curve: Curve, ManifestStatus: status));
            var issued = await Post(host, "owned-" + status, csrf);
            Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode,
                status + ": " + await issued.Content.ReadAsStringAsync());
        }
        foreach (var status in new[] { "queued", "starting", "running", "finalizing", "persistence-fault" })
        {
            Stage(host.Scratch, new HistoryRunSpec("owned-" + status, Curve: Curve, ManifestStatus: status));
            var busy = await Post(host, "owned-" + status, csrf);
            Assert.AreEqual(HttpStatusCode.Conflict, busy.StatusCode, status);
            Assert.AreEqual("run-active", await Code(busy), status);
        }

        // Sentinel without a manifest (P5-B is mid-creation), and a manifest for another run.
        var noManifest = Stage(host.Scratch, new HistoryRunSpec("owned-no-manifest", Curve: Curve));
        WriteOwnership(noManifest, "owned-no-manifest", "completed", writeManifest: false);
        var foreign = Stage(host.Scratch, new HistoryRunSpec("owned-foreign", Curve: Curve));
        WriteOwnership(foreign, "some-other-run", "completed");
        foreach (var id in new[] { "owned-no-manifest", "owned-foreign" })
        {
            var refused = await Post(host, id, csrf);
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, id);
            Assert.AreEqual("run-active", await Code(refused), id);
        }

        // A transition after issuance is re-checked at DELETE time.
        var token = await Issue(host, "owned-completed", csrf);
        var run = Path.Combine(host.Scratch.Results, "owned-completed");
        WriteOwnership(run, "owned-completed", "running");
        var late = await Delete(host, "owned-completed", csrf, token);
        Assert.AreEqual(HttpStatusCode.Conflict, late.StatusCode);
        Assert.AreEqual("run-active", await Code(late));
        Assert.IsTrue(Directory.Exists(run));
        Assert.AreEqual(0, TrashEntries(host));
    }

    [Test]
    public async Task LeaseHolderCanRefuseADelete()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("leased", Curve: Curve));
        var previous = GetSeam<Func<string, bool?>>(typeof(RunFolderDeleter), "LeaseActive");
        SetSeam(typeof(RunFolderDeleter), "LeaseActive", (Func<string, bool?>)(_ => true));
        try
        {
            var csrf = await host.CsrfAsync();
            var response = await Post(host, "leased", csrf);
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
            Assert.AreEqual("run-active", await Code(response));
        }
        finally
        {
            SetSeam(typeof(RunFolderDeleter), "LeaseActive", previous);
        }
    }

    // ---- N2: only runs are eligible ---------------------------------------------------------

    [Test]
    public async Task OnlyCompletedOrTerminalOwnedRunsAreEligible()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("completed", Curve: Curve));
        Stage(host.Scratch, new HistoryRunSpec("failed-import", Status: "Failed", Curve: Curve));
        Stage(host.Scratch, new HistoryRunSpec("running-import", Status: "Running", Curve: Curve));
        Stage(host.Scratch, new HistoryRunSpec(".hidden-run", Curve: Curve));
        var notes = Directory.CreateDirectory(Path.Combine(host.Scratch.Results, "notes")).FullName;
        File.WriteAllText(Path.Combine(notes, "readme.txt"), "my research notes");
        Directory.CreateDirectory(Path.Combine(host.Scratch.Results, "staging"));
        Directory.CreateDirectory(Trash(host));
        File.WriteAllText(Path.Combine(Trash(host), "kept.txt"), "operator data");
        Assert.IsTrue(File.Exists(Path.Combine(host.Scratch.Results, RunEligibilityLockName)),
            "P5-B's results-root lease file must exist while the host is live");
        var before = HashTree(host.Scratch);
        Assert.IsFalse(before.ContainsKey(RunEligibilityLockName),
            "history artifact hashing must not open or include the live runner lock");
        var csrf = await host.CsrfAsync();

        foreach (var id in new[]
                 {
                     "notes", "staging", "failed-import", ".hidden-run", ".studio-trash",
                     RunEligibilityLockName
                 })
        {
            var refused = await Post(host, id, csrf);
            Assert.AreEqual(HttpStatusCode.NotFound, refused.StatusCode, id);
            Assert.AreEqual("not-a-run", await Code(refused), id);
            var deleted = await Delete(host, id, csrf, new string('a', 64));
            Assert.IsTrue(deleted.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, id);
        }
        var running = await Post(host, "running-import", csrf);
        Assert.AreEqual(HttpStatusCode.Conflict, running.StatusCode);
        Assert.AreEqual("run-active", await Code(running));
        CollectionAssert.AreEqual(before, HashTree(host.Scratch), "no refused request changed anything");

        var rows = Parse(await host.Client.GetStringAsync("/api/history?sort=id-asc")).EnumerateArray()
            .ToDictionary(row => row.Get("id").GetString(), row => row.Get("deletable").GetBoolean());
        Assert.IsTrue(rows["completed"]);
        Assert.IsFalse(rows["notes"]);
        Assert.IsFalse(rows["failed-import"]);
        Assert.IsFalse(rows["running-import"]);
        Assert.IsFalse(rows.ContainsKey(".hidden-run") || rows.ContainsKey(".studio-trash")
                       || rows.ContainsKey(RunEligibilityLockName));
        Assert.AreEqual(HttpStatusCode.OK, (await Post(host, "completed", csrf)).StatusCode);
    }

    /// <summary>Matches <c>RunEligibility.RunnerLockFileName</c> / P5-B <c>ResultsRootLease.LockFileName</c>.</summary>
    private const string RunEligibilityLockName = ".studio-runner.lock";

    // ---- Decision 3: delete is one rename and the trash is retained ----------------------------

    [Test]
    public async Task DeletedRunIsRetainedInTheTrashAndNeverListedOrCompared()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("retired", Curve: Curve));
        Stage(host.Scratch, new HistoryRunSpec("other", Curve: Curve));
        var contents = ResultsTestSupport.HashTree(run);
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "retired", csrf);

        var deleted = await Delete(host, "retired", csrf, token);
        Assert.AreEqual(HttpStatusCode.OK, deleted.StatusCode, await deleted.Content.ReadAsStringAsync());
        Assert.IsFalse(Directory.Exists(run));
        var entries = Directory.Exists(Trash(host)) ? Directory.GetDirectories(Trash(host)) : Array.Empty<string>();
        Assert.AreEqual(1, entries.Length, "the run is retained in the trash, never purged");
        StringAssert.StartsWith("retired-", Path.GetFileName(entries[0]));
        CollectionAssert.AreEqual(contents, ResultsTestSupport.HashTree(entries[0]),
            "the retained run is byte-identical to what was confirmed");
        StringAssert.StartsWith(".studio-trash/retired-",
            Parse(await deleted.Content.ReadAsStringAsync()).Get("trashEntry").GetString());

        var listed = Parse(await host.Client.GetStringAsync("/api/history")).EnumerateArray()
            .Select(row => row.Get("id").GetString()).ToArray();
        CollectionAssert.AreEqual(new[] { "other" }, listed);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await host.Client.GetAsync("/api/history/compare?a=.studio-trash&b=other")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await host.Client.GetAsync("/api/history/compare?a=retired&b=other")).StatusCode);
        var trashToken = await Post(host, ".studio-trash", csrf);
        Assert.AreEqual(HttpStatusCode.NotFound, trashToken.StatusCode);
        Assert.AreEqual("not-a-run", await Code(trashToken));
    }

    // ---- H1: custody at the rename boundary ---------------------------------------------------

    [Test]
    public async Task ReplacedRunAtTheRenameBoundaryIsNeverMoved()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("replaced", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "replaced", csrf);
        var original = Path.Combine(host.Scratch.Results, "replaced-original");
        Action<string> hook = path =>
        {
            // An ordinary, identical-looking replacement directory: same names, same bytes.
            Directory.Move(path, original);
            Directory.CreateDirectory(path);
            foreach (var file in Directory.GetFiles(original, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(path, Path.GetRelativePath(original, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
                File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
            }
        };
        SetSeam(typeof(RunFolderDeleter), "BeforeRenameHook", hook);
        try
        {
            var refused = await Delete(host, "replaced", csrf, token);
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, await refused.Content.ReadAsStringAsync());
            Assert.AreEqual("run-changed", await Code(refused));
            Assert.IsTrue(Directory.Exists(run), "the replacement stays where it is");
            Assert.IsTrue(Directory.Exists(original), "the confirmed run was only moved by the test seam");
            Assert.AreEqual(0, TrashEntries(host));
        }
        finally
        {
            SetSeam(typeof(RunFolderDeleter), "BeforeRenameHook", null);
        }
    }

    [Test]
    public async Task RunSwappedForSymlinkBeforeTheMoveLeavesOutsideUntouched()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("swapped", Curve: Curve));
        var outside = Directory.CreateDirectory(Path.Combine(host.Scratch.Parent, "outside")).FullName;
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "do not touch");
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "swapped", csrf);

        var backup = Path.Combine(host.Scratch.Results, "swapped-backup");
        var link = Path.Combine(host.Scratch.Results, "swapped");
        Action<string> hook = path =>
        {
            Directory.Move(path, backup);
            Directory.CreateSymbolicLink(path, outside);
        };
        SetSeam(typeof(RunFolderDeleter), "BeforeRenameHook", hook);
        try
        {
            var refused = await Delete(host, "swapped", csrf, token);
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, await refused.Content.ReadAsStringAsync());
            Assert.AreEqual("run-changed", await Code(refused));
            Assert.AreEqual("do not touch", File.ReadAllText(sentinel));
            CollectionAssert.AreEqual(new[] { sentinel }, Directory.GetFileSystemEntries(outside));
            Assert.IsNotNull(new DirectoryInfo(link).LinkTarget, "the link itself was not moved");
            Assert.AreEqual(0, TrashEntries(host));
        }
        finally
        {
            SetSeam(typeof(RunFolderDeleter), "BeforeRenameHook", null);
            if (new DirectoryInfo(link).LinkTarget != null)
            {
                Directory.Delete(link);
            }
        }
    }

    [Test]
    public async Task SwapAfterTheFinalCheckNeverReachesOutsideAndIsPutBack()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("late", Curve: Curve));
        var outside = Directory.CreateDirectory(Path.Combine(host.Scratch.Parent, "outside")).FullName;
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "keep");
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "late", csrf);
        var backup = Path.Combine(host.Scratch.Results, "late-backup");
        var link = Path.Combine(host.Scratch.Results, "late");
        Action<string> hook = path =>
        {
            // The unavoidable race: after the last identity check, before rename(2).
            Directory.Move(path, backup);
            Directory.CreateSymbolicLink(path, outside);
        };
        SetSeam(typeof(RunFolderDeleter), "AtRenameBoundaryHook", hook);
        try
        {
            var refused = await Delete(host, "late", csrf, token);
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, await refused.Content.ReadAsStringAsync());
            Assert.AreEqual("run-changed", await Code(refused));
            Assert.AreEqual("keep", File.ReadAllText(sentinel));
            CollectionAssert.AreEqual(new[] { sentinel }, Directory.GetFileSystemEntries(outside));
            Assert.IsNotNull(new DirectoryInfo(link).LinkTarget, "the swapped-in link was put back");
            Assert.AreEqual(0, TrashEntries(host));
            Assert.IsTrue(File.Exists(Path.Combine(backup, "result.json")));
        }
        finally
        {
            SetSeam(typeof(RunFolderDeleter), "AtRenameBoundaryHook", null);
            if (new DirectoryInfo(link).LinkTarget != null)
            {
                Directory.Delete(link);
            }
        }
    }

    [Test]
    public async Task TrashAnchorMustBeAPrivateRealDirectory()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("anchored", Curve: Curve));
        var outside = Directory.CreateDirectory(Path.Combine(host.Scratch.Parent, "outside")).FullName;
        Directory.CreateSymbolicLink(Trash(host), outside);
        var csrf = await host.CsrfAsync();

        var linked = await Delete(host, "anchored", csrf, await Issue(host, "anchored", csrf));
        Assert.AreEqual(HttpStatusCode.Conflict, linked.StatusCode, await linked.Content.ReadAsStringAsync());
        Assert.AreEqual("trash-unavailable", await Code(linked));
        Assert.IsEmpty(Directory.GetFileSystemEntries(outside));
        Assert.IsTrue(Directory.Exists(run));

        Directory.Delete(Trash(host));
        Directory.CreateDirectory(Trash(host));
        File.SetUnixFileMode(Trash(host), (UnixFileMode)Convert.ToInt32("777", 8));
        var shared = await Delete(host, "anchored", csrf, await Issue(host, "anchored", csrf));
        Assert.AreEqual(HttpStatusCode.Conflict, shared.StatusCode);
        Assert.AreEqual("trash-unavailable", await Code(shared));
        Assert.IsTrue(Directory.Exists(run));
        Assert.AreEqual(0, TrashEntries(host));
    }

    // ---- N8: cross-mount rename -------------------------------------------------------------

    [Test]
    public async Task CrossMountRenameReportsTrashUnavailableAndMovesNothing()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("mounted", Curve: Curve));
        var before = ResultsTestSupport.HashTree(run);
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "mounted", csrf);
        var previous = GetSeam<Func<int>>(typeof(RunFolderDeleter), "RenameErrnoOverride");
        SetSeam(typeof(RunFolderDeleter), "RenameErrnoOverride", (Func<int>)(() => 18 /* EXDEV */));
        try
        {
            var refused = await Delete(host, "mounted", csrf, token);
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, await refused.Content.ReadAsStringAsync());
            var body = Parse(await refused.Content.ReadAsStringAsync());
            Assert.AreEqual("trash-unavailable", body.Get("error").GetString());
            StringAssert.Contains("different filesystem", body.Get("reason").GetString());
        }
        finally
        {
            SetSeam(typeof(RunFolderDeleter), "RenameErrnoOverride", previous);
        }
        CollectionAssert.AreEqual(before, ResultsTestSupport.HashTree(run), "nothing was copied or removed");
        Assert.AreEqual(0, TrashEntries(host));
        var retry = await Delete(host, "mounted", csrf, token);
        Assert.AreEqual(HttpStatusCode.Forbidden, retry.StatusCode, "a refused move needs a fresh confirmation");
    }

    // ---- N3: the /proc scan -----------------------------------------------------------------

    internal static Process Holder(string script, string target)
    {
        var start = new ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(script + " && echo ready && exec sleep 600");
        start.ArgumentList.Add("holder");
        start.ArgumentList.Add(target);
        var process = Process.Start(start)!;
        // Barrier: the holder's cwd/descriptor is in place before it prints "ready".
        Assert.AreEqual("ready", process.StandardOutput.ReadLine());
        return process;
    }

    internal static void Stop(Process process)
    {
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
        process.Dispose();
    }

    [Test]
    public async Task ProcScanMatchesTheExactRunDirectoryAndEverythingBeneathIt()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("held", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var cases = new[]
        {
            ("cwd is the run directory", "cd \"$1\"", run),
            ("descriptor on the run directory", "exec 3<\"$1\"", run),
            ("descriptor on a file in the run", "exec 3<\"$1\"", Path.Combine(run, "result.json"))
        };
        foreach (var (label, script, target) in cases)
        {
            var holder = Holder(script, target);
            try
            {
                var busy = await Post(host, "held", csrf);
                Assert.AreEqual(HttpStatusCode.Conflict, busy.StatusCode, label);
                Assert.AreEqual("run-active", await Code(busy), label);
            }
            finally
            {
                Stop(holder);
            }
        }
        Assert.AreEqual(HttpStatusCode.OK, (await Post(host, "held", csrf)).StatusCode);
    }

    [Test]
    public async Task AnIncompleteProcScanRefusesAsRunActiveUnknown()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("unknown", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var scan = Internal("ProcScan");
        var fake = Directory.CreateDirectory(Path.Combine(host.Scratch.Parent, "fake-proc")).FullName;
        var pid = Directory.CreateDirectory(Path.Combine(fake, "4242")).FullName;
        File.CreateSymbolicLink(Path.Combine(pid, "cwd"), "/");
        var fds = Directory.CreateDirectory(Path.Combine(pid, "fd")).FullName;
        const UnixFileMode Open = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(fds, UnixFileMode.None);
        var previous = GetSeam<string>(scan, "ProcRoot");
        SetSeam(scan, "ProcRoot", fake);
        try
        {
            var unknown = await Post(host, "unknown", csrf);
            Assert.AreEqual(HttpStatusCode.Conflict, unknown.StatusCode, await unknown.Content.ReadAsStringAsync());
            Assert.AreEqual("run-active-unknown", await Code(unknown), "an unreadable descriptor table is not clear");

            File.SetUnixFileMode(fds, Open);
            File.CreateSymbolicLink(Path.Combine(fds, "7"), run + " (deleted)");
            var deletedTarget = await Post(host, "unknown", csrf);
            Assert.AreEqual("run-active", await Code(deletedTarget),
                "a deleted handle on the run directory itself still matches");

            File.Delete(Path.Combine(fds, "7"));
            File.CreateSymbolicLink(Path.Combine(fds, "8"), run + "/bulk (deleted)");
            // Fake /proc cannot fstat; pin link-count 0 so this models a truly unlinked child.
            var previousLinks = GetSeam<Func<string, uint?>>(scan, "LinkCount");
            SetSeam(scan, "LinkCount", (Func<string, uint?>)(_ => 0u));
            try
            {
                var deletedChild = await Post(host, "unknown", csrf);
                Assert.AreEqual(HttpStatusCode.OK, deletedChild.StatusCode,
                    await deletedChild.Content.ReadAsStringAsync()
                    + " — unlinked child fds (indexers) must not block the live run");
            }
            finally
            {
                SetSeam(scan, "LinkCount", previousLinks);
            }

            File.Delete(Path.Combine(fds, "8"));
            Assert.AreEqual(HttpStatusCode.OK, (await Post(host, "unknown", csrf)).StatusCode,
                "a complete scan with no match is clear");
        }
        finally
        {
            SetSeam(scan, "ProcRoot", previous);
            File.SetUnixFileMode(fds, Open);
        }
    }

    // ---- N4: one live gate per run ------------------------------------------------------------

    [Test]
    public void RunGateHasExactlyOneLiveHolderPerRun()
    {
        var gate = Internal("RunGate");
        IDisposable Acquire(string key) => (IDisposable)ResultsTestSupport.CallInternalStatic(
            gate, "TryAcquire", new[] { typeof(string) }, key);
        var key = "/runs/" + Guid.NewGuid().ToString("N");

        var first = Acquire(key);
        Assert.IsNotNull(first);
        Assert.IsNull(Acquire(key), "a second holder is refused while the first is live");
        first.Dispose();
        var second = Acquire(key);
        Assert.IsNotNull(second, "release then reacquire");
        first.Dispose();
        Assert.IsNull(Acquire(key), "a stale release cannot remove the newer holder's gate");
        second.Dispose();

        // Contention: every thread starts together; exactly one wins each round.
        for (var round = 0; round < 20; round++)
        {
            var winners = new System.Collections.Concurrent.ConcurrentBag<IDisposable>();
            using var barrier = new Barrier(16);
            var threads = Enumerable.Range(0, 16).Select(_ => new Thread(() =>
            {
                barrier.SignalAndWait();
                var lease = Acquire(key);
                if (lease != null)
                {
                    winners.Add(lease);
                }
            })).ToArray();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();
            Assert.AreEqual(1, winners.Count, $"round {round}");
            foreach (var lease in winners) lease.Dispose();
        }
        Assert.IsNotNull(Acquire(key), "the last release left the run free");
    }

    [Test]
    public async Task ConcurrentDeletesProduceExactlyOneSuccess()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("raced", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var first = await Issue(host, "raced", csrf);
        var secondToken = await Issue(host, "raced", csrf);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        Action<string> hook = _ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        SetSeam(typeof(RunFolderDeleter), "BeforeRenameHook", hook);
        try
        {
            var firstRequest = Task.Run(() => Delete(host, "raced", csrf, first));
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(30)), "first delete reached the rename seam");
            var loser = await Delete(host, "raced", csrf, secondToken);
            Assert.AreEqual(HttpStatusCode.Conflict, loser.StatusCode);
            Assert.AreEqual("run-active", await Code(loser));
            var issuing = await Post(host, "raced", csrf);
            Assert.AreEqual(HttpStatusCode.Conflict, issuing.StatusCode, "issuance shares the same gate");
            release.Set();
            var winner = await firstRequest;
            Assert.AreEqual(HttpStatusCode.OK, winner.StatusCode);
        }
        finally
        {
            release.Set();
            SetSeam(typeof(RunFolderDeleter), "BeforeRenameHook", null);
        }
    }

    // ---- N7: budgets and pre-I/O token checks -------------------------------------------------

    [Test]
    public async Task FlatOverBudgetInventoryIsRefusedAsTooLarge()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("flat", Curve: Curve));
        var bulk = Directory.CreateDirectory(Path.Combine(run, "bulk")).FullName;
        for (var index = 0; index < 4100; index++)
        {
            File.WriteAllBytes(Path.Combine(bulk, index.ToString("D5") + ".txt"), new byte[] { 1 });
        }
        var csrf = await host.CsrfAsync();
        var refused = await Post(host, "flat", csrf);
        Assert.AreEqual((HttpStatusCode)413, refused.StatusCode, await refused.Content.ReadAsStringAsync());
        Assert.AreEqual("run-too-large", await Code(refused));

        Directory.Delete(bulk, recursive: true);
        File.WriteAllBytes(Path.Combine(run, "big.bin"), new byte[4096]);
        var fingerprint = Internal("RunFingerprint");
        var previous = GetSeam<long>(fingerprint, "MaxHashBytes");
        SetSeam(fingerprint, "MaxHashBytes", 2048L);
        try
        {
            var bytes = await Post(host, "flat", csrf);
            Assert.AreEqual((HttpStatusCode)413, bytes.StatusCode);
            Assert.AreEqual("run-too-large", await Code(bytes));
        }
        finally
        {
            SetSeam(fingerprint, "MaxHashBytes", previous);
        }
        Assert.AreEqual(HttpStatusCode.OK, (await Post(host, "flat", csrf)).StatusCode);
    }

    [Test]
    public async Task InvalidTokensAreRefusedBeforeAnyRunInventoryIsRead()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("planted", Curve: Curve));
        Stage(host.Scratch, new HistoryRunSpec("other", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var otherToken = await Issue(host, "other", csrf);
        File.CreateSymbolicLink(Path.Combine(run, "planted-link"), "/etc/hostname");
        foreach (var token in new[] { "not-hex", new string('b', 64), otherToken })
        {
            var refused = await Delete(host, "planted", csrf, token);
            Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode, token);
            Assert.AreEqual("invalid confirmation token", await Code(refused));
        }
        var fingerprint = Internal("RunFingerprint");
        SetSeam(fingerprint, "InventoryReads", 0);
        var counted = await Delete(host, "planted", csrf, new string('c', 64));
        Assert.AreEqual(HttpStatusCode.Forbidden, counted.StatusCode);
        Assert.AreEqual(0, GetSeam<int>(fingerprint, "InventoryReads"), "no inventory entry was read");
        Assert.IsTrue(File.Exists(Path.Combine(run, "result.json")));
    }

    // ---- M2: whole-run identity -------------------------------------------------------------

    [Test]
    public async Task ContentAndDirectoryChangesInvalidateTheConfirmation()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("identity", Curve: Curve));
        // A legitimate Lean artifact that is not result.json/summary.json.
        var events = Path.Combine(run, "identity-order-events.json");
        File.WriteAllText(events, "[{\"id\":1}]");
        var csrf = await host.CsrfAsync();

        var token = await Issue(host, "identity", csrf);
        var stamp = File.GetLastWriteTimeUtc(events);
        File.WriteAllText(events, "[{\"id\":2}]");
        File.SetLastWriteTimeUtc(events, stamp);
        var rewritten = await Delete(host, "identity", csrf, token);
        Assert.AreEqual(HttpStatusCode.Conflict, rewritten.StatusCode, "same size and mtime, different bytes");
        Assert.AreEqual("run-changed", await Code(rewritten));

        var second = await Issue(host, "identity", csrf);
        var transient = Path.Combine(run, "storage", "wl-scorecard", "transient.tmp");
        File.WriteAllText(transient, "x");
        File.Delete(transient);
        var directory = await Delete(host, "identity", csrf, second);
        Assert.AreEqual(HttpStatusCode.Conflict, directory.StatusCode, "directory metadata is part of identity");
        Assert.AreEqual("run-changed", await Code(directory));
        Assert.IsTrue(Directory.Exists(run));
    }

    [Test]
    public async Task WholeRunChangeInvalidatesTheConfirmation()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("changed", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "changed", csrf);
        File.WriteAllText(Path.Combine(run, "notes.json"), "{}");

        var refused = await Delete(host, "changed", csrf, token);
        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.AreEqual("run-changed", await Code(refused));
        Assert.IsTrue(Directory.Exists(run));
    }

    [Test]
    public async Task ConfirmationTravelsOnlyInTheHeader()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("header-only", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var response = await Post(host, "header-only", csrf);
        StringAssert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? "");
        var token = Parse(await response.Content.ReadAsStringAsync()).Get("token").GetString();

        var queryOnly = await host.Client.SendAsync(host.Mutate(
            HttpMethod.Delete, "/api/history/header-only?token=" + token, csrf));
        Assert.AreEqual(HttpStatusCode.BadRequest, queryOnly.StatusCode);
        var body = Parse(await queryOnly.Content.ReadAsStringAsync());
        Assert.AreEqual("invalid confirmation token", body.Get("error").GetString());
        StringAssert.Contains("header", body.Get("reason").GetString());
        Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "header-only")));

        Assert.AreEqual(HttpStatusCode.OK, (await Delete(host, "header-only", csrf, token)).StatusCode);
    }

    [Test]
    public async Task ExpiredAndReplayedTokensAreRefusedWithFakeClock()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("expiring", Curve: Curve));
        Stage(host.Scratch, new HistoryRunSpec("replay", Curve: Curve));
        var original = GetSeam<Func<DateTimeOffset>>(typeof(DeleteConfirmationStore), "Clock");
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        SetSeam(typeof(DeleteConfirmationStore), "Clock", (Func<DateTimeOffset>)(() => now));
        try
        {
            var csrf = await host.CsrfAsync();
            var expiring = await Issue(host, "expiring", csrf);
            var replayFirst = await Issue(host, "replay", csrf);
            var replaySecond = await Issue(host, "replay", csrf);

            now = now.AddMinutes(3);
            var expired = await Delete(host, "expiring", csrf, expiring);
            Assert.AreEqual(HttpStatusCode.Forbidden, expired.StatusCode);
            Assert.AreEqual("expired", Parse(await expired.Content.ReadAsStringAsync()).Get("reason").GetString());
            Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "expiring")));

            now = now.AddMinutes(-3);
            Assert.AreEqual(HttpStatusCode.OK, (await Delete(host, "replay", csrf, replayFirst)).StatusCode);
            // A new run with the same id must not be removable with any token issued for the old one.
            Stage(host.Scratch, new HistoryRunSpec("replay", Curve: Curve));
            foreach (var token in new[] { replayFirst, replaySecond })
            {
                var replay = await Delete(host, "replay", csrf, token);
                Assert.AreEqual(HttpStatusCode.Forbidden, replay.StatusCode);
                Assert.AreEqual("invalid", Parse(await replay.Content.ReadAsStringAsync()).Get("reason").GetString());
            }
            Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "replay")));
        }
        finally
        {
            SetSeam(typeof(DeleteConfirmationStore), "Clock", original);
        }
    }
}
