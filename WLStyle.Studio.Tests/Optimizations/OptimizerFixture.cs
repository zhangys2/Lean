using QuantConnect.WLStyle.Studio.Configuration;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

/// <summary>Stages the hand-written synthetic optimizer fixtures into a per-test results root.</summary>
internal static class OptimizerFixture
{
    public const string Synthetic = "synthetic";
    public const string MissingAxis = "missing-axis";
    public const string ConstraintInfeasible = "constraint-infeasible";
    public const string MalformedRow = "malformed-row";
    public const string MalformedWindow = "malformed-window";
    public const string MissingObjective = "missing-objective";

    public static string FixtureDirectory => Path.Combine(
        ResultsTestSupport.TestsDirectory, "Optimizations", "Fixtures");

    public static string RealFixtureDirectory => Path.Combine(
        ResultsTestSupport.TestsDirectory, "Fixtures", "optimizer");

    public static void Stage(ScratchRoots roots, string fixture, string id)
    {
        var source = Path.Combine(FixtureDirectory, fixture);
        var target = Path.Combine(roots.Results, id);
        CopyDirectory(source, target);
    }

    /// <summary>Stages the real P4 grid table plus the real parameter export into one run folder.</summary>
    public static void StageRealGrid(ScratchRoots roots, string id) => StageRealGrid(roots.Results, id);

    public static void StageRealGrid(string resultsRoot, string id)
    {
        var target = Path.Combine(resultsRoot, id);
        CopyDirectory(Path.Combine(RealFixtureDirectory, "grid"), target);
        File.Copy(Path.Combine(RealFixtureDirectory, "parameter-export.json"),
            Path.Combine(target, "parameter-export.json"), overwrite: false);
    }

    /// <summary>Stages the real two-window walk-forward output into one run folder.</summary>
    public static void StageRealWalkForward(ScratchRoots roots, string id) =>
        CopyDirectory(Path.Combine(RealFixtureDirectory, "walk-forward"), Path.Combine(roots.Results, id));

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
        }
        foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.TopDirectoryOnly))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}
