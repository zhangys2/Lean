using QuantConnect.WLStyle.Studio.Configuration;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

/// <summary>Stages the hand-written synthetic optimizer fixtures into a per-test results root.</summary>
internal static class OptimizerFixture
{
    public const string Synthetic = "synthetic";
    public const string MissingAxis = "missing-axis";

    public static string FixtureDirectory => Path.Combine(
        ResultsTestSupport.TestsDirectory, "Optimizations", "Fixtures");

    public static void Stage(ScratchRoots roots, string fixture, string id)
    {
        var source = Path.Combine(FixtureDirectory, fixture);
        var target = Path.Combine(roots.Results, id);
        CopyDirectory(source, target);
    }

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
