using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

/// <summary>
/// A minimal stand-in for the engine assembly, emitted once per test run and written under
/// ~/tmp (never /tmp), so the semantic source analysis binds against a real
/// QuantConnect.Algorithm.WLStyle identity without loading any engine code. It mirrors the real
/// signatures the analysis relies on (Algorithm.WLStyle/WLStrategyBase.cs): WLStrategyBase with
/// AddParameter&lt;T&gt;(string, T, T, T, T) where T : struct, IConvertible, and the Initialize /
/// Execute overrides the test strategies override.
/// </summary>
public static class StubEngine
{
    private const string Source = """
        using System;
        namespace QuantConnect.Algorithm.WLStyle
        {
            public sealed class Symbol
            {
                public string Value => string.Empty;
            }

            public sealed class BarHistory
            {
                public double Close => 0.0;
                public Symbol Symbol => new Symbol();
            }

            public abstract class WLStrategyBase
            {
                public virtual void Initialize() { }
                protected virtual void Initialize(BarHistory bars) { }
                protected virtual void Execute(BarHistory bars, int idx) { }
                protected T AddParameter<T>(string name, T defaultValue, T minValue, T maxValue, T step)
                    where T : struct, IConvertible => defaultValue;
            }
        }
        """;

    private static readonly Lazy<string> AssemblyPath =
        new(Emit, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The path of the emitted stub assembly.</summary>
    public static string Path => AssemblyPath.Value;

    /// <summary>The run-reference path list a <see cref="CompileOptions"/> can use.</summary>
    public static string[] ReferencePaths => new[] { Path };

    /// <summary>The analysis references: the .NET reference set plus the stub engine.</summary>
    public static IReadOnlyList<MetadataReference> References =>
        StrategySemantics.AnalysisReferences(ReferencePaths);

    private static string Emit()
    {
        var directory = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "tmp", "lean-p5", "stub-engine");
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, "QuantConnect.Algorithm.WLStyle.dll");
        var tree = CSharpSyntaxTree.ParseText(Source, path: "StubEngine.cs");
        var compilation = CSharpCompilation.Create("QuantConnect.Algorithm.WLStyle",
            new[] { tree }, StrategySemantics.DotNetReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        if (!result.Success)
        {
            throw new InvalidOperationException("stub engine emit failed: " + string.Join(";",
                result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                    .Select(diagnostic => diagnostic.ToString())));
        }
        File.WriteAllBytes(path, stream.ToArray());
        return path;
    }
}
