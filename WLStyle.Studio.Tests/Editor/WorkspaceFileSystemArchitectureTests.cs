using System.Reflection;
using System.Runtime.InteropServices;
using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public class WorkspaceFileSystemArchitectureTests
{
    [TestCase(Architecture.X64, 0x10000, 0x20000, 0x80000, 0x80, 0x40)]
    [TestCase(Architecture.Arm64, 0x4000, 0x8000, 0x80000, 0x80, 0x40)]
    public void LinuxOpenFlagsMatchArchitecture(Architecture architecture, int directory, int noFollow,
        int closeOnExec, int exclusive, int create)
    {
        var flags = GetFlags(architecture);

        Assert.Multiple(() =>
        {
            Assert.That(ReadFlag(flags, "Directory"), Is.EqualTo(directory));
            Assert.That(ReadFlag(flags, "NoFollow"), Is.EqualTo(noFollow));
            Assert.That(ReadFlag(flags, "CloseOnExec"), Is.EqualTo(closeOnExec));
            Assert.That(ReadFlag(flags, "Exclusive"), Is.EqualTo(exclusive));
            Assert.That(ReadFlag(flags, "Create"), Is.EqualTo(create));
        });
    }

    [Test]
    public void UnsupportedArchitectureFailsClosed()
    {
        var getFlags = GetMappingMethod();
        var error = Assert.Throws<TargetInvocationException>(() => getFlags.Invoke(null, [Architecture.X86]));

        Assert.That(error!.InnerException, Is.TypeOf<EditorPathException>());
    }

    private static object GetFlags(Architecture architecture)
    {
        var getFlags = GetMappingMethod();
        return getFlags.Invoke(null, [architecture])!;
    }

    private static MethodInfo GetMappingMethod()
    {
        var flagsType = typeof(EditorPathException).Assembly.GetType("WLStyle.Studio.Editor.WorkspaceLinuxOpenFlags");
        Assert.That(flagsType, Is.Not.Null);
        var method = flagsType!.GetMethod("ForArchitecture", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.That(method, Is.Not.Null, "architecture-specific Linux flags must be exposed to the test seam");
        return method!;
    }

    private static int ReadFlag(object flags, string propertyName)
    {
        var property = flags.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
        Assert.That(property, Is.Not.Null, $"missing {propertyName} flag");
        return (int)property!.GetValue(flags)!;
    }
}
