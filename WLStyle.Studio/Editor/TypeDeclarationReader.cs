using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace WLStyle.Studio.Editor;

/// <summary>
/// Reads which source documents declare each type from a build's portable pdb: the method
/// sequence-point documents plus Roslyn's TypeDefinitionDocuments custom debug information, which
/// lists the declaring documents that contribute no sequence points for the type (an empty class
/// body, an empty partial part). The union is the type's full declaration set, so a partial class
/// counts as declared in every file that has a part. A nested type's documents also count for
/// every enclosing type: Roslyn treats a nested type's methods as covering the outer type, so the
/// blob omits a file whose only contribution is a nested type with a method, and without this
/// copy such a partial part would not count as declaring the strategy. Metadata reads only; no
/// assembly is loaded. Returns null when the symbols are not a readable portable pdb for the
/// assembly (fail closed).
/// </summary>
public static class TypeDeclarationReader
{
    /// <summary>Roslyn's TypeDefinitionDocuments custom debug information kind (PortableCustomDebugInfoKinds).</summary>
    private static readonly Guid TypeDefinitionDocumentsKind = new("932e74bc-dba9-4478-8d46-0f32a7bab3d3");

    /// <summary>Type full name to the document names (as stored in the pdb) that declare it.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>>? ReadTypeDeclarationDocuments(
        byte[] assembly, byte[] symbols)
    {
        if (assembly == null || assembly.Length == 0 || symbols == null || symbols.Length == 0)
        {
            return null;
        }
        try
        {
            using var peReader = new PEReader(new MemoryStream(assembly, writable: false));
            if (!peReader.HasMetadata)
            {
                return null;
            }
            var metadata = peReader.GetMetadataReader();
            using var provider = MetadataReaderProvider.FromPortablePdbStream(
                new MemoryStream(symbols, writable: false));
            var pdb = provider.GetMetadataReader();
            // The symbols must describe this assembly: one debug row per method definition.
            if (pdb.MethodDebugInformation.Count != metadata.MethodDefinitions.Count)
            {
                return null;
            }

            var documents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            void Add(TypeDefinitionHandle type, string document)
            {
                // A nested type's documents declare every enclosing type too (see the class
                // comment), so walk the declaring-type chain, not just the type itself.
                for (var current = type; !current.IsNil;
                     current = metadata.GetTypeDefinition(current).GetDeclaringType())
                {
                    var name = FullName(metadata, metadata.GetTypeDefinition(current));
                    if (name.Length == 0)
                    {
                        continue;
                    }
                    if (!documents.TryGetValue(name, out var list))
                    {
                        documents[name] = list = new List<string>();
                    }
                    if (!list.Contains(document, StringComparer.Ordinal))
                    {
                        list.Add(document);
                    }
                }
            }

            // Method sequence-point documents.
            foreach (var handle in metadata.TypeDefinitions)
            {
                var definition = metadata.GetTypeDefinition(handle);
                foreach (var methodHandle in definition.GetMethods())
                {
                    var debug = pdb.GetMethodDebugInformation(methodHandle.ToDebugInformationHandle());
                    foreach (var point in debug.GetSequencePoints())
                    {
                        if (point.Document.IsNil)
                        {
                            continue;
                        }
                        Add(handle, pdb.GetString(pdb.GetDocument(point.Document).Name));
                    }
                }
            }

            // Roslyn's TypeDefinitionDocuments CDI: the declaring documents without sequence points.
            foreach (var handle in pdb.CustomDebugInformation)
            {
                var info = pdb.GetCustomDebugInformation(handle);
                if (info.Parent.Kind != HandleKind.TypeDefinition
                    || pdb.GetGuid(info.Kind) != TypeDefinitionDocumentsKind)
                {
                    continue;
                }
                var reader = pdb.GetBlobReader(info.Value);
                while (reader.RemainingBytes > 0)
                {
                    var row = reader.ReadCompressedInteger();
                    if (row <= 0 || row > pdb.Documents.Count)
                    {
                        return null; // malformed payload: fail closed
                    }
                    var document = pdb.GetDocument(MetadataTokens.DocumentHandle(row));
                    Add((TypeDefinitionHandle)info.Parent, pdb.GetString(document.Name));
                }
            }

            return documents.ToDictionary(
                pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value, StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is BadImageFormatException or ArgumentException
                                           or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private static string FullName(MetadataReader reader, TypeDefinition definition)
    {
        var name = reader.GetString(definition.Name);
        var declaring = definition.GetDeclaringType();
        if (!declaring.IsNil)
        {
            var parent = FullName(reader, reader.GetTypeDefinition(declaring));
            return parent.Length == 0 ? name : parent + "+" + name;
        }
        var ns = reader.GetString(definition.Namespace);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }
}
