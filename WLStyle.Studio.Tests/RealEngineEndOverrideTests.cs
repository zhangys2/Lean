using System.Net;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public sealed class RealEngineEndOverrideTests
{
    [Test]
    public async Task StudioSurfacesLeanEndOverrideRejection()
    {
        var scratch = BacktestTestSupport.NewScratch("j3-real-engine");
        var checkout = BacktestTestSupport.RepoRoot;
        var launcherPath = Path.Combine(checkout, "Launcher", "bin", "Release", "QuantConnect.Lean.Launcher.dll");
        var algorithmPath = Path.Combine(checkout, "Launcher", "bin", "Release", "QuantConnect.Algorithm.CSharp.dll");
        var enginePath = Path.Combine(checkout, "Launcher", "bin", "Release", "QuantConnect.Algorithm.WLStyle.dll");
        var dataPath = Path.Combine(checkout, "Data", "equity", "usa", "minute", "spy");
        if (!File.Exists(launcherPath) || !File.Exists(algorithmPath) || !File.Exists(enginePath)
            || !File.Exists(Path.Combine(dataPath, "20131007_trade.zip"))
            || !File.Exists(Path.Combine(dataPath, "20131011_trade.zip")))
        {
            Assert.Inconclusive("The built Lean launcher, strategy assembly, engine assembly, or SPY fixture data is missing.");
        }
        Assert.IsTrue(StudioCapabilityReader.HasEngineContract(enginePath),
            "The built WLStyle engine assembly must declare the P5-G adapter contract.");

        var roots = scratch with { Lean = checkout, Data = Path.Combine(checkout, "Data") };
        var launcher = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Backtests:LauncherKind"] = "dotnet",
            ["Studio:Backtests:LauncherConfig"] = "Launcher/config.json",
            ["Studio:Backtests:LauncherAssembly"] = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            ["Studio:Backtests:AlgorithmAssembly"] = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "Launcher/bin/Release",
            ["Studio:Backtests:TimeoutSeconds"] = "120"
        };
        await using var host = await BacktestHostFixture.StartAsync(roots, launcher);
        var settings = BacktestTestSupport.Settings(
            "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ParameterExportRegressionAlgorithm");
        settings.Resolution = "Daily";
        settings.EndDate = "2013-10-14";
        var response = await host.PostAsync("/api/backtests", settings);
        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, responseBody);
        using var started = JsonDocument.Parse(responseBody);
        var id = started.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 120);
        Assert.AreEqual(RunStatus.Failed, manifest.Status, manifest.FailureCode);
        Assert.AreEqual(FailureCodes.EngineError, manifest.FailureCode);

        using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/" + id));
        const string expected = "The engine rejected the end date 2013-10-14: it is past the allowed end date 2013-10-11.";
        Assert.IsTrue(view.RootElement.TryGetProperty("failureDetail", out var detail));
        Assert.AreEqual(expected, detail.GetString());

        var stderrPath = Path.Combine(roots.Results, id, "stderr.log");
        var stderrLine = File.ReadLines(stderrPath).First(line =>
            FailureDiagnostic.Classify(line) == expected);
        TestContext.Out.WriteLine("Lean stderr: " + stderrLine);
        Assert.AreEqual(expected, FailureDiagnostic.Classify(stderrLine));
    }
}
