using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

/// <summary>
/// Fail-closed unit tests for <see cref="TypeDeclarationReader"/>: non-PE bytes, unreadable
/// symbols and symbols from a different assembly with another method count each return null, so
/// run admission refuses (STUDIO008) instead of guessing from a partial map. The fixtures are the
/// test run's own assemblies and their portable pdbs; no compile is involved.
/// </summary>
[TestFixture]
public class TypeDeclarationReaderTests
{
    private static string AssemblyPath => typeof(TypeDeclarationReader).Assembly.Location;

    private static string SymbolsPath => Path.ChangeExtension(AssemblyPath, ".pdb");

    private static string OtherSymbolsPath =>
        Path.ChangeExtension(typeof(TypeDeclarationReaderTests).Assembly.Location, ".pdb");

    [Test]
    public void MatchingAssemblyAndSymbolsReadDocuments()
    {
        Assume.That(File.Exists(SymbolsPath), "portable pdb not beside the assembly: " + SymbolsPath);

        var documents = TypeDeclarationReader.ReadTypeDeclarationDocuments(
            File.ReadAllBytes(AssemblyPath), File.ReadAllBytes(SymbolsPath));

        Assert.That(documents, Is.Not.Null);
        Assert.That(documents, Is.Not.Empty);
    }

    [Test]
    public void NonPeBytesReturnNull()
    {
        Assume.That(File.Exists(SymbolsPath), "portable pdb not beside the assembly: " + SymbolsPath);

        var documents = TypeDeclarationReader.ReadTypeDeclarationDocuments(
            "this is not a portable executable"u8.ToArray(), File.ReadAllBytes(SymbolsPath));

        Assert.That(documents, Is.Null);
    }

    [Test]
    public void UnreadableSymbolsReturnNull()
    {
        var documents = TypeDeclarationReader.ReadTypeDeclarationDocuments(
            File.ReadAllBytes(AssemblyPath), "this is not a portable pdb"u8.ToArray());

        Assert.That(documents, Is.Null);
    }

    [Test]
    public void SymbolsFromADifferentAssemblyWithAnotherMethodCountReturnNull()
    {
        Assume.That(File.Exists(SymbolsPath) && File.Exists(OtherSymbolsPath),
            "portable pdbs not beside the assemblies");
        // Fixture precondition: the two assemblies really differ in method count, so the
        // assembly/symbols correlation check (not luck) is what refuses the mismatched pair.
        var assemblyMethods = MethodDefinitionCount(File.ReadAllBytes(AssemblyPath));
        var otherDebugRows = MethodDebugInformationCount(File.ReadAllBytes(OtherSymbolsPath));
        Assert.That(assemblyMethods != otherDebugRows,
            $"fixture method counts must differ (both {assemblyMethods})");

        var documents = TypeDeclarationReader.ReadTypeDeclarationDocuments(
            File.ReadAllBytes(AssemblyPath), File.ReadAllBytes(OtherSymbolsPath));

        Assert.That(documents, Is.Null);
    }

    private static int MethodDefinitionCount(byte[] assembly)
    {
        using var reader = new PEReader(new MemoryStream(assembly, writable: false));
        return reader.GetMetadataReader().MethodDefinitions.Count;
    }

    private static int MethodDebugInformationCount(byte[] symbols)
    {
        using var provider = MetadataReaderProvider.FromPortablePdbStream(
            new MemoryStream(symbols, writable: false));
        return provider.GetMetadataReader().MethodDebugInformation.Count;
    }
}
