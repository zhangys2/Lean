using System.Text;
using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

/// <summary>
/// Literal AddParameter reading from Roslyn syntax trees: types derived as the engine derives
/// them, named arguments, negative numbers and suffixes, "set in code" calls, duplicates,
/// partial parts and base classes in the same compiled set, and broken syntax never throwing.
/// </summary>
[TestFixture]
public class WorkspaceParametersTests
{
    private static IReadOnlyDictionary<string, byte[]> Sources(params (string Path, string Text)[] files) =>
        files.ToDictionary(file => file.Path, file => Encoding.UTF8.GetBytes(file.Text), StringComparer.Ordinal);

    private const string StrategyTemplate =
        "using QuantConnect.Algorithm.WLStyle;\n" +
        "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public sealed class MyStrategy : WLStrategyBase\n" +
        "    {\n" +
        "        protected override void Initialize(BarHistory bars)\n" +
        "        {\n" +
        "            BODY\n" +
        "        }\n" +
        "    }\n" +
        "}\n";

    private static WorkspaceParameterScan ScanBody(string body, string selectedPath = "MyStrategy.cs",
        params (string Path, string Text)[] extra)
    {
        var files = new List<(string Path, string Text)>
        {
            ("MyStrategy.cs", StrategyTemplate.Replace("BODY", body))
        };
        files.AddRange(extra);
        return WorkspaceParameters.Scan(Sources(files.ToArray()), selectedPath);
    }

    [Test]
    public void LiteralIntParametersAreEditable()
    {
        var scan = ScanBody("var fast = AddParameter(\"Fast\", 10, 5, 15, 1);\n" +
                            "var slow = AddParameter(\"Slow\", 30, 20, 50, 1);");

        Assert.That(scan.StrategyTypeName, Is.EqualTo("WorkspaceStrategies.MyStrategy"));
        Assert.That(scan.Parameters.Count, Is.EqualTo(2));
        var fast = scan.Parameters[0];
        Assert.That(fast.Name, Is.EqualTo("Fast"));
        Assert.That(fast.Type, Is.EqualTo("int"));
        Assert.That(fast.Default, Is.EqualTo("10"));
        Assert.That(fast.Min, Is.EqualTo(5m));
        Assert.That(fast.Max, Is.EqualTo(15m));
        Assert.That(fast.Step, Is.EqualTo(1m));
        Assert.That(fast.Editable, Is.True);
        Assert.That(fast.Reason, Is.Null);
    }

