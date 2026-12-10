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
        StringAssert.Contains("'maePercent', 'mae'", section);
        StringAssert.Contains("'mfePercent', 'mfe'", section);
        // An unrecorded excursion is rendered as such, never as a zero.
        StringAssert.Contains("'not recorded'", section);
    }

    /// <summary>
    /// The Trades table and the trade inspector show one excursion from one normalized trade, through
    /// one formatter. Two paths is how the table and the panel came to disagree in the first place.
    /// </summary>
    [Test]
    public void TableAndInspectorShareOneExcursionFormatter()
    {
        var jsRoot = Path.Combine(ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio", "wwwroot", "js");
        var trades = File.ReadAllText(Path.Combine(jsRoot, "sections", "trades.js"));
        var inspector = File.ReadAllText(Path.Combine(jsRoot, "sections", "inspector-model.js"));
        var selection = File.ReadAllText(Path.Combine(jsRoot, "selection.js"));

        foreach (var view in new[] { trades, inspector })
        {
            StringAssert.Contains("excursionText(", view);
            // The normalized trade is the only source of an excursion, in either view.
            StringAssert.DoesNotContain("MaxAdverseExcursion", view);
        }

        StringAssert.Contains("excursionText(trade.maePercent, trade.mae, currency)", inspector);
        StringAssert.Contains("excursionText(trade[percentKey], trade[amountKey], currency)", trades);
        // The normalization that turns the API's SourceValues into that trade lives in one place.
        StringAssert.Contains("MaePercent", selection);
        StringAssert.Contains("MfePercent", selection);
        StringAssert.Contains("excursionReason", selection);
    }
}
