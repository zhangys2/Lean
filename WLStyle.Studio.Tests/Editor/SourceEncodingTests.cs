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

    [Test]
    public void InvalidUtf8BomSaveRejectsWithoutChangingBytes()
    {
        AssertMalformedBomSaveRejected(
            [0xEF, 0xBB, 0xBF, 0xC3, 0x28, 0x0A]);
    }

    [Test]
    public void InvalidUtf16BomSaveRejectsWithoutChangingBytes()
    {
        AssertMalformedBomSaveRejected(
            [0xFF, 0xFE, 0x00, 0xD8, 0x0A, 0x00]);
    }

    private static void AssertMalformedBomSaveRejected(byte[] original)
    {
        using var harness = new WorkspaceHarness();
        var path = Path.Combine(harness.WorkspaceRoot, "AlphaOne.cs");
        File.WriteAllBytes(path, original);
        var file = harness.Workspace.Read("AlphaOne.cs");

        var error = Assert.Throws<EditorValidationException>(() =>
            harness.Workspace.Write("AlphaOne.cs", new SaveFileRequest(file.Text + "x", file.SourceHash)));

        Assert.That(error!.Message, Does.Contain("existing encoding"));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
    }
}
