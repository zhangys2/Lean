using System.Net;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// P5H-4: the future-start preflight. PR4 removed the old backtest page whose form-level
/// required rule the two Chromium tests of this fixture drove (the workspace home page refuses
/// missing required overrides server-side with field errors beside the fields, proven by the
/// workspace page-flow browser scenario); the server-side preflight coverage stays here.
/// </summary>
[TestFixture]
public class Form4RequiredSubmitTests
{
    private const string NoPublished = "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4HooksRegressionAlgorithm";

    [Test]
    public async Task FutureStartWithBlankEndIsRejectedBeforeAllocation()
    {
        var roots = BacktestTestSupport.NewScratch("p5h4-future-start");
        var before = Directory.GetDirectories(roots.Results).Length;
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var settings = new BacktestSettings
        {
            Strategy = NoPublished,
            Dataset = "local-lean",
            StartDate = "2099-01-01"
        };
        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(before, Directory.GetDirectories(roots.Results).Length,
            "a rejected future start must not allocate a run folder");
    }
}
