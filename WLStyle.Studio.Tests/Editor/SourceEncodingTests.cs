using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public sealed class SourceEncodingTests
{
    [Test]
    public void Latin1SaveRejectsUnrepresentableTextWithoutChangingBytes()
    {
        using var harness = new WorkspaceHarness();
        var path = Path.Combine(harness.WorkspaceRoot, "AlphaOne.cs");
        var original = new byte[] { (byte)'a', 0xE9, (byte)'\n' };
        File.WriteAllBytes(path, original);
        var file = harness.Workspace.Read("AlphaOne.cs");

        var error = Assert.Throws<EditorValidationException>(() =>
            harness.Workspace.Write("AlphaOne.cs", new SaveFileRequest(file.Text + "漢", file.SourceHash)));

        Assert.That(error!.Message, Does.Contain("existing encoding"));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
    }
}
