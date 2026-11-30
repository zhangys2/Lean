namespace QuantConnect.WLStyle.Studio.Tests;

internal static class LeanReferenceTestFixtures
{
    private static readonly (string Project, string Assembly)[] References =
    [
        ("Algorithm.WLStyle", "QuantConnect.Algorithm.WLStyle.dll"),
        ("Algorithm.Framework", "QuantConnect.Algorithm.Framework.dll"),
        ("Algorithm", "QuantConnect.Algorithm.dll"),
        ("Common", "QuantConnect.Common.dll"),
        ("Indicators", "QuantConnect.Indicators.dll")
    ];

    public static void Create(string checkout, params string[] configurations)
    {
        foreach (var configuration in configurations)
        {
            foreach (var (project, assembly) in References)
            {
                var directory = Path.Combine(checkout, project, "bin", configuration);
                Directory.CreateDirectory(directory);
                File.WriteAllBytes(Path.Combine(directory, assembly), Array.Empty<byte>());
            }
        }
    }
}