    [Test]
    public void DecimalDoubleNegativeAndSuffixedLiteralsDeriveEngineTypes()
    {
        var scan = ScanBody(
            "var a = AddParameter(\"Dec\", 2.5m, -1m, 10m, 0.5m);\n" +
            "var b = AddParameter(\"Dbl\", 0.2, 0.0, 1.0, 0.05);\n" +
            "var c = AddParameter(\"Neg\", -5, -10, 10, 1);\n" +
            "var d = AddParameter(\"Hex\", 0x10, 0x1, 0xFF, 0x1);\n" +
            "var e = AddParameter(\"Us\", 1_000, 0, 2_000, 1);\n" +
            "var f = AddParameter(\"Exp\", 1e2, 0.0, 1e3, 1.0);");

        var byName = scan.Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);
        Assert.That(byName["Dec"].Type, Is.EqualTo("decimal"));
        Assert.That(byName["Dec"].Default, Is.EqualTo("2.5"));
        Assert.That(byName["Dec"].Min, Is.EqualTo(-1m));
        Assert.That(byName["Dbl"].Type, Is.EqualTo("double"));
        Assert.That(byName["Dbl"].Default, Is.EqualTo("0.2"));
        Assert.That(byName["Neg"].Type, Is.EqualTo("int"));
        Assert.That(byName["Neg"].Default, Is.EqualTo("-5"));
        Assert.That(byName["Neg"].Min, Is.EqualTo(-10m));
        Assert.That(byName["Hex"].Default, Is.EqualTo("16"));
        Assert.That(byName["Hex"].Max, Is.EqualTo(255m));
        Assert.That(byName["Us"].Default, Is.EqualTo("1000"));
        Assert.That(byName["Exp"].Type, Is.EqualTo("double"));
        Assert.That(byName["Exp"].Default, Is.EqualTo("100"));
        Assert.That(scan.Parameters.All(p => p.Editable), Is.True);
    }

    [Test]
    public void NamedArgumentsMapToTheirSlots()
    {
        var scan = ScanBody("var x = AddParameter(\"P\", defaultValue: 10, step: 1, minValue: 5, maxValue: 15);");

        Assert.That(scan.Parameters.Count, Is.EqualTo(1));
        var parameter = scan.Parameters[0];
        Assert.That(parameter.Name, Is.EqualTo("P"));
        Assert.That(parameter.Default, Is.EqualTo("10"));
        Assert.That(parameter.Min, Is.EqualTo(5m));
        Assert.That(parameter.Max, Is.EqualTo(15m));
        Assert.That(parameter.Step, Is.EqualTo(1m));
        Assert.That(parameter.Editable, Is.True);
    }

    [Test]
    public void NonLiteralArgumentIsSetInCode()
    {
        var scan = ScanBody("var period = 10;\n" +
                            "var x = AddParameter(\"P\", period, 5, 15, 1);");

        Assert.That(scan.Parameters.Count, Is.EqualTo(1));
        Assert.That(scan.Parameters[0].Name, Is.EqualTo("P"));
        Assert.That(scan.Parameters[0].Editable, Is.False);
        Assert.That(scan.Parameters[0].Reason, Is.EqualTo(WorkspaceParameters.SetInCodeReason));
    }

    [Test]
    public void CallsInsideLoopConditionLambdaAndLocalFunctionAreSetInCode()
    {
        var scan = ScanBody(
            "for (var i = 0; i < 2; i++) { var a = AddParameter(\"Loop\", 10, 5, 15, 1); }\n" +
            "if (bars.Close > 0) { var b = AddParameter(\"If\", 10, 5, 15, 1); }\n" +
            "System.Func<int> f = () => AddParameter(\"Lambda\", 10, 5, 15, 1);\n" +
            "int Local() { return AddParameter(\"Local\", 10, 5, 15, 1); }\n" +
            "var ok = AddParameter(\"Ok\", 10, 5, 15, 1);");

        var byName = scan.Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);
        Assert.That(byName.Count, Is.EqualTo(5));
        foreach (var name in new[] { "Loop", "If", "Lambda", "Local" })
        {
            Assert.That(byName[name].Editable, Is.False, name);
            Assert.That(byName[name].Reason, Is.EqualTo(WorkspaceParameters.SetInCodeReason), name);
        }
        Assert.That(byName["Ok"].Editable, Is.True);
    }

    [Test]
    public void DuplicateNamesCollapseToOneNotEditableRow()
    {
        var scan = ScanBody("var a = AddParameter(\"P\", 10, 5, 15, 1);\n" +
                            "var b = AddParameter(\"P\", 10, 5, 15, 1);");

        Assert.That(scan.Parameters.Count, Is.EqualTo(1), "one row per exact name");
        Assert.That(scan.Parameters[0].Editable, Is.False);
        Assert.That(scan.Parameters[0].Reason, Is.EqualTo(WorkspaceParameters.DuplicateReason));
    }

    [Test]
    public void CaseDifferingNamesAreListedSeparatelyNotEditableWithAReason()
    {
        // The engine treats "Fast" and "fast" as two distinct parameters (ordinal names).
        var scan = ScanBody("var a = AddParameter(\"Fast\", 10, 5, 15, 1);\n" +
                            "var b = AddParameter(\"fast\", 5, 1, 20, 1);");

        Assert.That(scan.Parameters.Count, Is.EqualTo(2));
        Assert.That(scan.Parameters.Select(p => p.Name),
            Is.EqualTo(new[] { "Fast", "fast" }));
        foreach (var parameter in scan.Parameters)
        {
            Assert.That(parameter.Editable, Is.False, parameter.Name);
            Assert.That(parameter.Reason, Is.EqualTo(WorkspaceParameters.CaseCollisionReason), parameter.Name);
        }
    }

    [Test]
    public void ExplicitTypeArgumentSetsTheParameterType()
    {
        var scan = ScanBody(
            "var a = AddParameter<decimal>(\"Dec\", 2, 0, 10, 1);\n" +
            "var b = AddParameter<double>(\"Dbl\", 2, 0.5, 10, 1);\n" +
            "var c = this.AddParameter<int>(\"Int\", 2, 0, 10, 1);\n" +
            "var d = AddParameter<float>(\"Flt\", 2, 0, 10, 1);\n" +
            "var e = AddParameter<int>(\"Bad\", 2.5, 0, 10, 1);");

        var byName = scan.Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);
        Assert.That(byName["Dec"].Type, Is.EqualTo("decimal"));
        Assert.That(byName["Dec"].Editable, Is.True);
        Assert.That(byName["Dec"].Default, Is.EqualTo("2"));
        Assert.That(byName["Dbl"].Type, Is.EqualTo("double"));
        Assert.That(byName["Dbl"].Editable, Is.True);
        Assert.That(byName["Int"].Type, Is.EqualTo("int"));
        Assert.That(byName["Int"].Editable, Is.True);
        // An explicit type the engine does not support is not editable.
        Assert.That(byName["Flt"].Editable, Is.False);
        Assert.That(byName["Flt"].Reason, Is.EqualTo(WorkspaceParameters.UnsupportedTypeReason));
        // A literal that does not convert to the explicit type would not compile.
        Assert.That(byName["Bad"].Editable, Is.False);
        Assert.That(byName["Bad"].Reason, Is.EqualTo(WorkspaceParameters.MixedTypesReason));
    }

    [Test]
    public void MixedLiteralsFollowCSharpInference()
    {
        var scan = ScanBody(
            "var a = AddParameter(\"IntDouble\", 10, 5, 15, 0.5);\n" +
            "var b = AddParameter(\"IntDecimal\", 10, 5, 15, 1m);\n" +
            "var c = AddParameter(\"DoubleDecimal\", 10.5, 5, 15, 1m);\n" +
            "var d = AddParameter(\"Float\", 1.5f, 0f, 3f, 1f);\n" +
            "var e = AddParameter(\"Long\", 10L, 5L, 15L, 1L);");

        var byName = scan.Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);
        // int with double infers double; int with decimal infers decimal.
        Assert.That(byName["IntDouble"].Type, Is.EqualTo("double"));
        Assert.That(byName["IntDouble"].Editable, Is.True);
        Assert.That(byName["IntDouble"].Step, Is.EqualTo(0.5m));
        Assert.That(byName["IntDecimal"].Type, Is.EqualTo("decimal"));
        Assert.That(byName["IntDecimal"].Editable, Is.True);
        // double with decimal does not convert either way: inference fails, not editable.
        Assert.That(byName["DoubleDecimal"].Editable, Is.False);
        Assert.That(byName["DoubleDecimal"].Reason, Is.EqualTo(WorkspaceParameters.MixedTypesReason));
        // float and long are not engine parameter types.
        Assert.That(byName["Float"].Editable, Is.False);
        Assert.That(byName["Float"].Reason, Is.EqualTo(WorkspaceParameters.UnsupportedTypeReason));
        Assert.That(byName["Long"].Editable, Is.False);
        Assert.That(byName["Long"].Reason, Is.EqualTo(WorkspaceParameters.UnsupportedTypeReason));
    }

    [Test]
    public void OnlyBareThisAndBaseCallsCount()
    {
        var scan = ScanBody(
            "var a = AddParameter(\"Bare\", 10, 5, 15, 1);\n" +
            "var b = this.AddParameter(\"This\", 10, 5, 15, 1);\n" +
            "var c = base.AddParameter(\"Base\", 10, 5, 15, 1);\n" +
            "var d = other.AddParameter(\"Other\", 10, 5, 15, 1);\n" +
            "var e = Other.Static.AddParameter(\"Static\", 10, 5, 15, 1);");

        Assert.That(scan.Parameters.Select(p => p.Name),
            Is.EqualTo(new[] { "Bare", "Base", "This" }),
            "a call on another object is not the strategy's own registration");
    }

    [Test]
    public void CallsOnTheRightOfBooleanOperatorsOrInCatchAreSetInCode()
    {
        var scan = ScanBody(
            "var flag = bars.Close > 0;\n" +
            "var a = flag && AddParameter(\"AndRight\", 10, 5, 15, 1) == 10;\n" +
            "var b = AddParameter(\"AndLeft\", 10, 5, 15, 1) == 10 && flag;\n" +
            "var c = flag || AddParameter(\"OrRight\", 10, 5, 15, 1) == 10;\n" +
            "int? maybe = null;\n" +
            "var d = maybe ?? AddParameter(\"CoalesceRight\", 10, 5, 15, 1);\n" +
            "try\n" +
            "{\n" +
            "    var e = AddParameter(\"InTry\", 10, 5, 15, 1);\n" +
            "}\n" +
            "catch (System.Exception)\n" +
            "{\n" +
            "    var f = AddParameter(\"InCatch\", 10, 5, 15, 1);\n" +
            "}");

        var byName = scan.Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);
        Assert.That(byName["AndRight"].Editable, Is.False);
        Assert.That(byName["AndRight"].Reason, Is.EqualTo(WorkspaceParameters.SetInCodeReason));
        Assert.That(byName["OrRight"].Editable, Is.False);
        Assert.That(byName["CoalesceRight"].Editable, Is.False);
        Assert.That(byName["InCatch"].Editable, Is.False);
        Assert.That(byName["InCatch"].Reason, Is.EqualTo(WorkspaceParameters.SetInCodeReason));
        // The left side of && and a plain try block are not excluded by these rules.
        Assert.That(byName["AndLeft"].Editable, Is.True);
        Assert.That(byName["InTry"].Editable, Is.True);
    }

    [Test]
    public void BaseClassInSharedSetContributesParameters()
    {
        var scan = WorkspaceParameters.Scan(Sources(
            ("MyStrategy.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                              "namespace WorkspaceStrategies\n" +
                              "{\n" +
                              "    public sealed class MyStrategy : BaseStrategy\n" +
                              "    {\n" +
                              "        protected override void Initialize(BarHistory bars)\n" +
                              "        {\n" +
                              "            var own = AddParameter(\"Own\", 10, 5, 15, 1);\n" +
                              "        }\n" +
                              "    }\n" +
                              "}\n"),
            ("shared/BaseStrategy.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                                       "namespace WorkspaceStrategies\n" +
                                       "{\n" +
                                       "    public abstract class BaseStrategy : WLStrategyBase\n" +
                                       "    {\n" +
                                       "        protected override void Initialize(BarHistory bars)\n" +
                                       "        {\n" +
                                       "            var inherited = AddParameter(\"Inherited\", 30, 20, 50, 1);\n" +
                                       "        }\n" +
                                       "    }\n" +
                                       "}\n")),
            "MyStrategy.cs");

        Assert.That(scan.StrategyTypeName, Is.EqualTo("WorkspaceStrategies.MyStrategy"));
        Assert.That(scan.Parameters.Select(p => p.Name),
            Is.EqualTo(new[] { "Inherited", "Own" }));
        Assert.That(scan.Parameters.All(p => p.Editable), Is.True);
    }

    [Test]
    public void PartialPartsAcrossFilesAreAllRead()
    {
        var scan = WorkspaceParameters.Scan(Sources(
            ("MyStrategy.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                              "namespace WorkspaceStrategies\n" +
                              "{\n" +
                              "    public sealed partial class MyStrategy : WLStrategyBase\n" +
                              "    {\n" +
                              "        protected override void Initialize(BarHistory bars)\n" +
                              "        {\n" +
                              "            var a = AddParameter(\"A\", 10, 5, 15, 1);\n" +
                              "        }\n" +
                              "    }\n" +
                              "}\n"),
            ("MyStrategy.Part2.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                                    "namespace WorkspaceStrategies\n" +
                                    "{\n" +
                                    "    public sealed partial class MyStrategy\n" +
                                    "    {\n" +
                                    "        protected override void Execute(BarHistory bars, int idx)\n" +
                                    "        {\n" +
                                    "            var b = AddParameter(\"B\", 30, 20, 50, 1);\n" +
                                    "        }\n" +
                                    "    }\n" +
                                    "}\n")),
            "MyStrategy.cs");

        Assert.That(scan.Parameters.Select(p => p.Name), Is.EqualTo(new[] { "A", "B" }));
    }

    [Test]
    public void MissingArgumentsAreNotEditable()
    {
        var scan = ScanBody("var a = AddParameter(\"P\", 10, 5);");

        Assert.That(scan.Parameters.Count, Is.EqualTo(1));
        Assert.That(scan.Parameters[0].Editable, Is.False);
        Assert.That(scan.Parameters[0].Reason, Is.EqualTo(WorkspaceParameters.MissingArgumentReason));
    }

    [Test]
    public void BrokenSyntaxNeverThrows()
    {
        var scan = WorkspaceParameters.Scan(Sources(
            ("MyStrategy.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                              "namespace WorkspaceStrategies\n" +
                              "{\n" +
                              "    public sealed class MyStrategy : WLStrategyBase\n" +
                              "    {\n" +
                              "        protected override void Initialize(BarHistory bars)\n" +
                              "        {\n" +
                              "            var a = AddParameter(\"A\", 10, 5, 15, 1);\n" +
                              "            var broken = ((\n" +
                              "        }\n" +
                              "    }\n" +
                              "}\n")),
            "MyStrategy.cs");

        Assert.That(scan.StrategyTypeName, Is.EqualTo("WorkspaceStrategies.MyStrategy"));
        Assert.That(scan.Parameters.Select(p => p.Name), Is.EqualTo(new[] { "A" }));
    }

    [Test]
    public void NoStrategyClassOrSeveralYieldEmptyParameters()
    {
        var none = WorkspaceParameters.Scan(Sources(
            ("Plain.cs", "public class Plain { }\n")), "Plain.cs");
        Assert.That(none.StrategyTypeName, Is.Null);
        Assert.That(none.Parameters, Is.Empty);

        var several = WorkspaceParameters.Scan(Sources(
            ("Two.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                       "namespace WorkspaceStrategies\n" +
                       "{\n" +
                       "    public sealed class One : WLStrategyBase { }\n" +
                       "    public sealed class Two : WLStrategyBase { }\n" +
                       "}\n")), "Two.cs");
        Assert.That(several.StrategyTypeName, Is.Null);
        Assert.That(several.Parameters, Is.Empty);
    }

    [Test]
    public void CallsInNestedClassesAreNotAttributedToTheStrategy()
    {
        var scan = ScanBody(
            "var ok = AddParameter(\"Ok\", 10, 5, 15, 1);\n" +
            "private sealed class Nested\n" +
            "{\n" +
            "    public int Value() { return AddParameter(\"Nested\", 10, 5, 15, 1); }\n" +
            "}");

        Assert.That(scan.Parameters.Select(p => p.Name), Is.EqualTo(new[] { "Ok" }));
    }

    [Test]
    public void NonLiteralNameIsNotListed()
    {
        var scan = ScanBody("var name = \"P\";\n" +
                            "var a = AddParameter(name, 10, 5, 15, 1);");

        Assert.That(scan.Parameters, Is.Empty);
    }

    [Test]
    public void BaseListOnAnyPartialPartAndPartialBaseClassesAreAllRead()
    {
        // The base list sits on the second part, and the base class itself has two parts.
        var scan = WorkspaceParameters.Scan(Sources(
            ("MyStrategy.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                              "namespace WorkspaceStrategies\n" +
                              "{\n" +
                              "    public sealed partial class MyStrategy\n" +
                              "    {\n" +
                              "        protected override void Initialize(BarHistory bars)\n" +
                              "        {\n" +
                              "            var a = AddParameter(\"A\", 10, 5, 15, 1);\n" +
                              "        }\n" +
                              "    }\n" +
                              "}\n"),
            ("MyStrategy.Part2.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                                    "namespace WorkspaceStrategies\n" +
                                    "{\n" +
                                    "    public sealed partial class MyStrategy : BaseStrategy\n" +
                                    "    {\n" +
                                    "        protected override void Execute(BarHistory bars, int idx)\n" +
                                    "        {\n" +
                                    "            var b = AddParameter(\"B\", 30, 20, 50, 1);\n" +
                                    "        }\n" +
                                    "    }\n" +
                                    "}\n"),
            ("shared/BaseStrategy.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                                       "namespace WorkspaceStrategies\n" +
                                       "{\n" +
                                       "    public abstract partial class BaseStrategy : WLStrategyBase\n" +
                                       "    {\n" +
                                       "        protected override void Initialize(BarHistory bars)\n" +
                                       "        {\n" +
                                       "            var inherited = AddParameter(\"Inherited\", 30, 20, 50, 1);\n" +
                                       "        }\n" +
                                       "    }\n" +
                                       "}\n"),
            ("shared/BaseStrategy.Part2.cs", "namespace WorkspaceStrategies\n" +
                                             "{\n" +
                                             "    public abstract partial class BaseStrategy\n" +
                                             "    {\n" +
                                             "        protected int Helper()\n" +
                                             "        {\n" +
                                             "            var more = AddParameter(\"More\", 1, 0, 10, 1);\n" +
                                             "            return more;\n" +
                                             "        }\n" +
                                             "    }\n" +
                                             "}\n")),
            "MyStrategy.cs");

        Assert.That(scan.StrategyTypeName, Is.EqualTo("WorkspaceStrategies.MyStrategy"));
        Assert.That(scan.Parameters.Select(p => p.Name),
            Is.EqualTo(new[] { "A", "B", "Inherited", "More" }));
        Assert.That(scan.Parameters.All(p => p.Editable), Is.True);
        Assert.That(scan.StrategyPartPaths, Is.EqualTo(new[] { "MyStrategy.Part2.cs", "MyStrategy.cs" }));
    }

    [Test]
    public void BaseLookupRespectsNamespacesAndNeverGuessesFromASameNamedClass()
    {
        // A qualified base name must match exactly: Library.Base is not in the set, so the
        // chain is uncertain and the strategy's own parameters are listed not editable — the
        // decoy Base in shared/** is never guessed.
        var qualified = WorkspaceParameters.Scan(Sources(
            ("MyStrategy.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                              "namespace WorkspaceStrategies\n" +
                              "{\n" +
                              "    public sealed class MyStrategy : Library.Base\n" +
                              "    {\n" +
                              "        protected override void Initialize(BarHistory bars)\n" +
                              "        {\n" +
                              "            var own = AddParameter(\"Own\", 10, 5, 15, 1);\n" +
                              "        }\n" +
                              "    }\n" +
                              "}\n"),
            ("shared/Base.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                               "namespace WorkspaceStrategies\n" +
                               "{\n" +
                               "    public abstract class Base : WLStrategyBase\n" +
                               "    {\n" +
                               "        protected override void Initialize(BarHistory bars)\n" +
                               "        {\n" +
                               "            var decoy = AddParameter(\"Decoy\", 1, 0, 10, 1);\n" +
                               "        }\n" +
                               "    }\n" +
                               "}\n")),
            "MyStrategy.cs");

        Assert.That(qualified.StrategyTypeName, Is.EqualTo("WorkspaceStrategies.MyStrategy"));
        Assert.That(qualified.Parameters.Select(p => p.Name), Is.EqualTo(new[] { "Own" }),
            "the decoy's parameters are not guessed");
        Assert.That(qualified.Parameters[0].Editable, Is.False);
        Assert.That(qualified.Parameters[0].Reason, Is.EqualTo(WorkspaceParameters.BaseChainReason));

        // An unqualified name resolves through the file's using lines.
        var viaUsing = WorkspaceParameters.Scan(Sources(
            ("MyStrategy.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                              "using Library;\n" +
                              "namespace WorkspaceStrategies\n" +
                              "{\n" +
                              "    public sealed class MyStrategy : Base\n" +
                              "    {\n" +
                              "        protected override void Initialize(BarHistory bars)\n" +
                              "        {\n" +
                              "            var own = AddParameter(\"Own\", 10, 5, 15, 1);\n" +
                              "        }\n" +
                              "    }\n" +
                              "}\n"),
            ("shared/Base.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                               "namespace Library\n" +
                               "{\n" +
                               "    public abstract class Base : WLStrategyBase\n" +
                               "    {\n" +
                               "        protected override void Initialize(BarHistory bars)\n" +
                               "        {\n" +
                               "            var inherited = AddParameter(\"Inherited\", 30, 20, 50, 1);\n" +
                               "        }\n" +
                               "    }\n" +
                               "}\n")),
            "MyStrategy.cs");

        Assert.That(viaUsing.StrategyTypeName, Is.EqualTo("WorkspaceStrategies.MyStrategy"));
        Assert.That(viaUsing.Parameters.Select(p => p.Name), Is.EqualTo(new[] { "Inherited", "Own" }));
        Assert.That(viaUsing.Parameters.All(p => p.Editable), Is.True);

        // An unqualified name also resolves through enclosing namespaces.
        var viaEnclosing = WorkspaceParameters.Scan(Sources(
            ("MyStrategy.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                              "namespace Outer\n" +
                              "{\n" +
                              "    namespace Inner\n" +
                              "    {\n" +
                              "        public sealed class MyStrategy : Base\n" +
                              "        {\n" +
                              "            protected override void Initialize(BarHistory bars)\n" +
                              "            {\n" +
                              "                var own = AddParameter(\"Own\", 10, 5, 15, 1);\n" +
                              "            }\n" +
                              "        }\n" +
                              "    }\n" +
                              "}\n"),
            ("shared/Base.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                               "namespace Outer\n" +
                               "{\n" +
                               "    public abstract class Base : WLStrategyBase\n" +
                               "    {\n" +
                               "        protected override void Initialize(BarHistory bars)\n" +
                               "        {\n" +
                               "            var inherited = AddParameter(\"Inherited\", 30, 20, 50, 1);\n" +
                               "        }\n" +
                               "    }\n" +
                               "}\n")),
            "MyStrategy.cs");

        Assert.That(viaEnclosing.Parameters.Select(p => p.Name), Is.EqualTo(new[] { "Inherited", "Own" }));

        // Two in-set classes with the same simple name, both reachable: ambiguous, so the
        // chain is uncertain rather than guessed.
        var ambiguous = WorkspaceParameters.Scan(Sources(
            ("MyStrategy.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                              "using Library;\n" +
                              "namespace WorkspaceStrategies\n" +
                              "{\n" +
                              "    public sealed class MyStrategy : Base\n" +
                              "    {\n" +
                              "        protected override void Initialize(BarHistory bars)\n" +
                              "        {\n" +
                              "            var own = AddParameter(\"Own\", 10, 5, 15, 1);\n" +
                              "        }\n" +
                              "    }\n" +
                              "}\n"),
            ("shared/Base.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                               "namespace Library\n" +
                               "{\n" +
                               "    public abstract class Base : WLStrategyBase\n" +
                               "    {\n" +
                               "        protected override void Initialize(BarHistory bars)\n" +
                               "        {\n" +
                               "            var decoy = AddParameter(\"Decoy\", 1, 0, 10, 1);\n" +
                               "        }\n" +
                               "    }\n" +
                               "}\n"),
            ("shared/Base2.cs", "using QuantConnect.Algorithm.WLStyle;\n" +
                                "namespace WorkspaceStrategies\n" +
                                "{\n" +
                                "    public abstract class Base : WLStrategyBase\n" +
                                "    {\n" +
                               "        protected override void Initialize(BarHistory bars)\n" +
                               "        {\n" +
                               "            var decoy2 = AddParameter(\"Decoy2\", 1, 0, 10, 1);\n" +
                               "        }\n" +
                               "    }\n" +
                               "}\n")),
            "MyStrategy.cs");

        Assert.That(ambiguous.StrategyTypeName, Is.EqualTo("WorkspaceStrategies.MyStrategy"));
        Assert.That(ambiguous.Parameters.Select(p => p.Name), Is.EqualTo(new[] { "Own" }));
        Assert.That(ambiguous.Parameters[0].Editable, Is.False);
        Assert.That(ambiguous.Parameters[0].Reason, Is.EqualTo(WorkspaceParameters.BaseChainReason));
    }
}
