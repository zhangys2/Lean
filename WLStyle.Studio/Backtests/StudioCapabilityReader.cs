using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// Reads the P5-G capability declaration from assembly metadata with
/// <see cref="System.Reflection.Metadata"/> only. No assembly is loaded and no user code runs.
/// Every failure (missing/unreadable file, <see cref="BadImageFormatException"/>, missing attribute,
/// version mismatch) is reported as "not declared" so the catalog fails closed to "unknown".
/// </summary>
public static class StudioCapabilityReader
{
    public const string AttributeFullName = "QuantConnect.Algorithm.WLStyle.WLStudioCapabilitiesAttribute";
    public const string AttributeName = "WLStudioCapabilitiesAttribute";

    /// <summary>
    /// Reads the strategy's <c>WLStudioCapabilitiesAttribute</c> keys. Returns false (fail closed)
    /// when the file is missing/unreadable, the type is absent, the attribute is missing, or the
    /// declared version does not match <paramref name="expectedVersion"/>.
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
            using var peReader = new PEReader(new MemoryStream(File.ReadAllBytes(assemblyPath), writable: false));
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
            foreach (var handle in type.GetCustomAttributes())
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
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                            or BadImageFormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// True only when the engine's WLStyle assembly exposes the capability attribute type. Any
    /// missing/unreadable/invalid file returns false (fail closed).
    /// </summary>
    public static bool HasEngineContract(string engineAssemblyPath)
    {
        if (string.IsNullOrEmpty(engineAssemblyPath) || !File.Exists(engineAssemblyPath))
        {
            return false;
        }
        try
        {
            using var peReader = new PEReader(new MemoryStream(File.ReadAllBytes(engineAssemblyPath), writable: false));
            if (!peReader.HasMetadata)
            {
                return false;
            }
            var reader = peReader.GetMetadataReader();
            foreach (var handle in reader.TypeDefinitions)
            {
                if (IsCapabilityAttributeType(reader, reader.GetTypeDefinition(handle)))
                {
                    return true;
                }
            }
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                            or BadImageFormatException or ArgumentException)
        {
            return false;
        }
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
                return IsCapabilityAttributeType(reader,
                    reader.GetTypeDefinition(constructor.GetDeclaringType()));
            case HandleKind.MemberReference:
                // The attribute type lives in another assembly: the constructor is a MemberRef.
                var parent = reader.GetMemberReference((MemberReferenceHandle)constructorHandle).Parent;
                return parent.Kind == HandleKind.TypeReference
                    && string.Equals(reader.GetString(reader.GetTypeReference((TypeReferenceHandle)parent).Name),
                        AttributeName, StringComparison.Ordinal);
            default:
                return false;
        }
    }

    private static bool IsCapabilityAttributeType(MetadataReader reader, TypeDefinition type) =>
        string.Equals(reader.GetString(type.Name), AttributeName, StringComparison.Ordinal);

    private static bool TryDecodeAttribute(MetadataReader reader, CustomAttribute attribute,
        int expectedVersion, out IReadOnlyList<string> keys)
    {
        keys = Array.Empty<string>();
        var blob = reader.GetBlobReader(attribute.Value);
        if (blob.RemainingBytes < 2)
        {
            return false;
        }
        if (blob.ReadUInt16() != 0x0001)
        {
            return false; // bad prolog
        }
        // Fixed arguments use their declared type encoding: int32 is a 4-byte little-endian value,
        // and the params array length is a 4-byte little-endian count (SerString elements follow).
        if (blob.RemainingBytes < 8)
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