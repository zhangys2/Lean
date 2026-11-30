using System.Reflection;
using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Tests.Editor;

[TestFixture]
public sealed class CompileEnvironmentTests
{
    [Test]
    public void WindowsBuildKeepsOnlyExplicitRuntimeVariables()
    {
        var method = typeof(CompileService).GetMethod(
            "CreateChildEnvironment", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.That(method, Is.Not.Null, "The compiler must construct an explicit environment allowlist.");
        if (method is null) return;

        var parent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = "C:\\Windows",
            ["WINDIR"] = "C:\\Windows",
            ["TEMP"] = "C:\\Temp",
            ["TMP"] = "C:\\Temp",
            ["USERPROFILE"] = "C:\\Users\\Test",
            ["ComSpec"] = "C:\\Windows\\System32\\cmd.exe",
            ["P5_EDITOR_SECRET"] = "must-not-leak"
        };
        Func<string, string?> lookup = name => parent.GetValueOrDefault(name);
        var environment = (IReadOnlyDictionary<string, string>)method.Invoke(null,
            [true, "C:\\Lean\\bin", "C:\\scratch\\home", "C:\\scratch\\dotnet", lookup])!;

        Assert.That(environment.Keys, Is.EquivalentTo(new[]
        {
            "PATH", "HOME", "DOTNET_CLI_HOME", "DOTNET_NOLOGO", "DOTNET_CLI_TELEMETRY_OPTOUT",
            "SystemRoot", "WINDIR", "TEMP", "TMP", "USERPROFILE", "ComSpec"
        }));
        Assert.That(environment["HOME"], Is.EqualTo("C:\\scratch\\home"));
        Assert.That(environment["DOTNET_CLI_HOME"], Is.EqualTo("C:\\scratch\\dotnet"));
        Assert.That(environment["ComSpec"], Is.EqualTo(parent["ComSpec"]));
        Assert.That(environment.ContainsKey("P5_EDITOR_SECRET"), Is.False);

        var linuxEnvironment = (IReadOnlyDictionary<string, string>)method.Invoke(null,
            [false, "/usr/bin", "/scratch/home", "/scratch/dotnet", lookup])!;
        Assert.That(linuxEnvironment.Keys, Is.EquivalentTo(new[]
        {
            "PATH", "HOME", "DOTNET_CLI_HOME", "DOTNET_NOLOGO", "DOTNET_CLI_TELEMETRY_OPTOUT"
        }));
    }
}
