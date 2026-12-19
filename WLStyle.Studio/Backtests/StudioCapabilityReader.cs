using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// Reads the P5-G capability declaration from assembly metadata with
/// <see cref="System.Reflection.Metadata"/> only. No assembly is loaded and no user code runs.
/// Every failure (missing/unreadable/oversized file, <see cref="BadImageFormatException"/>, missing
/// attribute, version mismatch, identity mismatch) is reported as "not declared" so the catalog
/// fails closed to "unknown".
/// </summary>
public static class StudioCapabilityReader
{
    public const string AttributeNamespace = "QuantConnect.Algorithm.WLStyle";
    public const string AttributeName = "WLStudioCapabilitiesAttribute";
    public const string AttributeAssembly = "QuantConnect.Algorithm.WLStyle";

    /// <summary>Conservative ceiling before reading a candidate assembly into memory.</summary>
    public const long MaxAssemblyBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Reads the strategy's <c>WLStudioCapabilitiesAttribute</c> keys from a file. Returns false
    /// (fail closed) on any missing/unreadable/oversized/invalid input or version mismatch.
    /// </summary>
    public static bool TryReadOptInKeys(string assemblyPath, string typeName, int expectedVersion,
        out IReadOnlyList<string> keys)
    {
        keys = Array.Empty<string>();
        if (string.IsNullOrEmpty(assemblyPath) || !File.Exists(assemblyPath))
        {
            return false;
        }
        try
        {
            var info = new FileInfo(assemblyPath);
            if (info.Length > MaxAssemblyBytes)
            {
                return false;
            }
            using var stream = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, FileOptions.SequentialScan);
            using var peReader = new PEReader(stream);
            return TryReadOptInKeys(peReader, typeName, expectedVersion, out keys);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                            or BadImageFormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the opt-in keys from an already-read byte buffer (the same bytes whose digest is stored
    /// in the descriptor). Fails closed on any malformed input or version mismatch.
    /// </summary>
    public static bool TryReadOptInKeys(byte[] assembly, string typeName, int expectedVersion,
        out IReadOnlyList<string> keys)
    {
        keys = Array.Empty<string>();
        if (assembly == null || assembly.Length == 0 || assembly.Length > MaxAssemblyBytes)
        {
            return false;
        }
        try
        {
            using var peReader = new PEReader(new MemoryStream(assembly, writable: false));
            return TryReadOptInKeys(peReader, typeName, expectedVersion, out keys);
        }
        catch (Exception exception) when (exception is BadImageFormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// True only when the engine's WLStyle assembly exposes the capability attribute type (exact
    /// namespace, name and assembly identity). Any missing/unreadable/oversized/invalid file is false.
    /// </summary>
    public static bool HasEngineContract(string engineAssemblyPath)
    {
        if (string.IsNullOrEmpty(engineAssemblyPath) || !File.Exists(engineAssemblyPath))
        {
            return false;
        }
        try
        {
            var info = new FileInfo(engineAssemblyPath);
            if (info.Length > MaxAssemblyBytes)
            {
                return false;
            }
            using var stream = new FileStream(engineAssemblyPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, FileOptions.SequentialScan);
            using var peReader = new PEReader(stream);
            return HasEngineContract(peReader);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                            or BadImageFormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Engine-contract check from an already-read byte buffer.</summary>
    public static bool HasEngineContract(byte[] engineAssembly)
    {
        if (engineAssembly == null || engineAssembly.Length == 0 || engineAssembly.Length > MaxAssemblyBytes)
        {
            return false;
        }
        try
        {
            using var peReader = new PEReader(new MemoryStream(engineAssembly, writable: false));
            return HasEngineContract(peReader);
        }
        catch (Exception exception) when (exception is BadImageFormatException or ArgumentException)
        {
            return false;
        }
    }

    private static bool TryReadOptInKeys(PEReader peReader, string typeName, int expectedVersion,
        out IReadOnlyList<string> keys)
    {
        keys = Array.Empty<string>();
        if (!peReader.HasMetadata)
        {
            return false;
        }
        var reader = peReader.GetMetadataReader();
        TypeDefinition type;
        if (!TryFindType(reader, typeName, out type))
        {
            return false;
        }
        // The attribute is inherited (AttributeUsage Inherited = true), so the declaration may sit
        // on a base class. Walk the metadata base chain while the base type is defined in this same
        // assembly (a TypeDefinition handle); a TypeReference base lives in another assembly — the
        // engine's own bases — and is not walked. Most derived first, so the declaration the
        // semantic-model read of the parameters endpoint finds is the same one this read finds and
        // the page and the run agree. The visited set guards against a cyclic (invalid) chain.
        var visited = new HashSet<TypeDefinitionHandle>();
        for (var current = type; ; )
        {
            foreach (var handle in current.GetCustomAttributes())
            {
                var attribute = reader.GetCustomAttribute(handle);
                if (!IsCapabilityAttribute(reader, attribute.Constructor))
                {
                    continue;
                }
                if (!TryDecodeAttribute(reader, attribute, expectedVersion, out var decoded))
                {
                    return false;
                }
                keys = decoded;
                return true;
            }
            var baseHandle = current.BaseType;
            if (baseHandle.Kind != HandleKind.TypeDefinition
                || !visited.Add((TypeDefinitionHandle)baseHandle))
            {
                return false;
            }
            current = reader.GetTypeDefinition((TypeDefinitionHandle)baseHandle);
        }
    }

    private static bool HasEngineContract(PEReader peReader)
    {
        if (!peReader.HasMetadata)
        {
            return false;
        }
        var reader = peReader.GetMetadataReader();
        foreach (var handle in reader.TypeDefinitions)
        {
            if (IsCapabilityTypeDefinition(reader, reader.GetTypeDefinition(handle)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryFindType(MetadataReader reader, string fullName, out TypeDefinition type)
    {
        foreach (var handle in reader.TypeDefinitions)
        {
            var candidate = reader.GetTypeDefinition(handle);
            if (string.Equals(FullName(reader, candidate), fullName, StringComparison.Ordinal))
            {
                type = candidate;
                return true;
            }
        }
        type = default;
        return false;
    }

    private static bool IsCapabilityAttribute(MetadataReader reader, EntityHandle constructorHandle)
    {
        switch (constructorHandle.Kind)
        {
            case HandleKind.MethodDefinition:
                var constructor = reader.GetMethodDefinition((MethodDefinitionHandle)constructorHandle);
                return IsCapabilityTypeDefinition(reader,
                    reader.GetTypeDefinition(constructor.GetDeclaringType()));
            case HandleKind.MemberReference:
                // The attribute type lives in another assembly: the constructor is a MemberRef whose
                // parent is a TypeReference resolved through an AssemblyReference.
                var parent = reader.GetMemberReference((MemberReferenceHandle)constructorHandle).Parent;
                return parent.Kind == HandleKind.TypeReference
                    && IsCapabilityTypeReference(reader, (TypeReferenceHandle)parent);
            default:
                return false;
        }
    }

    private static bool IsCapabilityTypeDefinition(MetadataReader reader, TypeDefinition type)
    {
        if (!string.Equals(reader.GetString(type.Namespace), AttributeNamespace, StringComparison.Ordinal)
            || !string.Equals(reader.GetString(type.Name), AttributeName, StringComparison.Ordinal))
        {
            return false;
        }
        // A TypeDefinition with this name is only the engine's attribute if it is defined in the
        // engine assembly itself (a strategy assembly defining a same-named type is rejected).
        var assembly = reader.GetAssemblyDefinition();
        return string.Equals(reader.GetString(assembly.Name), AttributeAssembly, StringComparison.Ordinal);
    }

    private static bool IsCapabilityTypeReference(MetadataReader reader, TypeReferenceHandle handle)
    {
        var reference = reader.GetTypeReference(handle);
        if (!string.Equals(reader.GetString(reference.Namespace), AttributeNamespace, StringComparison.Ordinal)
            || !string.Equals(reader.GetString(reference.Name), AttributeName, StringComparison.Ordinal))
        {
            return false;
        }
        // Require an exact assembly identity: a non-AssemblyReference scope (module, nested type)
        // is rejected (fail closed) rather than accepted on namespace + name alone.
        if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference)
        {
            return false;
        }
        var assembly = reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
        return string.Equals(reader.GetString(assembly.Name), AttributeAssembly, StringComparison.Ordinal);
    }

    private static bool TryDecodeAttribute(MetadataReader reader, CustomAttribute attribute,
        int expectedVersion, out IReadOnlyList<string> keys)
    {
        keys = Array.Empty<string>();
        var blob = reader.GetBlobReader(attribute.Value);
        // Custom attribute blob: a 2-byte prolog (0x0001), then fixed arguments. int32 is a
        // 4-byte little-endian value, and the params array length is a 4-byte little-endian count
        // (SerString elements follow).
        if (blob.RemainingBytes < 10)
        {
            return false;
        }
        if (blob.ReadUInt16() != 0x0001)
        {
            return false;
        }
        var version = blob.ReadInt32();
        if (version != expectedVersion)
        {
            return false;
        }
        var count = blob.ReadInt32();
        if (count < 0 || count > 16)
        {
            return false;
        }
        var decoded = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            var value = blob.ReadSerializedString();
            if (value == null)
            {
                return false;
            }
            decoded.Add(value);
        }
        keys = decoded;
        return true;
    }

    private static string FullName(MetadataReader reader, TypeDefinition definition)
    {
        var name = reader.GetString(definition.Name);
        var ns = reader.GetString(definition.Namespace);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }
}