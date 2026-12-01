using System.Diagnostics;
using System.Net;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.History;
using static QuantConnect.WLStyle.Studio.Tests.HistoryTestSupport;
using static QuantConnect.WLStyle.Studio.Tests.HistorySafetyTests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// PR #27 FIX6: post-move Capture restore; cwd (deleted) link-count; hard-link refuse;
/// windowed coverage rows.
/// </summary>
[TestFixture]
public class HistoryFix6SafetyTests
{
    private static readonly IReadOnlyList<HistoryCurveSpec> Spread = new[]
    {
        new HistoryCurveSpec("2013-10-07T09:00:00Z", 100000m, 0m, 0m),
        new HistoryCurveSpec("2013-10-07T10:00:00Z", 100050m, 0m, 0m),
        new HistoryCurveSpec("2013-10-07T11:00:00Z", 100100m, -5m, -0.005m),
        new HistoryCurveSpec("2013-10-08T10:00:00Z", 100200m, -5m, -0.005m)
    };

    [Test]
    public async Task SymlinkAtRenameBoundaryIsRestoredUnderOldName()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("symbound", Curve: Curve));
        var artifact = Path.Combine(run, "result.json");
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "symbound", csrf);
        SetSeam(typeof(RunFolderDeleter), "AtRenameBoundaryHook", (Action<string>)(_ =>
        {
            File.Delete(artifact);
            File.CreateSymbolicLink(artifact, "/etc/hosts");
        }));
        try
        {
            var refused = await Delete(host, "symbound", csrf, token);
            var body = Parse(await refused.Content.ReadAsStringAsync());
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, body.ToString());
            Assert.AreEqual("run-changed", body.Get("error").GetString());
            var reason = body.Get("reason").GetString();
            StringAssert.Contains("post-move verification failed", reason);
            StringAssert.Contains("put back", reason);
            Assert.IsTrue(Directory.Exists(run), "trash entry must be restored under the old name");
            Assert.IsTrue((File.GetAttributes(artifact) & FileAttributes.ReparsePoint) != 0,
                "the symlink stays in the restored directory");
            Assert.AreEqual(0, Directory.Exists(Path.Combine(host.Scratch.Results, ".studio-trash"))
                ? Directory.GetDirectories(Path.Combine(host.Scratch.Results, ".studio-trash")).Length
                : 0);
        }
        finally
        {
            SetSeam(typeof(RunFolderDeleter), "AtRenameBoundaryHook", null);
        }
    }

    [Test]
    public async Task CaptureFailureWhenOldNameTakenRetainsTrashEntryByName()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("taken", Curve: Curve));
        var artifact = Path.Combine(run, "result.json");
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "taken", csrf);
        SetSeam(typeof(RunFolderDeleter), "AtRenameBoundaryHook", (Action<string>)(_ =>
        {
            File.Delete(artifact);
            File.CreateSymbolicLink(artifact, "/etc/hosts");
        }));
        // AfterRenameHook is FIX6+; without it this case still fails on 39beed486 (Path rejected).
        var afterRename = typeof(RunFolderDeleter).GetProperty("AfterRenameHook",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Public);
        Assert.IsNotNull(afterRename, "AfterRenameHook seam is required to occupy the old name");
        afterRename.SetValue(null, (Action<string, string>)((runPath, _) =>
        {
            Directory.CreateDirectory(runPath);
            File.WriteAllText(Path.Combine(runPath, "blocker.txt"), "name taken");
        }));
        try
        {
            var refused = await Delete(host, "taken", csrf, token);
            var bodyText = await refused.Content.ReadAsStringAsync();
            var body = Parse(bodyText);
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, bodyText);
            Assert.AreEqual("run-changed", body.Get("error").GetString());
            var reason = body.Get("reason").GetString();
            StringAssert.Contains("post-move verification failed", reason);
            StringAssert.Contains("retained in .studio-trash as", reason);
            StringAssert.Contains("taken-", reason);
            var trash = Path.Combine(host.Scratch.Results, ".studio-trash");
            Assert.IsTrue(Directory.Exists(trash), "the moved folder stays in the trash");
            var entries = Directory.GetDirectories(trash);
            Assert.AreEqual(1, entries.Length);
            var entryName = Path.GetFileName(entries[0]);
            StringAssert.Contains(entryName, reason);
            Assert.IsTrue(Directory.Exists(run), "the blocker keeps the old name occupied");
            Assert.IsTrue(File.Exists(Path.Combine(run, "blocker.txt")));
        }
        finally
        {
            SetSeam(typeof(RunFolderDeleter), "AtRenameBoundaryHook", null);
            afterRename.SetValue(null, null);
        }
    }

    [Test]
    public async Task UnlinkedCwdSubdirDoesNotBlockWhileLiveDeletedNamedDirDoes()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("cwddel", Curve: Curve));
        var csrf = await host.CsrfAsync();

        var liveDir = Path.Combine(run, "cwd (deleted)");
        Directory.CreateDirectory(liveDir);
        var liveHolder = Holder("cd \"$1\"", liveDir);
        try
        {
            var busy = await Post(host, "cwddel", csrf);
            Assert.AreEqual(HttpStatusCode.Conflict, busy.StatusCode, await busy.Content.ReadAsStringAsync());
            Assert.AreEqual("run-active", await Code(busy),
                "a live directory whose name ends with ' (deleted)' must count as activity");
        }
        finally
        {
            Stop(liveHolder);
        }
        Directory.Delete(liveDir);

        // Shell cd's into a subdir, then removes it: readlink ends with " (deleted)", st_nlink==0.
        var unlinkedHolder = Holder(
            "mkdir -p \"$1/held-cwd\" && cd \"$1/held-cwd\" && rmdir \"$1/held-cwd\"", run);
        try
        {
            var clear = await Post(host, "cwddel", csrf);
            Assert.AreEqual(HttpStatusCode.OK, clear.StatusCode, await clear.Content.ReadAsStringAsync());
        }
        finally
        {
            Stop(unlinkedHolder);
        }
    }

    [Test]
    public async Task HardLinkedRunFileIsRefused()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("hardlink", Curve: Curve));
        var artifact = Path.Combine(run, "result.json");
        var alias = Path.Combine(host.Scratch.Parent, "hardlink-alias.json");
        var linked = Process.Start(new ProcessStartInfo("ln")
        {
            ArgumentList = { artifact, alias },
            RedirectStandardError = true,
            UseShellExecute = false
        })!;
        Assert.IsTrue(linked.WaitForExit(5000));
        Assert.AreEqual(0, linked.ExitCode, linked.StandardError.ReadToEnd());
        try
        {
            var csrf = await host.CsrfAsync();
            var refused = await Post(host, "hardlink", csrf);
            Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode, await refused.Content.ReadAsStringAsync());
            Assert.AreEqual("Path rejected.", await Code(refused));
            Assert.IsTrue(Directory.Exists(run));
            Assert.AreEqual(0, Directory.Exists(Path.Combine(host.Scratch.Results, ".studio-trash"))
                ? Directory.GetDirectories(Path.Combine(host.Scratch.Results, ".studio-trash")).Length
                : 0);
        }
        finally
        {
            File.Delete(alias);
        }
    }

    [Test]
    public async Task PostMoveRootFrameTracksLiveModeNotOnlyConfirmedCtime()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("chmodroot", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "chmodroot", csrf);
        var afterRename = typeof(RunFolderDeleter).GetProperty("AfterRenameHook",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Public);
        Assert.IsNotNull(afterRename, "AfterRenameHook seam is required to chmod the trash entry");
        afterRename.SetValue(null, (Action<string, string>)((_, trashAbsolute) =>
        {
            // Mode change after rename: live named mode must enter the fingerprint (not the
            // confirmed mode). chmod is visible in the "." frame when only ctime is pinned.
            File.SetUnixFileMode(trashAbsolute,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }));
        try
        {
            var refused = await Delete(host, "chmodroot", csrf, token);
            var body = Parse(await refused.Content.ReadAsStringAsync());
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, body.ToString());
            Assert.AreEqual("run-changed", body.Get("error").GetString());
            var reason = body.Get("reason").GetString();
            StringAssert.Contains("the run changed at the move boundary", reason);
            StringAssert.Contains("put back", reason);
            Assert.IsFalse(reason.Contains("verification failed", StringComparison.Ordinal),
                "a matching StatAt/Capture that disagrees on hash is a content change, not a verification throw");
            Assert.IsTrue(Directory.Exists(run), "mode drift must restore the run under its old name");
        }
        finally
        {
            afterRename.SetValue(null, null);
        }
    }

    [Test]
    public async Task WindowedCoverageUsesJoinIndexNotFullCurveSpan()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("win-a", Curve: Spread));
        var shorter = new[]
        {
            new HistoryCurveSpec("2013-10-07T10:00:00Z", 100050m, 0m, 0m),
            new HistoryCurveSpec("2013-10-07T11:00:00Z", 100100m, -5m, -0.005m),
            new HistoryCurveSpec("2013-10-09T10:00:00Z", 100300m, -5m, -0.005m)
        };
        Stage(host.Scratch, new HistoryRunSpec("win-b", Curve: shorter));

        var data = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=win-a&b=win-b&from=2013-10-07T10:00:00Z&to=2013-10-07T11:59:59Z"));
        var equity = data.Get("coverage").Get("runs").EnumerateArray()
            .Where(entry => entry.GetProperty("section").GetString() == "equityAndDrawdownCurve")
            .ToArray();
        Assert.AreEqual(2, equity.Length);
        foreach (var entry in equity)
        {
            Assert.AreEqual(2, entry.GetProperty("sampleCount").GetInt32(),
                "sample count must come from the windowed join, not the full curve");
            StringAssert.StartsWith("2013-10-07T10:00:00", entry.GetProperty("firstUtc").GetString());
            StringAssert.StartsWith("2013-10-07T11:00:00", entry.GetProperty("lastUtc").GetString());
        }
        var warnings = data.Get("coverage").Get("warnings").Strings();
        Assert.IsFalse(warnings.Any(warning => warning.StartsWith("TIME_RANGE_MISMATCH", StringComparison.Ordinal)),
            "identical windowed spans must not warn: " + string.Join(" | ", warnings));
        Assert.IsFalse(warnings.Any(warning => warning.StartsWith("COVERAGE_MISMATCH", StringComparison.Ordinal)),
            string.Join(" | ", warnings));
    }
}
