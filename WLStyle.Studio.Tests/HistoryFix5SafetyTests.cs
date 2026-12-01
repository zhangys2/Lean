using System.Diagnostics;
using System.Net;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.History;
using static QuantConnect.WLStyle.Studio.Tests.HistoryTestSupport;
using static QuantConnect.WLStyle.Studio.Tests.HistorySafetyTests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>PR #27 FIX5: post-rename fingerprint restore; live vs unlinked <c> (deleted)</c> fds.</summary>
[TestFixture]
public class HistoryFix5SafetyTests
{
    [Test]
    public async Task ContentChangeAtRenameBoundaryIsRestoredAsRunChanged()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("boundary", Curve: Curve));
        var artifact = Path.Combine(run, "result.json");
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "boundary", csrf);
        // Mutate AFTER the final Capture (AtRenameBoundaryHook), not BeforeRenameHook.
        SetSeam(typeof(RunFolderDeleter), "AtRenameBoundaryHook", (Action<string>)(_ =>
        {
            File.WriteAllText(artifact, File.ReadAllText(artifact).Replace("Completed", "Completees",
                StringComparison.Ordinal));
        }));
        try
        {
            var refused = await Delete(host, "boundary", csrf, token);
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, await refused.Content.ReadAsStringAsync());
            Assert.AreEqual("run-changed", await Code(refused));
            Assert.IsTrue(Directory.Exists(run), "mismatched trash entry must be renamed back");
            Assert.IsTrue(File.ReadAllText(artifact).Contains("Completees", StringComparison.Ordinal),
                "the rewritten bytes stay in the restored directory");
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
    public async Task LiveFileNamedWithDeletedSuffixBlocksDeleteWhileUnlinkedChildDoesNot()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("suffix", Curve: Curve));
        var csrf = await host.CsrfAsync();

        var liveNamed = Path.Combine(run, "output (deleted)");
        File.WriteAllText(liveNamed, "still linked");
        var liveHolder = Holder("exec 3<\"$1\"", liveNamed);
        try
        {
            var busy = await Post(host, "suffix", csrf);
            Assert.AreEqual(HttpStatusCode.Conflict, busy.StatusCode, await busy.Content.ReadAsStringAsync());
            Assert.AreEqual("run-active", await Code(busy),
                "a live descendant whose name ends with ' (deleted)' must count as activity");
        }
        finally
        {
            Stop(liveHolder);
        }

        File.Delete(liveNamed);
        var doomed = Path.Combine(run, "soon-gone.txt");
        File.WriteAllText(doomed, "unlink me");
        // Hold open, then unlink so readlink shows ".../soon-gone.txt (deleted)" with st_nlink==0.
        var unlinkedHolder = Holder("exec 3<\"$1\"; rm -f \"$1\"", doomed);
        try
        {
            Assert.IsFalse(File.Exists(doomed), "the name must be gone while the fd stays open");
            var clear = await Post(host, "suffix", csrf);
            Assert.AreEqual(HttpStatusCode.OK, clear.StatusCode, await clear.Content.ReadAsStringAsync());
        }
        finally
        {
            Stop(unlinkedHolder);
        }
    }

    [Test]
    public async Task FailedDeletedFdLinkCountLookupRefusesAsRunActiveUnknown()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("linkfail", Curve: Curve));
        var csrf = await host.CsrfAsync();
        var scan = Internal("ProcScan");
        var fake = Directory.CreateDirectory(Path.Combine(host.Scratch.Parent, "fake-proc-linkfail")).FullName;
        var pid = Directory.CreateDirectory(Path.Combine(fake, "4242")).FullName;
        File.CreateSymbolicLink(Path.Combine(pid, "cwd"), "/");
        var fds = Directory.CreateDirectory(Path.Combine(pid, "fd")).FullName;
        // Symlink target is not an open file: TryLinkCount/fstat fails → fail closed.
        File.CreateSymbolicLink(Path.Combine(fds, "9"), run + "/bulk (deleted)");

        var previousRoot = GetSeam<string>(scan, "ProcRoot");
        SetSeam(scan, "ProcRoot", fake);
        try
        {
            var refused = await Post(host, "linkfail", csrf);
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, await refused.Content.ReadAsStringAsync());
            Assert.AreEqual("run-active-unknown", await Code(refused));
            Assert.IsTrue(Directory.Exists(run), "nothing was moved when the scan fails closed");
            Assert.AreEqual(0, Directory.Exists(Path.Combine(host.Scratch.Results, ".studio-trash"))
                ? Directory.GetDirectories(Path.Combine(host.Scratch.Results, ".studio-trash")).Length
                : 0);
        }
        finally
        {
            SetSeam(scan, "ProcRoot", previousRoot);
        }
    }
}
