using System.Diagnostics;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public class SecurityRegressionTests
{
    [Test]
    public async Task BoundedPutReaderRejectsAnOversizedChunkedBodyBeforeJsonParsing()
    {
        var assembly = typeof(StrategyWorkspace).Assembly;
        var reader = assembly.GetType("WLStyle.Studio.Editor.EditorRequestBodyReader");
        Assert.That(reader, Is.Not.Null, "The bounded PUT reader must be part of the editor service.");
        if (reader is null)
        {
            return;
        }

        var context = new DefaultHttpContext();
        context.Request.ContentLength = null;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(new string('{', 6_300_001)));
        var method = reader.GetMethod("ReadSaveRequestAsync", BindingFlags.Public | BindingFlags.Static);
        Assert.That(method, Is.Not.Null);
        if (method is null)
        {
            return;
        }

        var pending = (Task)method.Invoke(null, [context.Request, CancellationToken.None])!;
        var error = Assert.CatchAsync<Exception>(async () => await pending);
        Assert.That(error!.GetType().Name, Is.EqualTo("EditorRequestTooLargeException"));
    }

    [Test]
    public async Task CompileChildGetsOnlyTheExplicitBuildEnvironment()
    {
        using var harness = new WorkspaceHarness();
        var marker = Path.Combine(harness.Scratch, "child-environment.txt");
        harness.SetFakeDotnet($"if [ \"${{P5_EDITOR_SECRET+x}}\" = x ]; then exit 41; fi\n" +
                              "test -n \"$HOME\" && test -n \"$DOTNET_CLI_HOME\" || exit 42\n" +
                              $"printf '%s\\n%s\\n' \"$HOME\" \"$DOTNET_CLI_HOME\" > '{marker}'\nexit 0");
        harness.CompileOptions.KeepBuildDirectory = true;
        var previous = Environment.GetEnvironmentVariable("P5_EDITOR_SECRET");
        Environment.SetEnvironmentVariable("P5_EDITOR_SECRET", "must-not-leak");
        try
        {
            var result = await new CompileService(harness.Workspace, harness.CompileOptions)
                .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));
            Assert.That(result.Success, Is.True, string.Join("\n", result.Diagnostics.Select(d => d.Message)));
            var paths = File.ReadAllLines(marker);
            Assert.That(paths, Has.Length.EqualTo(2));
            Assert.That(paths[0], Does.StartWith(harness.BuildRoot));
            Assert.That(paths[1], Does.StartWith(harness.BuildRoot));
        }
        finally
        {
            Environment.SetEnvironmentVariable("P5_EDITOR_SECRET", previous);
        }
    }

    [Test]
    public async Task AncestorMsbuildImportsCannotAffectCompile()
    {
        using var harness = new WorkspaceHarness();
        File.WriteAllText(Path.Combine(harness.Scratch, "Directory.Build.props"),
            "<Project><PropertyGroup><P5SentinelImported>true</P5SentinelImported><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(harness.Scratch, "Directory.Build.targets"),
            "<Project><Target Name=\"P5Sentinel\" BeforeTargets=\"Build\" Condition=\"'$(P5SentinelImported)' == 'true'\"><Error Text=\"ancestor Directory.Build.targets executed\" /></Target></Project>");
        File.WriteAllText(Path.Combine(harness.Scratch, "Directory.Packages.props"),
            "<Project><Target Name=\"P5PackageSentinel\" BeforeTargets=\"Build\"><Error Text=\"ancestor Directory.Packages.props executed\" /></Target></Project>");
        harness.UseRealDotnet();
        harness.CompileOptions.Timeout = TimeSpan.FromMinutes(5);

        var result = await new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        Assert.That(result.Success, Is.True, string.Join("\n", result.Diagnostics.Select(d => d.Message)));
        Assert.That(result.Diagnostics, Is.Empty);
    }

    [Test]
    public async Task CompilePassesAnIsolatedNugetConfigAndLocalPackageCache()
    {
        using var harness = new WorkspaceHarness();
        var localFeed = Path.Combine(harness.Scratch, "local-feed");
        Directory.CreateDirectory(localFeed);
        File.WriteAllText(Path.Combine(harness.Scratch, "NuGet.Config"),
            $"<configuration><packageSources><add key=\"sentinel\" value=\"{localFeed}\" /></packageSources></configuration>");
        var argsPath = Path.Combine(harness.Scratch, "arguments.txt");
        var copiedConfig = Path.Combine(harness.Scratch, "compile-nuget.config");
        harness.SetFakeDotnet(
            $"printf '%s\\n' \"$@\" > '{argsPath}'\n" +
            "for arg in \"$@\"; do\n" +
            "  case \"$arg\" in\n" +
            $"    -p:RestoreConfigFile=*) cp \"${{arg#*=}}\" '{copiedConfig}' ;;\n" +
            "  esac\n" +
            "done\nexit 0");

        var result = await new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        Assert.That(result.Success, Is.True);
        var args = File.ReadAllText(argsPath);
        Assert.That(args, Does.Contain("-p:ImportDirectoryBuildProps=false"));
        Assert.That(args, Does.Contain("-p:ImportDirectoryBuildTargets=false"));
        Assert.That(args, Does.Contain("-p:ImportDirectoryPackagesProps=false"));
        Assert.That(args, Does.Contain("-p:RestoreConfigFile="));
        Assert.That(args, Does.Contain("-p:RestorePackagesPath="));
        Assert.That(File.ReadAllText(copiedConfig), Does.Contain("<clear />"));
    }

    [Test]
    public async Task CompileRemovesStaleScratchDirectories()
    {
        using var harness = new WorkspaceHarness();
        var stale = Path.Combine(harness.BuildRoot, "studio-compile-stale");
        Directory.CreateDirectory(stale);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-2));
        harness.SetFakeDotnet("exit 0");

        var result = await new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        Assert.That(result.Success, Is.True);
        Assert.That(Directory.Exists(stale), Is.False);
    }

    [Test]
    public async Task OnlyOneCompileRunsAtATime()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("The process synchronization test is Linux-only.");
        }

        using var harness = new WorkspaceHarness();
        var ready = Path.Combine(harness.Scratch, "compile-ready");
        harness.SetFakeDotnet($"printf ready > '{ready}'\nexec sleep 60");
        var service = new CompileService(harness.Workspace, harness.CompileOptions);
        var request = new CompileRequestDto(harness.Workspace.AggregateHash());
        using var cancelFirst = new CancellationTokenSource();
        using var cancelSecond = new CancellationTokenSource();
        var first = service.CompileAsync(request, cancelFirst.Token);
        await WaitForFileAsync(ready);

        var second = service.CompileAsync(request, cancelSecond.Token);
        var rejectedWhileBusy = second.IsFaulted;
        cancelSecond.Cancel();
        cancelFirst.Cancel();
        await ObserveCompletionAsync(first);
        await ObserveCompletionAsync(second);

        Assert.That(rejectedWhileBusy, Is.True, "A second compile must be rejected immediately, not queued.");
        Assert.That(second.IsFaulted, Is.True);
        Assert.That(second.Exception!.GetBaseException().GetType().Name, Is.EqualTo("EditorCompileBusyException"));
    }

    [Test]
    public async Task TimeoutKillsOrphanedProcessGroupMembersAndReturnsWithinBound()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("Process-group behavior is Linux-specific.");
        }

        using var harness = new WorkspaceHarness();
        var fifo = Path.Combine(harness.Scratch, "timeout-gate.fifo");
        var ready = Path.Combine(harness.Scratch, "timeout-ready");
        var childPidPath = Path.Combine(harness.Scratch, "orphan.pid");
        MakeFifo(fifo);
        harness.SetFakeDotnet(
            $"/bin/sh -c \"sleep 60 & echo \\$! > '{childPidPath}'\"\n" +
            $"printf ready > '{ready}'\nIFS= read -r _ < '{fifo}'\n");
        harness.CompileOptions.Timeout = TimeSpan.FromMilliseconds(500);
        var build = new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));
        try
        {
            await WaitForFileAsync(ready);
            Assert.That(File.Exists(childPidPath), Is.True);
            var childPid = int.Parse(File.ReadAllText(childPidPath));
            var result = await build.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(result.Success, Is.False);
            Assert.That(result.Diagnostics.Any(d => d.Code == "STUDIO002"), Is.True);
            Assert.That(IsProcessRunning(childPid), Is.False, "The orphaned process-group member must be killed.");
        }
        finally
        {
            KillRecordedChild(childPidPath);
            if (!build.IsCompleted)
            {
                try { await build.WaitAsync(TimeSpan.FromSeconds(3)); } catch (TimeoutException) { }
            }
        }
    }

    [Test]
    public void OutputCaptureCountsUtf8AndLineSeparatorBytesUnderConcurrentCallbacks()
    {
        var captureType = typeof(CompileService).GetNestedType("BoundedCapture", BindingFlags.NonPublic);
        Assert.That(captureType, Is.Not.Null);
        if (captureType is null)
        {
            return;
        }

        var capture = Activator.CreateInstance(captureType, BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic, null, [32], null)!;
        var append = captureType.GetMethod("Append")!;
        Parallel.For(0, 16, _ => append.Invoke(capture, ["éé\n"]));
        var output = (string)captureType.GetMethod("ToString")!.Invoke(capture, null)!;

        Assert.That(Encoding.UTF8.GetByteCount(output), Is.LessThanOrEqualTo(32));
    }

    private static void MakeFifo(string path)
    {
        using var process = Process.Start(new ProcessStartInfo("/usr/bin/mkfifo", path)
        {
            UseShellExecute = false,
            RedirectStandardError = true
        })!;
        Assert.That(process.WaitForExit(3000), Is.True, "mkfifo timed out");
        Assert.That(process.ExitCode, Is.Zero, process.StandardError.ReadToEnd());
    }

    private static async Task WaitForFileAsync(string path)
    {
        if (File.Exists(path))
        {
            return;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path));
        watcher.Created += (_, _) => completion.TrySetResult();
        watcher.EnableRaisingEvents = true;
        if (File.Exists(path))
        {
            return;
        }

        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task ObserveCompletionAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception) when (exception is not TimeoutException)
        {
        }
        catch (TimeoutException)
        {
            Assert.Fail("A cancelled compile did not finish within the bound.");
        }
    }

    private static bool IsProcessRunning(int pid)
    {
        var statPath = $"/proc/{pid}/stat";
        if (!File.Exists(statPath))
        {
            return false;
        }

        var stat = File.ReadAllText(statPath);
        var closeParen = stat.LastIndexOf(')');
        return closeParen >= 0 && stat.AsSpan(closeParen + 2)[0] != 'Z';
    }

    private static void KillRecordedChild(string path)
    {
        if (!File.Exists(path) || !int.TryParse(File.ReadAllText(path), out var pid))
        {
            return;
        }

        try
        {
            using var kill = Process.Start(new ProcessStartInfo("/usr/bin/kill", ["-KILL", pid.ToString()])
            {
                UseShellExecute = false
            });
            kill?.WaitForExit(1000);
        }
        catch (InvalidOperationException)
        {
        }
    }
}
