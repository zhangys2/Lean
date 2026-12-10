using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// The Trades tab shows maximum adverse and favourable excursion per closed trade. The values come
/// from the imported artifact; an older artifact has none, and the table must say so instead of 0.
/// </summary>
[TestFixture]
public class TradesExcursionTests
{
    [Test]
    public async Task NodeExcursionFormatterTestPasses()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("The Node excursion harness is Linux-only.");
            return;
        }

        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--test");
        start.ArgumentList.Add(Path.Combine(
            ResultsTestSupport.TestsDirectory, "TestData", "trade-excursion.test.mjs"));

        Process process;
        try
        {
            process = Process.Start(start)
                ?? throw new AssertionException("Unable to start Node for the excursion formatter test.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Inconclusive("node not found");
            return;
        }

        using var _ = process;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new AssertionException("The excursion formatter test exceeded its 15-second timeout.");
        }

        Assert.That(process.ExitCode, Is.Zero,
            $"Excursion formatter test failed. stdout: {await stdout}; stderr: {await stderr}");
    }

    [Test]
    public void TradesTableRendersExcursionColumns()
    {
        var section = File.ReadAllText(Path.Combine(
            ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio", "wwwroot", "js", "sections", "trades.js"));

        StringAssert.Contains("label: 'MAE'", section);
        StringAssert.Contains("label: 'MFE'", section);
        StringAssert.Contains("'mae'", section);
        StringAssert.Contains("'maePercent'", section);
        StringAssert.Contains("'mfe'", section);
        StringAssert.Contains("'mfePercent'", section);
        // An unrecorded excursion is rendered as such, never as a zero.
        StringAssert.Contains("'not recorded'", section);
    }
}
