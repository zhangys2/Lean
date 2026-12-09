using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// The Trades tab and the trade inspector name the strategy line that placed each order. The value is a
/// place printed as text — never a link, never a path — and a trade the run did not record one for says
/// nothing rather than guessing.
/// </summary>
[TestFixture]
public class TradeSourceDisplayTests
{
    [Test]
    public async Task NodeSourceFormatterTestPasses()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("The Node source formatter harness is Linux-only.");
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
            ResultsTestSupport.TestsDirectory, "TestData", "trade-source.test.mjs"));

        Process process;
        try
        {
            process = Process.Start(start)
                ?? throw new AssertionException("Unable to start Node for the source formatter test.");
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
            throw new AssertionException("The source formatter test exceeded its 15-second timeout.");
        }

        Assert.That(process.ExitCode, Is.Zero,
            $"Source formatter test failed. stdout: {await stdout}; stderr: {await stderr}");
    }

    [Test]
    public void TradesTableRendersTheSourceAsText()
    {
        var section = File.ReadAllText(Path.Combine(
            ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio", "wwwroot", "js", "sections", "trades.js"));

        StringAssert.Contains("label: 'Entry source'", section);
        StringAssert.Contains("label: 'Exit source'", section);
        // One formatter, and the cell is text: the table offers no way to jump into the strategy.
        StringAssert.Contains("text(sourceText(row.entrySource))", section);
        StringAssert.Contains("text(sourceText(row.exitSource))", section);
        foreach (var leak in new[] { "<a ", "href:", "window.open", "location.href" })
        {
            StringAssert.DoesNotContain(leak, section);
        }
    }

    [Test]
    public void InspectorShowsTheSourceBesideTheFillItBelongsTo()
    {
        var inspector = File.ReadAllText(Path.Combine(
            ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio", "wwwroot", "js", "sections", "inspector-model.js"));
        var selection = File.ReadAllText(Path.Combine(
            ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio", "wwwroot", "js", "selection.js"));

        StringAssert.Contains("row('Source', entrySource, 'strategy line that placed the entry order')", inspector);
        StringAssert.Contains("row('Source', exitSource, 'strategy line that placed the closing order')", inspector);
        // A trade whose source is unknown adds no row at all.
        StringAssert.Contains("...(entrySource ? [", inspector);
        StringAssert.Contains("...(exitSource ? [", inspector);
        // The importer's rule holds at the view too, so nothing that is not a plain name is displayed.
        StringAssert.Contains("sourceText(source) === null ? null : source", selection);
    }
}
