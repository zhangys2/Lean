using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class StrategyCatalogBytesTests
{
    [Test]
    public void DescribeFromBytesAppliesTheSameRulesToGivenBytes()
    {
        var roots = BacktestTestSupport.NewScratch("catalog-bytes");
        var resolver = new Security.RootedPathResolver(roots.Paths);
        var catalog = new StrategyCatalog(roots.Paths, resolver, BacktestTestSupport.FixtureOptions());
        var bytes = File.ReadAllBytes(Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll"));

        var sma = catalog.DescribeFromBytes(bytes, "QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle");
        Assert.NotNull(sma);
        Assert.AreEqual(StrategyCatalog.Digest(bytes), sma!.BuildDigest);
        Assert.IsTrue(sma.Runnable);
        Assert.IsTrue(sma.Capabilities.First(capability => capability.Key == SettingKeys.Cash).Applicable,
            "base keys are applicable under the engine contract");

        // Opt-in keys come from the attribute in these exact bytes.
        var studio = catalog.DescribeFromBytes(bytes, "QuantConnect.Algorithm.CSharp.WLStyle.StudioSmaCrossWLStyle");
        Assert.NotNull(studio);
        Assert.IsTrue(studio!.Capabilities.First(capability => capability.Key == SettingKeys.Symbols).Applicable);
        Assert.AreEqual(StrategyCatalog.Digest(bytes), studio.BuildDigest);

        // Fail closed: unknown type, invalid bytes, missing name.
        Assert.IsNull(catalog.DescribeFromBytes(bytes, "QuantConnect.Algorithm.CSharp.WLStyle.NoSuchType"));
        Assert.IsNull(catalog.DescribeFromBytes(new byte[] { 1, 2, 3 }, "Anything.At.All"));
        Assert.IsNull(catalog.DescribeFromBytes(bytes, null));
        Assert.IsNull(catalog.DescribeFromBytes(null, "QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle"));
    }

    [Test]
    public void DescribeFromBytesUsesNoNameKeyedTablesWhileListKeepsThem()
    {
        var roots = BacktestTestSupport.NewScratch("catalog-bytes-tables");
        var resolver = new Security.RootedPathResolver(roots.Paths);
        var catalog = new StrategyCatalog(roots.Paths, resolver, BacktestTestSupport.FixtureOptions());
        var bytes = File.ReadAllBytes(Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll"));
        const string typeName = "QuantConnect.Algorithm.CSharp.WLStyle.WLParityDemo";

        // The built-in catalog entry keeps its published, name-keyed settings.
        var builtIn = catalog.Find(typeName);
        Assert.NotNull(builtIn, "the fixture build must contain the built-in strategy");
        Assert.AreEqual("2010-01-01",
            builtIn!.Capabilities.First(capability => capability.Key == SettingKeys.Start).FixedValue);
        Assert.AreEqual("iwm,qqq,spy",
            builtIn.Capabilities.First(capability => capability.Key == SettingKeys.Symbols).FixedValue);
        Assert.AreEqual(1m, builtIn.StandaloneMarginFactor);
        Assert.IsNotEmpty(builtIn.Parameters);

        // The same type described from bytes (a workspace build) uses none of the name-keyed
        // tables: no fixed settings, no standalone margin, no declared defaults or sidecar.
        var workspace = catalog.DescribeFromBytes(bytes, typeName);
        Assert.NotNull(workspace);
        foreach (var capability in workspace!.Capabilities)
        {
            Assert.IsNull(capability.FixedValue,
                $"{capability.Key} must not inherit the built-in's published value");
        }
        Assert.IsNull(workspace.StandaloneMarginFactor);
        Assert.IsEmpty(workspace.Parameters);
        // Facts from the bytes and the engine contract still apply.
        Assert.AreEqual(StrategyCatalog.Digest(bytes), workspace.BuildDigest);
        Assert.IsTrue(workspace.Runnable);
        Assert.IsTrue(workspace.Capabilities.First(capability => capability.Key == SettingKeys.Cash).Applicable,
            "base keys stay applicable under the engine contract");
    }

    /// <summary>
    /// C1: the capability attribute is inherited (AttributeUsage Inherited = true), so a declaration
    /// on a base class defined in the same assembly must be found by the metadata read the run gate
    /// uses — the same declaration the semantic-model read of the parameters endpoint already
    /// walks, so the page and the run agree. Proved on a compiled strategy whose
    /// [WLStudioCapabilities] sits on an abstract base in shared/: the reader finds the keys, the
    /// descriptor built from these exact bytes marks the opt-in key applicable, and the run sends
    /// the override the page enabled.
    /// </summary>
    [Test]
    public void InheritedCapabilityAttributeOnASameAssemblyBaseReachesTheRunGate()
    {
        var release = Path.Combine(BacktestTestSupport.RepoRoot, "Launcher", "bin", "Release");
        var engineDlls = new[]
            {
                "QuantConnect.Algorithm.WLStyle.dll", "QuantConnect.Algorithm.Framework.dll",
                "QuantConnect.Algorithm.dll", "QuantConnect.Common.dll", "QuantConnect.Indicators.dll"
            }
            .Select(name => Path.Combine(release, name)).ToArray();
        if (engineDlls.Any(path => !File.Exists(path)))
        {
            Assert.Inconclusive("Release solution not built");
        }

        var sources = new Dictionary<string, byte[]>
        {
            ["shared/Base.cs"] = Encoding.UTF8.GetBytes(
                "using QuantConnect;\nusing QuantConnect.Algorithm.WLStyle;\nusing QuantConnect.Data;\n" +
                "namespace WorkspaceStrategies\n{\n" +
                "    [WLStudioCapabilities(1, \"wl-symbols\")]\n" +
                "    public abstract class SharedBase : WLStrategyBase\n    {\n" +
                "        public override void Initialize()\n        {\n" +
                "            SetStartDate(2013, 10, 7);\n            SetEndDate(2013, 10, 11);\n" +
                "            SetCash(100000);\n            AddEquity(\"SPY\", Resolution.Minute);\n        }\n" +
                "        protected override void Initialize(BarHistory bars) { }\n" +
                "        protected override void Execute(BarHistory bars, int idx) { }\n    }\n}\n"),
            ["Derived.cs"] = Encoding.UTF8.GetBytes(
                "namespace WorkspaceStrategies\n{\n" +
                "    public sealed class DerivedStrategy : SharedBase\n    {\n    }\n}\n")
        };
        var compilation = StrategySemantics.Compile(sources,
            StrategySemantics.AnalysisReferences(engineDlls), "Release");
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.IsTrue(emit.Success,
            string.Join("; ", emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
        var bytes = stream.ToArray();
        const string typeName = "WorkspaceStrategies.DerivedStrategy";

        Assert.IsTrue(StudioCapabilityReader.TryReadOptInKeys(bytes, typeName,
                StrategyCatalog.P5GContractVersion, out var keys),
            "the run gate's metadata read finds the attribute declared on the same-assembly base class");
        CollectionAssert.AreEqual(new[] { "wl-symbols" }, keys);

        var roots = BacktestTestSupport.NewScratch("catalog-inherited");
        var resolver = new Security.RootedPathResolver(roots.Paths);
        var catalog = new StrategyCatalog(roots.Paths, resolver, BacktestTestSupport.FixtureOptions());
        var descriptor = catalog.DescribeFromBytes(bytes, typeName);
        Assert.NotNull(descriptor, "the compiled strategy is describable from its own bytes");
        Assert.IsTrue(descriptor!.Capabilities.First(capability => capability.Key == SettingKeys.Symbols).Applicable,
            "the run gate's descriptor marks the inherited opt-in key applicable");
        var settings = new BacktestSettings
        {
            Strategy = typeName, Dataset = "local-lean", Symbols = new[] { "SPY" }
        };
        var passed = BacktestValidation.PassedParameters(settings, descriptor);
        Assert.AreEqual("SPY", passed[SettingKeys.Symbols],
            "the run sends the symbol override the inherited declaration enables");
    }

    /// <summary>
    /// C1 proof that the built-in catalogue does not change: the base-chain walk must find exactly
    /// what the old own-type-only read found for every built-in strategy. Each type is read twice —
    /// once with the production reader (which now walks same-assembly base types) and once with an
    /// independent own-attributes-only read implemented here — and the two must agree for every
    /// type, with at least one declaring type so the proof is not vacuous.
    /// </summary>
    [Test]
    public void TheInheritedAttributeWalkDoesNotChangeTheBuiltInCatalogue()
    {
        var roots = BacktestTestSupport.NewScratch("catalog-unchanged");
        var bytes = File.ReadAllBytes(Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll"));
        var names = StrategyCatalog.ReadStrategyTypeNames(bytes);
        Assert.IsNotEmpty(names);
        var declaring = 0;
        foreach (var name in names)
        {
            var walked = StudioCapabilityReader.TryReadOptInKeys(bytes, name,
                StrategyCatalog.P5GContractVersion, out var walkedKeys);
            var direct = TryReadOwnAttributeKeys(bytes, name, StrategyCatalog.P5GContractVersion, out var directKeys);
            Assert.AreEqual(direct, walked,
                $"{name}: the base-chain walk must not change what the own-type read found");
            if (walked)
            {
                CollectionAssert.AreEqual(directKeys, walkedKeys, name);
                declaring++;
            }
        }
        Assert.Greater(declaring, 0,
            "the proof is non-vacuous: at least one built-in declares the capability attribute");
    }

    /// <summary>
    /// The pre-C1 read, implemented independently here: the capability attribute among the type's
    /// OWN custom attributes only (no base chain), decoded with the same blob layout. Used to prove
    /// the walked read changes nothing for the built-ins.
    /// </summary>
    private static bool TryReadOwnAttributeKeys(byte[] assembly, string typeName, int expectedVersion,
        out IReadOnlyList<string> keys)
    {
        keys = Array.Empty<string>();
        using var peReader = new PEReader(new MemoryStream(assembly, writable: false));
        if (!peReader.HasMetadata)
        {
            return false;
        }
        var reader = peReader.GetMetadataReader();
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            var name = reader.GetString(type.Name);
            var ns = reader.GetString(type.Namespace);
            var fullName = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
            if (!string.Equals(fullName, typeName, StringComparison.Ordinal))
            {
                continue;
            }
            foreach (var attributeHandle in type.GetCustomAttributes())
            {
                var attribute = reader.GetCustomAttribute(attributeHandle);
                if (!IsCapabilityConstructor(reader, attribute.Constructor))
                {
                    continue;
                }
                var blob = reader.GetBlobReader(attribute.Value);
                if (blob.RemainingBytes < 10 || blob.ReadUInt16() != 0x0001)
                {
                    return false;
                }
                if (blob.ReadInt32() != expectedVersion)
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
            return false;
        }
        return false;
    }

    private static bool IsCapabilityConstructor(MetadataReader reader, EntityHandle constructorHandle)
    {
        switch (constructorHandle.Kind)
        {
            case HandleKind.MethodDefinition:
                var constructor = reader.GetMethodDefinition((MethodDefinitionHandle)constructorHandle);
                return IsCapabilityType(reader, reader.GetTypeDefinition(constructor.GetDeclaringType()));
            case HandleKind.MemberReference:
                var parent = reader.GetMemberReference((MemberReferenceHandle)constructorHandle).Parent;
                if (parent.Kind != HandleKind.TypeReference)
                {
                    return false;
                }
                var reference = reader.GetTypeReference((TypeReferenceHandle)parent);
                if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference)
                {
                    return false;
                }
                var scope = reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
                return string.Equals(reader.GetString(reference.Namespace), StudioCapabilityReader.AttributeNamespace,
                        StringComparison.Ordinal)
                    && string.Equals(reader.GetString(reference.Name), StudioCapabilityReader.AttributeName,
                        StringComparison.Ordinal)
                    && string.Equals(reader.GetString(scope.Name), StudioCapabilityReader.AttributeAssembly,
                        StringComparison.Ordinal);
            default:
                return false;
        }
    }

    private static bool IsCapabilityType(MetadataReader reader, TypeDefinition type)
    {
        if (!string.Equals(reader.GetString(type.Namespace), StudioCapabilityReader.AttributeNamespace,
                StringComparison.Ordinal)
            || !string.Equals(reader.GetString(type.Name), StudioCapabilityReader.AttributeName,
                StringComparison.Ordinal))
        {
            return false;
        }
        var assembly = reader.GetAssemblyDefinition();
        return string.Equals(reader.GetString(assembly.Name), StudioCapabilityReader.AttributeAssembly,
            StringComparison.Ordinal);
    }
}
