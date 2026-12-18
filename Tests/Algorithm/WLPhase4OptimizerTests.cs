/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using NUnit.Framework;
using QuantConnect;
using QuantConnect.Algorithm.CSharp.WLStyle;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Configuration;
using QuantConnect.Logging;
using QuantConnect.Optimizer;
using QuantConnect.Optimizer.Launcher;
using QuantConnect.Optimizer.Objectives;
using QuantConnect.Optimizer.Parameters;
using QuantConnect.Orders;
using QuantConnect.Util;
using QuantConnect.Tests;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
    [NonParallelizable]
    public class WLPhase4OptimizerTests
    {
        [Test]
        public void WalkForwardPlansJanToFebSlidingWindows()
        {
            var windows = WLWalkForward.Plan(new WLWalkForwardOptions
            {
                Start = new DateTime(2024, 1, 1),
                EndExclusive = new DateTime(2024, 3, 2),
                InSampleDays = 31,
                OutOfSampleDays = 14,
                StrideDays = 14
            });

            Assert.GreaterOrEqual(windows.Count, 2);
            var first = windows[0];
            var second = windows[1];
            Assert.AreEqual(new DateTime(2024, 1, 1), first.InSampleStart);
            Assert.AreEqual(new DateTime(2024, 2, 1), first.InSampleEndExclusive);
            Assert.AreEqual(new DateTime(2024, 1, 31), first.LeanInSampleEndInclusive);
            Assert.AreEqual(new DateTime(2024, 2, 1), first.OutOfSampleStart);
            Assert.AreEqual(new DateTime(2024, 2, 15), first.OutOfSampleEndExclusive);
            Assert.AreEqual(new DateTime(2024, 2, 14), first.LeanOutOfSampleEndInclusive);
            Assert.AreEqual(new DateTime(2024, 2, 15), second.OutOfSampleStart);
        }

        [Test]
        public void WalkForwardExpandingGrowsInSampleFromFixedStart()
        {
            var windows = WLWalkForward.Plan(new WLWalkForwardOptions
            {
                Start = new DateTime(2024, 1, 1),
                EndExclusive = new DateTime(2024, 3, 20),
                InSampleDays = 10,
                OutOfSampleDays = 5,
                StrideDays = 5,
                Mode = WLWalkForwardIsMode.Expanding
            });

            Assert.GreaterOrEqual(windows.Count, 2);
            Assert.AreEqual(new DateTime(2024, 1, 1), windows[0].InSampleStart);
            Assert.AreEqual(new DateTime(2024, 1, 1), windows[1].InSampleStart);
            Assert.Less(windows[0].InSampleEndExclusive, windows[1].InSampleEndExclusive);
        }

        [Test]
        public void WalkForwardFirstOosPercentLookaheadKeepsLaterSlidingWindows()
        {
            var windows = WLWalkForward.Plan(new WLWalkForwardOptions
            {
                Start = new DateTime(2024, 1, 1),
                EndExclusive = new DateTime(2024, 1, 31),
                InSampleDays = 10,
                OutOfSampleDays = 5,
                StrideDays = 10,
                FirstOutOfSamplePercent = 100
            });

            Assert.AreEqual(2, windows.Count);
            Assert.AreEqual(15, (windows[0].OutOfSampleEndExclusive - windows[0].OutOfSampleStart).Days);
            Assert.AreEqual(new DateTime(2024, 1, 11), windows[1].InSampleStart);
            Assert.AreEqual(5, (windows[1].OutOfSampleEndExclusive - windows[1].OutOfSampleStart).Days);
        }

        [Test]
        public void WalkForwardFirstOosPercentLookaheadKeepsLaterExpandingWindows()
        {
            var windows = WLWalkForward.Plan(new WLWalkForwardOptions
            {
                Start = new DateTime(2024, 1, 1),
                EndExclusive = new DateTime(2024, 1, 31),
                InSampleDays = 10,
                OutOfSampleDays = 5,
                StrideDays = 10,
                Mode = WLWalkForwardIsMode.Expanding,
                FirstOutOfSamplePercent = 100
            });

            Assert.AreEqual(2, windows.Count);
            Assert.AreEqual(new DateTime(2024, 1, 1), windows[1].InSampleStart);
            Assert.AreEqual(new DateTime(2024, 1, 21), windows[1].InSampleEndExclusive);
        }

        [Test]
        public void OptimizationTableHandlesMissingFailureAndNonNumericMetrics()
        {
            var options = new WLTableOptions
            {
                MetricColumns = new[] { "Statistics.Net Profit", "Statistics.WL_OosSpike", "Statistics.Total Orders" },
                ObjectiveColumn = "Statistics.Sharpe Ratio",
                MaximizeObjective = true
            };

            var okJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1.2\",\"Net Profit\":\"5%\",\"WL_OosSpike\":\"42\",\"Total Orders\":\"2\",\"OrderListHash\":\"abc\"}}";
            var badObjectiveJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"not-a-number\",\"OrderListHash\":\"def\"}}";
            var rows = new[]
            {
                WLRunRow.FromBacktestResult("run-b", new ParameterSet(2, new Dictionary<string, string> { { "Period", "3" } }), null, options),
                WLRunRow.FromBacktestResult("run-a", new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } }), okJson, options),
                WLRunRow.FromBacktestResult("run-c", new ParameterSet(3, new Dictionary<string, string> { { "Period", "2" } }), badObjectiveJson, options),
            };

            var ranked = WLOptimizationTable.RankRows(options, rows);
            Assert.AreEqual("run-a", ranked[0].RunId);
            Assert.AreEqual("failed", ranked.Single(row => row.RunId == "run-b").ProcessStatus);
            Assert.IsNull(ranked.Single(row => row.RunId == "run-c").ObjectiveValue);
            Assert.AreEqual("42", ranked[0].Metrics["Statistics.WL_OosSpike"]);
        }

        [Test]
        public void OptimizationTableRankingIsStableOnParametersThenRunId()
        {
            var options = new WLTableOptions
            {
                ObjectiveColumn = "Statistics.Net Profit",
                MaximizeObjective = true,
                ParameterTieOrder = new[] { "alpha", "beta" }
            };
            var json = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Net Profit\":\"1\",\"OrderListHash\":\"x\"}}";
            var rows = new[]
            {
                WLRunRow.FromBacktestResult("2", new ParameterSet(1, new Dictionary<string, string> { { "alpha", "2" }, { "beta", "1" } }), json, options),
                WLRunRow.FromBacktestResult("1", new ParameterSet(2, new Dictionary<string, string> { { "alpha", "1" }, { "beta", "2" } }), json, options),
            };
            var ranked = WLOptimizationTable.RankRows(options, rows);
            Assert.AreEqual("1", ranked[0].RunId);
            Assert.AreEqual("2", ranked[1].RunId);
        }

        [Test]
        public void OptimizationTableWritesCsvAndJson()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"wl-table-{Guid.NewGuid():N}");
            try
            {
                var options = new WLTableOptions
                {
                    MetricColumns = new[] { "Statistics.Total Orders" },
                    ObjectiveColumn = "Statistics.Sharpe Ratio",
                    MaximizeObjective = true
                };
                var rows = new[]
                {
                    WLRunRow.FromBacktestResult("r1", new ParameterSet(1, new Dictionary<string, string> { { "Period", "2" } }),
                        "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"2\",\"Total Orders\":\"1\",\"OrderListHash\":\"h1\"}}", options)
                };
                WLOptimizationTable.Write(directory, options, rows);

                var csv = File.ReadAllText(Path.Combine(directory, WLOptimizationTable.CsvFileName));
                var json = File.ReadAllText(Path.Combine(directory, WLOptimizationTable.JsonFileName));
                StringAssert.Contains("order_list_hash", csv);
                StringAssert.Contains("h1", json);
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void OptimizationTableWritesPercentMetricsAndObjectiveInConsistentUnits()
        {
            var directory = Path.Combine(TestContext.CurrentContext.TestDirectory, $"wl-table-units-{Guid.NewGuid():N}");
            try
            {
                var options = new WLTableOptions
                {
                    ObjectiveColumn = "Statistics.Sharpe Ratio",
                    MetricColumns = new[] { "Statistics.Sharpe Ratio", "Statistics.Net Profit" }
                };
                var rows = new[]
                {
                    WLRunRow.FromBacktestResult(
                        "r1",
                        new ParameterSet(1, new Dictionary<string, string>()),
                        "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"0.25\",\"Net Profit\":\"12%\",\"OrderListHash\":\"h\"}}",
                        options)
                };

                WLOptimizationTable.Write(directory, options, rows);
                var csv = File.ReadAllText(Path.Combine(directory, WLOptimizationTable.CsvFileName));
                StringAssert.Contains("1,r1,completed,h,0.25,0.25,12", csv);
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void OptimizationTableParsesCurrencyFormattedObjectiveAndMetrics()
        {
            var options = new WLTableOptions
            {
                ObjectiveColumn = "Statistics.Total Fees",
                MetricColumns = new[] { "Statistics.Total Fees", "Statistics.Estimated Strategy Capacity" }
            };
            var json = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Total Fees\":\"$1.00\",\"Estimated Strategy Capacity\":\"$-1.00\",\"OrderListHash\":\"h\"}}";

            var row = WLRunRow.FromBacktestResult("r", new ParameterSet(1, new Dictionary<string, string>()), json, options);

            Assert.AreEqual(1m, row.ObjectiveValue);
            Assert.AreEqual("1.00", row.Metrics["Statistics.Total Fees"]);
            Assert.AreEqual("-1.00", row.Metrics["Statistics.Estimated Strategy Capacity"]);

            var negative = WLRunRow.FromBacktestResult(
                "r2",
                new ParameterSet(2, new Dictionary<string, string>()),
                "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Total Fees\":\"$-2.50\"}}",
                options);
            Assert.AreEqual(-2.5m, negative.ObjectiveValue);

            // Symbols Lean itself writes: GBP is U+20A4 (not U+00A3); composite prefixes must win
            // over a trailing '$' and the sign can follow the symbol.
            var leanSymbols = new[]
            {
                ("\u20a41.00", 1m),
                ("\u20a4-1.00", -1m),
                ("R$1.00", 1m),
                ("NT$1.00", 1m),
                ("Fr1.00", 1m),
                ("-R$2.50", -2.5m)
            };
            foreach (var (text, expected) in leanSymbols)
            {
                var parsed = WLRunRow.FromBacktestResult(
                    text,
                    new ParameterSet(3, new Dictionary<string, string>()),
                    $"{{\"State\":{{\"Status\":\"Completed\"}},\"Statistics\":{{\"Total Fees\":\"{text}\"}}}}",
                    options);
                Assert.AreEqual(expected, parsed.ObjectiveValue, text);
            }
        }

        [Test]
        public void CurrencyObjectiveRankingMatchesOptimizerSelection()
        {
            // ToNormalizedDecimal consumes '$' as a digit, so raw currency text produces large
            // wrapped values; for minimization $10.00 sorts below $2.00 and Lean selects it.
            // The table must rank that same row first while displaying the native currency amount.
            var options = new WLTableOptions
            {
                ObjectiveColumn = "Statistics.Total Fees",
                MaximizeObjective = false
            };
            var expensive = WLRunRow.FromBacktestResult(
                "expensive",
                new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } }),
                "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Total Fees\":\"$10.00\"}}",
                options);
            var cheap = WLRunRow.FromBacktestResult(
                "cheap",
                new ParameterSet(2, new Dictionary<string, string> { { "Period", "2" } }),
                "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Total Fees\":\"$2.00\"}}",
                options);

            var ranked = WLOptimizationTable.RankRows(options, new[] { cheap, expensive });

            Assert.AreEqual("expensive", ranked[0].RunId);
            Assert.Less(ranked[0].RankValue.Value, ranked[1].RankValue.Value);
            Assert.AreEqual("$10.00".ToNormalizedDecimal(), ranked[0].RankValue);
            Assert.AreEqual(10m, ranked[0].ObjectiveValue);
        }

        [Test]
        public void WalkForwardRejectsUnknownMode()
        {
            var previousMode = Config.Get("wl-walk-forward-mode", "sliding");
            try
            {
                Config.Set("wl-walk-forward-mode", "rolling");
                Assert.Throws<ArgumentException>(() => WLWalkForward.ParseFromConfig());
            }
            finally
            {
                Config.Set("wl-walk-forward-mode", previousMode);
            }
        }

        [Test]
        public void WalkForwardDefaultsProducePlannableWindows()
        {
            var defaults = WLWalkForward.CreateDefaultOptions();

            Assert.AreEqual(new DateTime(2013, 10, 7), defaults.Start);
            Assert.AreEqual(new DateTime(2013, 10, 11), defaults.EndExclusive);
            Assert.GreaterOrEqual(WLWalkForward.Plan(defaults).Count, 2);
        }

        [Test]
        public void WalkForwardRejectsEmptyConfiguredPlan()
        {
            var options = new WLWalkForwardOptions
            {
                Start = new DateTime(2013, 10, 7),
                EndExclusive = new DateTime(2013, 10, 11),
                InSampleDays = 31,
                OutOfSampleDays = 14,
                StrideDays = 14
            };

            Assert.IsEmpty(WLWalkForward.Plan(options));
            Assert.Throws<InvalidOperationException>(() => Program.PlanWalkForward(options));
        }

        [Test]
        public void WalkForwardReportsOneWindowRangeAsInsufficientForFeasibilityProof()
        {
            var options = new WLWalkForwardOptions
            {
                Start = new DateTime(2013, 10, 7),
                EndExclusive = new DateTime(2013, 10, 10),
                InSampleDays = 2,
                OutOfSampleDays = 1,
                StrideDays = 1
            };

            Assert.AreEqual(1, WLWalkForward.Plan(options).Count);
            var thrown = Assert.Throws<InvalidOperationException>(() => Program.PlanWalkForward(options));
            StringAssert.Contains("2013-10-07", thrown.Message);
            StringAssert.Contains("2013-10-10", thrown.Message);
            StringAssert.Contains("two windows", thrown.Message);

            var leanLocation = typeof(WLWalkForward).Assembly.Location;
            var gate = WLWalkForward.TryFeasibilityGate(leanLocation, string.Empty, options);
            Assert.IsFalse(gate.Passed);
            StringAssert.Contains("2013-10-07", gate.Reason);
            StringAssert.Contains("2013-10-10", gate.Reason);
            StringAssert.Contains("two windows", gate.Reason);
        }

        [Test]
        public void DefaultObjectiveCriterionStaysLegacyWithoutWlFlags()
        {
            Assert.AreEqual(
                "{\"target\":\"Statistics.TotalProfit\", \"extremum\":\"max\"}",
                Program.ResolveDefaultCriterion(wlOptimizationEnabled: false));
            Assert.AreEqual(
                "{\"target\":\"Statistics.Sharpe Ratio\", \"extremum\":\"max\"}",
                Program.ResolveDefaultCriterion(wlOptimizationEnabled: true));

            var previousToken = Config.GetToken("optimization-criterion");
            var previousValue = previousToken?.ToString();
            var previousParameters = Config.Get("parameters", "[]");
            var previousConstraints = Config.Get("constraints", "[]");
            try
            {
                previousToken?.Parent?.Remove();
                Config.Set("parameters", "[]");
                Config.Set("constraints", "[]");
                var packet = Program.BuildOptimizationPacket();
                StringAssert.Contains("TotalProfit", packet.Criterion.Target);
            }
            finally
            {
                Config.Set("optimization-criterion", previousValue ?? string.Empty);
                Config.Set("parameters", previousParameters);
                Config.Set("constraints", previousConstraints);
            }
        }

        [Test]
        public void OptimizerDefaultsUseOneValidObjectiveAndPreserveLeanStrategyDefault()
        {
            Assert.AreEqual(
                new OptimizationNodePacket().OptimizationStrategy,
                Program.ResolveOptimizationStrategy(null, wlOptimizationEnabled: false));
            Assert.AreEqual(
                "QuantConnect.Optimizer.Strategies.GridSearchOptimizationStrategy",
                Program.ResolveOptimizationStrategy(null, wlOptimizationEnabled: true));
            Assert.AreEqual(
                "Configured.Strategy",
                Program.ResolveOptimizationStrategy("Configured.Strategy", wlOptimizationEnabled: true));
            Assert.AreEqual(WLTableConfig.DefaultObjectiveColumn, new WLTableOptions().ObjectiveColumn);
            Assert.AreEqual("Statistics.Sharpe Ratio", WLTableConfig.DefaultObjectiveColumn);
        }

        [Test]
        public void WalkForwardFeasibilityGateValidatesFreshIsAndOosChildren()
        {
            var testDirectory = TestContext.CurrentContext.TestDirectory;
            var leanLocation = Path.GetFullPath(Path.Combine(
                testDirectory,
                "../../../Launcher/bin/Release/QuantConnect.Lean.Launcher.dll"));
            var algorithmLocation = Path.Combine(testDirectory, "QuantConnect.Algorithm.CSharp.dll");
            Assume.That(File.Exists(leanLocation), $"Lean launcher not found: {leanLocation}");
            Assume.That(File.Exists(algorithmLocation), $"C# algorithm assembly not found: {algorithmLocation}");
            var arguments = $"--algorithm-type-name {nameof(WLPhase4OptimizerRegressionAlgorithm)} --algorithm-location \"{algorithmLocation}\"";

            var result = WLWalkForward.TryFeasibilityGate(leanLocation, arguments, WLWalkForward.CreateDefaultOptions());

            Assert.IsTrue(result.Passed, result.Reason);
        }

        [Test]
        public void WalkForwardGateChildAppendsCloseAutomaticallyTrueWithoutRewritingCallerText()
        {
            // The gate child must exit on its own whatever the test runner's stdin is: Lean waits
            // at "Press any key to continue" (Queues/JobQueue.cs) when close-automatically is
            // false and stdin is open, which hangs the check until the 5-minute timeout. The
            // caller's argument text is never rewritten (a quote-unaware rewrite collapses double
            // spaces, drops option-like words inside quotes and misses the ':' form); Program
            // passes the gate's arguments without the option and the builder appends it once.
            const string caller = "--algorithm-type-name Some.Type --algorithm-location \"C:\\\\lean  path\\\\alg.dll\"";
            var built = WLWalkForward.BuildGateChildArguments("/tmp/gate-root", "wl-wf-start:20130107,wl-wf-end:20130109", caller);

            // The caller's text survives byte for byte, the double space inside the quotes included.
            StringAssert.Contains(caller, built);
            StringAssert.Contains("--results-destination-folder \"/tmp/gate-root\"", built);
            StringAssert.Contains("--algorithm-id \"gate\"", built);
            StringAssert.Contains("--parameters wl-wf-start:20130107,wl-wf-end:20130109", built);
            // The option appears exactly once, with value true, appended after the caller's text.
            var tokens = built.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var occurrences = tokens.Count(token =>
                string.Equals(token, "--close-automatically", StringComparison.OrdinalIgnoreCase));
            Assert.AreEqual(1, occurrences, built);
            var index = Array.FindIndex(tokens, token =>
                string.Equals(token, "--close-automatically", StringComparison.OrdinalIgnoreCase));
            Assert.AreEqual("true", tokens[index + 1], built);
            StringAssert.EndsWith("--close-automatically true", built);

            // Program builds the gate's arguments without the option while the out-of-sample
            // child's arguments still carry it.
            var previousTypeName = Config.Get("algorithm-type-name");
            var previousLocation = Config.Get("algorithm-location");
            var previousClose = Config.Get("optimizer-close-automatically");
            try
            {
                Config.Set("algorithm-type-name", "Some.Type");
                Config.Set("algorithm-location", "C:\\lean  path\\alg.dll");
                Config.Set("optimizer-close-automatically", "true");

                var gateArguments = Program.BuildLeanAlgorithmArguments(includeCloseAutomatically: false);
                StringAssert.Contains("--algorithm-type-name \"Some.Type\"", gateArguments);
                StringAssert.Contains("--algorithm-location \"C:\\lean  path\\alg.dll\"", gateArguments);
                StringAssert.DoesNotContain("--close-automatically", gateArguments);

                var outOfSampleArguments = Program.BuildLeanAlgorithmArguments();
                StringAssert.Contains("--algorithm-location \"C:\\lean  path\\alg.dll\"", outOfSampleArguments);
                StringAssert.Contains("--close-automatically True", outOfSampleArguments);
            }
            finally
            {
                Config.Set("algorithm-type-name", previousTypeName ?? string.Empty);
                Config.Set("algorithm-location", previousLocation ?? string.Empty);
                Config.Set("optimizer-close-automatically", previousClose ?? string.Empty);
            }
        }

        [Test]
        public void FeasibilityGateUsesConfiguredWindowsAndValidatesChildDates()
        {
            var options = new WLWalkForwardOptions
            {
                Start = new DateTime(2024, 1, 1),
                EndExclusive = new DateTime(2024, 1, 31),
                InSampleDays = 10,
                OutOfSampleDays = 5,
                StrideDays = 7
            };
            var plan = WLWalkForward.Plan(options);
            Assert.GreaterOrEqual(plan.Count, 2);

            var requested = new List<(DateTime Start, DateTime End)>();
            WLWalkForwardGateChildResult Gate(DateTime start, DateTime endExclusive)
            {
                requested.Add((start, endExclusive));
                return new WLWalkForwardGateChildResult
                {
                    Metric = start.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    FirstTradeDate = start.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    WarmupObserved = true,
                    StartDate = start,
                    EndDate = endExclusive.AddDays(-1)
                };
            }

            var leanLocation = typeof(WLWalkForward).Assembly.Location;
            var passed = WLWalkForward.TryFeasibilityGateCore(leanLocation, string.Empty, options, Gate);
            Assert.IsTrue(passed.Passed, passed.Reason);
            Assert.AreEqual(plan[0].InSampleStart, requested[0].Start);
            Assert.AreEqual(plan[0].InSampleEndExclusive, requested[0].End);
            Assert.AreEqual(plan[1].InSampleStart, requested[1].Start);
            Assert.AreEqual(plan[0].OutOfSampleStart, requested[2].Start);
            Assert.AreEqual(plan[0].OutOfSampleEndExclusive, requested[2].End);

            var wrongDates = WLWalkForward.TryFeasibilityGateCore(leanLocation, string.Empty, options,
                (start, endExclusive) => new WLWalkForwardGateChildResult
                {
                    Metric = start.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    FirstTradeDate = start.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    WarmupObserved = true,
                    StartDate = start.AddDays(1),
                    EndDate = endExclusive.AddDays(-1)
                });
            Assert.IsFalse(wrongDates.Passed);
            StringAssert.Contains("did not prove isolated dates", wrongDates.Reason);
        }

        [Test]
        public void FeasibilityGateAcceptsExpandingWindowsWithSharedStartAndFirstTrade()
        {
            var options = new WLWalkForwardOptions
            {
                Start = new DateTime(2024, 1, 1),
                EndExclusive = new DateTime(2024, 1, 31),
                InSampleDays = 10,
                OutOfSampleDays = 5,
                StrideDays = 5,
                Mode = WLWalkForwardIsMode.Expanding
            };
            var plan = WLWalkForward.Plan(options);
            Assert.GreaterOrEqual(plan.Count, 2);
            Assert.AreEqual(plan[0].InSampleStart, plan[1].InSampleStart, "expanding windows share the IS start");

            var leanLocation = typeof(WLWalkForward).Assembly.Location;
            var passed = WLWalkForward.TryFeasibilityGateCore(leanLocation, string.Empty, options,
                (start, endExclusive) => ProvenGateChild(start, endExclusive, start.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
            Assert.IsTrue(passed.Passed, passed.Reason);

            var wrongEnd = WLWalkForward.TryFeasibilityGateCore(leanLocation, string.Empty, options,
                (start, endExclusive) => new WLWalkForwardGateChildResult
                {
                    Metric = start.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    FirstTradeDate = "20240102",
                    WarmupObserved = true,
                    StartDate = start,
                    EndDate = endExclusive
                });
            Assert.IsFalse(wrongEnd.Passed);
            StringAssert.Contains("did not prove isolated dates", wrongEnd.Reason);
        }

        [Test]
        public void FeasibilityGateAcceptsSlidingWhenStrideEqualsInSampleLength()
        {
            var options = new WLWalkForwardOptions
            {
                Start = new DateTime(2024, 1, 1),
                EndExclusive = new DateTime(2024, 1, 31),
                InSampleDays = 10,
                OutOfSampleDays = 5,
                StrideDays = 10
            };
            var plan = WLWalkForward.Plan(options);
            Assert.GreaterOrEqual(plan.Count, 2);
            Assert.AreEqual(plan[0].OutOfSampleStart, plan[1].InSampleStart, "the IS/OOS boundary is shared");

            var leanLocation = typeof(WLWalkForward).Assembly.Location;
            var passed = WLWalkForward.TryFeasibilityGateCore(leanLocation, string.Empty, options,
                (start, endExclusive) => ProvenGateChild(start, endExclusive, start.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
            Assert.IsTrue(passed.Passed, passed.Reason);
        }

        [Test]
        public void FeasibilityGateAcceptsEqualLengthSlidingWindowsWithCoincidentRanges()
        {
            var options = new WLWalkForwardOptions
            {
                Start = new DateTime(2024, 1, 1),
                EndExclusive = new DateTime(2024, 3, 1),
                InSampleDays = 10,
                OutOfSampleDays = 10,
                StrideDays = 10
            };
            var plan = WLWalkForward.Plan(options);
            Assert.GreaterOrEqual(plan.Count, 2);
            Assert.AreEqual(plan[0].OutOfSampleStart, plan[1].InSampleStart);
            Assert.AreEqual(plan[0].OutOfSampleEndExclusive, plan[1].InSampleEndExclusive);

            var leanLocation = typeof(WLWalkForward).Assembly.Location;
            var passed = WLWalkForward.TryFeasibilityGateCore(leanLocation, string.Empty, options,
                (start, endExclusive) => ProvenGateChild(start, endExclusive, start.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
            Assert.IsTrue(passed.Passed, passed.Reason);
        }

        [TestCase("en-GB")]
        [TestCase("de-DE")]
        public void WalkForwardDatesReadFromJsonWithoutCultureRoundTrip(string cultureName)
        {
            var previousCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
                const string json = "{\"algorithmConfiguration\":{\"startDate\":\"2013-10-07T00:00:00Z\",\"endDate\":\"2013-10-08T23:59:59Z\"}}";
                var configuration = (JObject)JObject.Parse(json)["algorithmConfiguration"];
                Assert.AreEqual(JTokenType.Date, configuration["startDate"].Type, "Lean result dates parse as JSON date tokens.");

                Assert.AreEqual(new DateTime(2013, 10, 7), WLWalkForward.TryReadConfiguredDate(configuration, "StartDate"));
                Assert.AreEqual(new DateTime(2013, 10, 8), WLWalkForward.TryReadConfiguredDate(configuration, "EndDate"));

                var stringConfiguration = new JObject { ["startDate"] = new JValue("2013-10-07T00:00:00Z") };
                Assert.AreEqual(new DateTime(2013, 10, 7), WLWalkForward.TryReadConfiguredDate(stringConfiguration, "StartDate"));
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
            }
        }

        [Test]
        public void FeasibilityGateReportsChildTimeoutSeparatelyFromStrategyProof()
        {
            var options = new WLWalkForwardOptions
            {
                Start = new DateTime(2024, 1, 1),
                EndExclusive = new DateTime(2024, 1, 31),
                InSampleDays = 10,
                OutOfSampleDays = 5,
                StrideDays = 7
            };
            var leanLocation = typeof(WLWalkForward).Assembly.Location;

            var timedOut = WLWalkForward.TryFeasibilityGateCore(leanLocation, string.Empty, options,
                (start, endExclusive) => new WLWalkForwardGateChildResult
                {
                    FailureReason = $"WL walk-forward gate child timed out after 5 minutes for window {start:yyyy-MM-dd}."
                });

            Assert.IsFalse(timedOut.Passed);
            StringAssert.Contains("timed out", timedOut.Reason);
            StringAssert.DoesNotContain("UseWLWalkForwardDates", timedOut.Reason);
        }

        [Test]
        public void GateChildTimeoutKillsAndReapsProcess()
        {
            if (Environment.OSVersion.Platform != PlatformID.Unix)
            {
                Assert.Ignore("This cleanup check uses /bin/sh.");
            }

            using var process = Process.Start(new ProcessStartInfo("/bin/sh", "-c \"sleep 30\"")
            {
                UseShellExecute = false
            });

            Assert.IsFalse(WLWalkForward.WaitForGateChild(process, TimeSpan.FromMilliseconds(100)));
            Assert.IsTrue(process.HasExited);
        }

        [Test]
        public void BacktestTimeoutKillsChildProcess()
        {
            if (Environment.OSVersion.Platform != PlatformID.Unix)
            {
                Assert.Ignore("This cleanup check uses /bin/sh.");
            }

            using var process = Process.Start(new ProcessStartInfo("/bin/sh", "-c \"sleep 30\"")
            {
                UseShellExecute = false
            });

            Assert.IsFalse(Program.WaitForBacktestExit(process, TimeSpan.FromMilliseconds(100)));
            Assert.IsTrue(process.HasExited);
        }

        [Test]
        public void WalkForwardTablesKeepEveryWindowAndOosRow()
        {
            var previous = Config.Get("wl-optimization-table", "false");
            var directory = Path.Combine(TestContext.CurrentContext.TestDirectory, $"wl-wf-tables-{Guid.NewGuid():N}");
            try
            {
                Config.Set("wl-optimization-table", "true");
                var isRows = new[]
                {
                    WLRunRow.FromBacktestResult(
                        "is-0",
                        new ParameterSet(1, new Dictionary<string, string> { { "Period", "2" } }),
                        "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1\",\"OrderListHash\":\"is0\"}}",
                        new WLTableOptions())
                };
                var selected = new Dictionary<string, string> { { "Period", "2" } };
                var oosJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"0.5\",\"OrderListHash\":\"oos0\"}}";

                Program.WriteWalkForwardWindowTable(directory, 0, isRows, selected, oosJson);
                Program.WriteWalkForwardWindowTable(directory, 1, isRows, selected, oosJson);

                var first = File.ReadAllText(Path.Combine(directory, "wl-window-00", WLOptimizationTable.CsvFileName));
                var second = File.ReadAllText(Path.Combine(directory, "wl-window-01", WLOptimizationTable.CsvFileName));
                StringAssert.Contains("oos-00", first);
                StringAssert.Contains("is-0", first);
                StringAssert.Contains("oos-01", second);
                StringAssert.DoesNotContain("oos-01", first);
                StringAssert.Contains("out-of-sample", first);
            }
            finally
            {
                Config.Set("wl-optimization-table", previous);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void FastExitingChildResultIsCapturedExactlyOnce()
        {
            var previousTable = Config.Get("wl-optimization-table", "false");
            var previousResults = Config.Get("results-destination-folder", string.Empty);
            var previousParameters = Config.Get("parameters", "[]");
            var previousConstraints = Config.Get("constraints", "[]");
            var previousCriterion = Config.Get("optimization-criterion", string.Empty);
            var directory = Path.Combine(TestContext.CurrentContext.TestDirectory, $"wl-fast-child-{Guid.NewGuid():N}");
            try
            {
                Config.Set("wl-optimization-table", "true");
                Config.Set("results-destination-folder", directory);
                Config.Set("parameters", "[{\"name\":\"Period\",\"min\":1,\"max\":1,\"step\":1}]");
                Config.Set("constraints", "[]");
                Config.Set("optimization-criterion", "{\"target\":\"Statistics.Sharpe Ratio\",\"extremum\":\"max\"}");
                var optimizer = new CaptureProbeOptimizer(Program.BuildOptimizationPacket());
                var parameterSet = new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } });
                optimizer.RegisterCapturedParameterSet("fast-1", parameterSet);
                const string json = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1\",\"OrderListHash\":\"h\"}}";

                optimizer.Emit(json, "fast-1");
                optimizer.Emit(json, "fast-1");

                Assert.AreEqual(1, optimizer.CapturedRunRows.Count);
                Assert.AreEqual("fast-1", optimizer.CapturedRunRows.Single().RunId);
            }
            finally
            {
                Config.Set("wl-optimization-table", previousTable);
                Config.Set("results-destination-folder", previousResults);
                Config.Set("parameters", previousParameters);
                Config.Set("constraints", previousConstraints);
                Config.Set("optimization-criterion", previousCriterion);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void WalkForwardHoldoutDoesNotCompeteWithInSampleRanking()
        {
            var previousTable = Config.Get("wl-optimization-table", "false");
            var previousMetrics = Config.Get("wl-optimization-table-metrics", string.Empty);
            var previousCriterion = Config.Get("optimization-criterion", string.Empty);
            var directory = Path.Combine(TestContext.CurrentContext.TestDirectory, $"wl-holdout-rank-{Guid.NewGuid():N}");
            try
            {
                Config.Set("wl-optimization-table", "true");
                Config.Set("wl-optimization-table-metrics", string.Empty);
                Config.Set("optimization-criterion", "{\"target\":\"Statistics.Sharpe Ratio\",\"extremum\":\"max\"}");

                var options = new WLTableOptions { ObjectiveColumn = "Statistics.Sharpe Ratio", MaximizeObjective = true };
                var inSampleRows = new[]
                {
                    WLRunRow.FromBacktestResult("is-low", new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } }),
                        "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"0.5\",\"OrderListHash\":\"low\"}}", options),
                    WLRunRow.FromBacktestResult("is-high", new ParameterSet(2, new Dictionary<string, string> { { "Period", "2" } }),
                        "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1\",\"OrderListHash\":\"high\"}}", options)
                };
                var selected = new Dictionary<string, string> { { "Period", "2" } };
                var oosJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"5\",\"OrderListHash\":\"oos\"}}";

                Program.WriteWalkForwardWindowTable(directory, 0, inSampleRows, selected, oosJson);

                var csv = File.ReadAllText(Path.Combine(directory, "wl-window-00", WLOptimizationTable.CsvFileName));
                var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                StringAssert.StartsWith("1,is-high,completed", lines[1], "the in-sample winner keeps rank 1");
                var holdoutLine = lines.Single(line => line.Contains("oos-00"));
                StringAssert.StartsWith("0,oos-00,out-of-sample,", holdoutLine);
                StringAssert.Contains(",5", holdoutLine);

                var json = JObject.Parse(File.ReadAllText(Path.Combine(directory, "wl-window-00", WLOptimizationTable.JsonFileName)));
                Assert.AreEqual("is-high", json["rows"][0]["runId"].ToString());
                var holdoutRow = json["rows"].Single(row => row["runId"].ToString() == "oos-00");
                Assert.AreEqual(0, (int)holdoutRow["rank"]);
            }
            finally
            {
                Config.Set("wl-optimization-table", previousTable);
                Config.Set("wl-optimization-table-metrics", previousMetrics);
                Config.Set("optimization-criterion", previousCriterion);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void OutOfSampleTimeoutAndNonZeroExitHaveDistinctDiagnostics()
        {
            if (Environment.OSVersion.Platform != PlatformID.Unix)
            {
                Assert.Ignore("This diagnostic check uses /bin/sh.");
            }

            var leanLocation = typeof(Program).Assembly.Location;
            var parameters = new Dictionary<string, string>();
            var timedOut = Program.RunSingleBacktest(
                leanLocation,
                parameters,
                TimeSpan.FromMilliseconds(100),
                _ => Process.Start(new ProcessStartInfo("/bin/sh", "-c \"sleep 30\"") { UseShellExecute = false }));
            StringAssert.Contains("timed out", timedOut.FailureReason);
            Assert.IsNull(timedOut.Json);

            var failedExit = Program.RunSingleBacktest(
                leanLocation,
                parameters,
                TimeSpan.FromSeconds(5),
                _ => Process.Start(new ProcessStartInfo("/bin/sh", "-c \"exit 7\"") { UseShellExecute = false }));
            StringAssert.Contains("exited with code 7", failedExit.FailureReason);
            Assert.IsNull(failedExit.Json);
        }

        [Test]
        public void RunWalkForwardWritesDistinctInSampleAndOutOfSampleWindows()
        {
            var testDirectory = TestContext.CurrentContext.TestDirectory;
            var resultsDirectory = Path.Combine(testDirectory, $"wl-walk-forward-{Guid.NewGuid():N}");
            var leanLocation = Path.GetFullPath(Path.Combine(
                testDirectory,
                "../../../Launcher/bin/Release/QuantConnect.Lean.Launcher.dll"));
            var savedConfig = new Dictionary<string, string>
            {
                ["wl-walk-forward"] = Config.Get("wl-walk-forward", "false"),
                ["wl-walk-forward-start"] = Config.Get("wl-walk-forward-start", "2013-10-07"),
                ["wl-walk-forward-end-exclusive"] = Config.Get("wl-walk-forward-end-exclusive", "2013-10-11"),
                ["wl-walk-forward-in-sample-days"] = Config.Get("wl-walk-forward-in-sample-days", "31"),
                ["wl-walk-forward-out-of-sample-days"] = Config.Get("wl-walk-forward-out-of-sample-days", "14"),
                ["wl-walk-forward-stride-days"] = Config.Get("wl-walk-forward-stride-days", "14"),
                ["wl-walk-forward-mode"] = Config.Get("wl-walk-forward-mode", "sliding"),
                ["optimization-strategy"] = Config.Get("optimization-strategy", new OptimizationNodePacket().OptimizationStrategy),
                ["optimization-strategy-settings"] = Config.Get("optimization-strategy-settings", ""),
                ["optimization-criterion"] = Config.Get("optimization-criterion", ""),
                ["parameters"] = Config.Get("parameters", "[]"),
                ["constraints"] = Config.Get("constraints", "[]"),
                ["maximum-concurrent-backtests"] = Config.Get("maximum-concurrent-backtests", "1"),
                ["algorithm-type-name"] = Config.Get("algorithm-type-name", ""),
                ["algorithm-language"] = Config.Get("algorithm-language", ""),
                ["algorithm-location"] = Config.Get("algorithm-location", ""),
                ["lean-binaries-location"] = Config.Get("lean-binaries-location", ""),
                ["results-destination-folder"] = Config.Get("results-destination-folder", ""),
                ["wl-active-wf-start"] = Config.Get("wl-active-wf-start", ""),
                ["wl-active-wf-end"] = Config.Get("wl-active-wf-end", ""),
                ["optimization-launcher"] = Config.Get("optimization-launcher", nameof(ConsoleLeanOptimizer)),
                ["wl-optimization-table"] = Config.Get("wl-optimization-table", "false"),
                ["optimizer-close-automatically"] = Config.Get("optimizer-close-automatically", "true"),
                ["estimate"] = Config.Get("estimate", "false")
            };
            var oldLogHandler = Log.LogHandler;
            var oldLogFilePath = Log.FilePath;
            var oldDebuggingEnabled = Log.DebuggingEnabled;
            try
            {
                Assume.That(File.Exists(leanLocation), $"Lean launcher not found: {leanLocation}");
                Config.Set("wl-walk-forward", "true");
                Config.Set("wl-walk-forward-start", "2013-10-07");
                Config.Set("wl-walk-forward-end-exclusive", "2013-10-11");
                Config.Set("wl-walk-forward-in-sample-days", "2");
                Config.Set("wl-walk-forward-out-of-sample-days", "1");
                Config.Set("wl-walk-forward-stride-days", "1");
                Config.Set("wl-walk-forward-mode", "sliding");
                Config.Set("wl-optimization-table", "true");
                Config.Set("optimization-strategy", "QuantConnect.Optimizer.Strategies.GridSearchOptimizationStrategy");
                Config.Set("optimization-strategy-settings",
                    "{\"$type\":\"QuantConnect.Optimizer.Strategies.StepBaseOptimizationStrategySettings, QuantConnect.Optimizer\",\"default-segment-amount\":10}");
                Config.Set("optimization-criterion", "{\"target\":\"Statistics.Sharpe Ratio\",\"extremum\":\"max\",\"target-value\":0}");
                Config.Set("parameters", "[{\"name\":\"Period\",\"min\":1,\"max\":1,\"step\":1}]");
                Config.Set("maximum-concurrent-backtests", "1");
                Config.Set("algorithm-type-name", nameof(WLPhase4OptimizerRegressionAlgorithm));
                Config.Set("algorithm-language", "CSharp");
                Config.Set("algorithm-location", Path.Combine(testDirectory, "QuantConnect.Algorithm.CSharp.dll"));
                Config.Set("lean-binaries-location", leanLocation);
                Config.Set("results-destination-folder", resultsDirectory);

                Assert.AreEqual(0, Program.Main(Array.Empty<string>()));

                var windows = JArray.Parse(File.ReadAllText(Path.Combine(resultsDirectory, "wl-walk-forward-summary.json")));
                Assert.AreEqual(2, windows.Count);
                Assert.AreEqual("2013-10-07", windows[0]["inSample"]["start"].ToString());
                Assert.AreEqual("2013-10-09", windows[0]["inSample"]["endExclusive"].ToString());
                Assert.AreEqual("2013-10-09", windows[0]["outOfSample"]["start"].ToString());
                Assert.AreEqual("2013-10-10", windows[0]["outOfSample"]["endExclusive"].ToString());
                Assert.IsNotNull(windows[0]["outOfSampleAnnualReturn"]);

                // Real-child hash proof: training rows must carry the hash Messaging.Messaging
                // appended to the native child packet, not a value invented by the table writer.
                for (var windowIndex = 0; windowIndex < windows.Count; ++windowIndex)
                {
                    var table = JObject.Parse(File.ReadAllText(Path.Combine(
                        resultsDirectory, $"wl-window-{windowIndex:00}", "wl-optimization-table.json")));
                    var rows = (JArray)table["rows"];
                    Assert.GreaterOrEqual(rows.Count, 2, $"window {windowIndex} row count");
                    foreach (var row in rows)
                    {
                        var runId = row["runId"].ToString();
                        var emitted = row["orderListHash"]?.ToString();
                        Assert.IsFalse(string.IsNullOrEmpty(emitted), $"window {windowIndex} row {runId} has no order hash");
                        if (runId.StartsWith("oos-", StringComparison.Ordinal))
                        {
                            // The launcher deletes the holdout's temp result folder, so the window
                            // table persists that child's own log with its native hash line.
                            var oosLogPath = Path.Combine(
                                resultsDirectory, $"wl-window-{windowIndex:00}", $"{runId}-log.txt");
                            var nativeOosHash = ReadNativeOrderHash(oosLogPath);
                            Assert.IsFalse(string.IsNullOrEmpty(nativeOosHash),
                                $"window {windowIndex} holdout {runId} has no native hash log");
                            Assert.AreEqual(nativeOosHash, emitted,
                                $"window {windowIndex} holdout row {runId} hash differs from the native child hash");
                            continue;
                        }

                        var native = ReadNativeOrderHash(Path.Combine(resultsDirectory, runId, "log.txt"));
                        Assert.IsFalse(string.IsNullOrEmpty(native), $"window {windowIndex} child {runId} has no native hash");
                        Assert.AreEqual(native, emitted, $"window {windowIndex} row {runId} hash differs from the native child hash");
                    }
                }

                Assert.IsEmpty(Config.Get("wl-active-wf-start"));
                Assert.IsEmpty(Config.Get("wl-active-wf-end"));
            }
            finally
            {
                foreach (var pair in savedConfig)
                {
                    Config.Set(pair.Key, pair.Value);
                }
                Log.LogHandler = oldLogHandler;
                Log.FilePath = oldLogFilePath;
                Log.DebuggingEnabled = oldDebuggingEnabled;
                if (Directory.Exists(resultsDirectory))
                {
                    Directory.Delete(resultsDirectory, recursive: true);
                }
            }
        }

        [Test]
        public void ClearsStaleWalkForwardDateOverrides()
        {
            Config.Set("wl-active-wf-start", "2013-10-09");
            Config.Set("wl-active-wf-end", "2013-10-10");

            Program.ClearActiveWalkForwardWindow();

            Assert.IsEmpty(Config.Get("wl-active-wf-start"));
            Assert.IsEmpty(Config.Get("wl-active-wf-end"));
        }

        [Test]
        public void UseWLWalkForwardDatesAppliesInclusiveLeanEnd()
        {
            var algorithm = new WalkForwardDateProbe();
            algorithm.SetParameters(new Dictionary<string, string>
            {
                { "wl-wf-start", "20130101" },
                { "wl-wf-end", "20130110" }
            });
            algorithm.Initialize();

            Assert.AreEqual(new DateTime(2013, 1, 1), algorithm.StartDate);
            Assert.AreEqual(new DateTime(2013, 1, 9), algorithm.EndDate.Date);
        }

        [Test]
        public void OosOnlyMetricSpikeDoesNotChangeIsWinnerChoice()
        {
            var options = new WLTableOptions
            {
                ObjectiveColumn = "Statistics.Sharpe Ratio",
                MaximizeObjective = true,
                MetricColumns = new[] { "Statistics.WL_OosSpike" }
            };

            var isWinnerJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1.0\",\"WL_OosSpike\":\"0\",\"OrderListHash\":\"is\"}}";
            var spikeJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"0.1\",\"WL_OosSpike\":\"9999\",\"OrderListHash\":\"oos\"}}";
            var ranked = WLOptimizationTable.RankRows(options, new[]
            {
                WLRunRow.FromBacktestResult("spike", new ParameterSet(2, new Dictionary<string, string> { { "Period", "3" } }), spikeJson, options),
                WLRunRow.FromBacktestResult("winner", new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } }), isWinnerJson, options),
            });

            Assert.AreEqual("winner", ranked[0].RunId);
        }

        [Test, Category("RegressionTests")]
        public void OptimizerRegressionAlgorithmPinsChildHash()
        {
            Config.Reset();
            Config.Set("forward-console-messages", "false");
            var originalOut = Console.Out;
            var originalError = Console.Error;
            var originalLogHandler = Log.LogHandler;
            try
            {
                var instance = new WLPhase4OptimizerRegressionAlgorithm();
                AlgorithmRunner.RunLocalBacktest(
                    instance.GetType().Name,
                    instance.ExpectedStatistics,
                    Language.CSharp,
                    instance.AlgorithmStatus);
            }
            finally
            {
                Console.SetOut(originalOut);
                Console.SetError(originalError);
                Log.LogHandler = originalLogHandler;
            }
        }

        private static string ReadNativeOrderHash(string childLogPath)
        {
            const string marker = "STATISTICS:: OrderListHash ";
            foreach (var line in File.ReadLines(childLogPath))
            {
                var index = line.IndexOf(marker, StringComparison.Ordinal);
                if (index >= 0)
                {
                    return line[(index + marker.Length)..].Trim();
                }
            }

            return null;
        }

        private static WLWalkForwardGateChildResult ProvenGateChild(DateTime start, DateTime endExclusive, string firstTradeDate)
        {
            return new WLWalkForwardGateChildResult
            {
                Metric = start.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                FirstTradeDate = firstTradeDate,
                WarmupObserved = true,
                StartDate = start,
                EndDate = endExclusive.AddDays(-1)
            };
        }

        [Test]
        public void HashRecoveryMatchesNativeForTimeInForceAndSubmittedLocalTime()
        {
            // Orders payload from a real child result. The engine wrote properties.timeInForce in
            // camelCase and submittedLocalTime from the derived WL adapter property; Messaging's
            // native hash for this exact payload was 56da1ff25fec42442c646798a6387a3a.
            const string childOrders = "{\"1\":{\"type\":0,\"id\":1,\"contingentId\":0,\"brokerId\":[\"1\"],"
                + "\"symbol\":{\"value\":\"SPY\",\"id\":\"SPY R735QTJ8XC9X\",\"permtick\":\"SPY\"},"
                + "\"price\":144.799016702,\"priceCurrency\":\"USD\",\"time\":\"2013-10-07T13:31:00Z\","
                + "\"createdTime\":\"2013-10-07T13:31:00Z\",\"lastFillTime\":\"2013-10-07T13:32:00Z\","
                + "\"quantity\":1.0,\"status\":3,\"tag\":\"WL optimizer entry\","
                + "\"properties\":{\"submittedLocalTime\":\"2013-10-07T09:31:00\",\"timeInForce\":{}},"
                + "\"securityType\":1,\"direction\":0,\"value\":144.799016702,"
                + "\"orderSubmissionData\":{\"bidPrice\":144.77307790400,\"askPrice\":144.78172417000,"
                + "\"lastPrice\":144.77307790400},\"isMarketable\":true,\"priceAdjustmentMode\":1}}";

            var row = WLRunRow.FromBacktestResult(
                "native-child",
                new ParameterSet(1, new Dictionary<string, string>()),
                "{\"State\":{\"Status\":\"Completed\"},\"orders\":" + childOrders + "}",
                new WLTableOptions());

            Assert.AreEqual("56da1ff25fec42442c646798a6387a3a", row.OrderListHash);
        }

        [Test]
        public void HashRecoveryNormalizesPricesAboveOneThousand()
        {
            var order = new MarketOrder(
                Symbol.Create("SPY", SecurityType.Equity, Market.USA),
                2.0m,
                new DateTime(2024, 1, 2, 15, 0, 0, DateTimeKind.Utc),
                1234.5m,
                "native parity");
            AssertNativeHashParity(order);

            var roundOrder = new MarketOrder(
                Symbol.Create("SPY", SecurityType.Equity, Market.USA),
                1.0m,
                new DateTime(2024, 1, 2, 15, 0, 0, DateTimeKind.Utc),
                2000m,
                "native parity");
            AssertNativeHashParity(roundOrder);
        }

        [Test]
        public void EmptyOrdersUseNativeEmptyHash()
        {
            var json = "{\"State\":{\"Status\":\"Completed\"},\"orders\":{}}";
            var row = WLRunRow.FromBacktestResult(
                "no-trades",
                new ParameterSet(1, new Dictionary<string, string>()),
                json,
                new WLTableOptions());

            Assert.AreEqual(new Dictionary<int, Order>().GetHash(), row.OrderListHash);
            Assert.AreEqual("d41d8cd98f00b204e9800998ecf8427e", row.OrderListHash);
        }

        [Test]
        public void EqualObjectiveWalkForwardRankingKeepsNativeWinner()
        {
            var firstJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1\"}}";
            var secondJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1\"}}";
            var target = new Target("Statistics.Sharpe Ratio", new Maximization(), null);
            Assert.IsTrue(target.MoveAhead(firstJson));
            Assert.IsFalse(target.MoveAhead(secondJson), "an equal objective must not displace the first completed set");

            var options = new WLTableOptions
            {
                ObjectiveColumn = "Statistics.Sharpe Ratio",
                MaximizeObjective = true,
                TieByCompletionOrder = true
            };
            var rows = new[]
            {
                WLRunRow.FromBacktestResult("first", new ParameterSet(1, new Dictionary<string, string> { { "Period", "2" } }), firstJson, options),
                WLRunRow.FromBacktestResult("later", new ParameterSet(2, new Dictionary<string, string> { { "Period", "10" } }), secondJson, options)
            };

            Assert.AreEqual("first", WLOptimizationTable.RankRows(options, rows)[0].RunId);
        }

        [Test]
        public void ConstraintRejectedRowDoesNotTakeRankOne()
        {
            var constraint = new Constraint("Statistics.Drawdown", ComparisonOperatorTypes.LessOrEqual, 0.10m);
            var infeasibleJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"2\",\"Drawdown\":\"0.20\"}}";
            var feasibleJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1\",\"Drawdown\":\"0.05\"}}";
            Assert.IsFalse(constraint.IsMet(infeasibleJson));
            Assert.IsTrue(constraint.IsMet(feasibleJson));

            var options = new WLTableOptions
            {
                ObjectiveColumn = "Statistics.Sharpe Ratio",
                MaximizeObjective = true,
                Constraints = new[] { constraint }
            };
            var rows = new[]
            {
                WLRunRow.FromBacktestResult("infeasible", new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } }), infeasibleJson, options),
                WLRunRow.FromBacktestResult("feasible", new ParameterSet(2, new Dictionary<string, string> { { "Period", "2" } }), feasibleJson, options)
            };

            Assert.AreEqual("feasible", WLOptimizationTable.RankRows(options, rows)[0].RunId);
        }

        [Test]
        public void ConcurrentEqualObjectiveWalkForwardRankingTracksNativeWinner()
        {
            var previousTable = Config.Get("wl-optimization-table", "false");
            var previousResults = Config.Get("results-destination-folder", string.Empty);
            var previousCriterion = Config.Get("optimization-criterion", string.Empty);
            var previousConstraints = Config.Get("constraints", "[]");
            var previousParameters = Config.Get("parameters", "[]");
            var directory = Path.Combine(Path.GetTempPath(), $"wl-concurrent-tie-{Guid.NewGuid():N}");
            try
            {
                Config.Set("wl-optimization-table", "true");
                Config.Set("results-destination-folder", directory);
                Config.Set("optimization-criterion", "{\"target\":\"Statistics.Sharpe Ratio\",\"extremum\":\"max\"}");
                Config.Set("constraints", "[]");
                Config.Set("parameters", "[{\"name\":\"Period\",\"min\":1,\"max\":10,\"step\":1}]");

                const string equalObjectiveJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1\",\"OrderListHash\":\"shared\"}}";
                var mismatches = new List<string>();
                for (var iteration = 0; iteration < 200; ++iteration)
                {
                    // A fresh optimizer gives a fresh Target.Current, so the first completion wins again.
                    var optimizer = new CaptureProbeOptimizer(Program.BuildOptimizationPacket());
                    var earlierId = $"early-{iteration}";
                    var laterId = $"late-{iteration}";
                    var firstSet = new ParameterSet(1, new Dictionary<string, string> { { "Period", "2" } });
                    var secondSet = new ParameterSet(2, new Dictionary<string, string> { { "Period", "10" } });
                    optimizer.RegisterCapturedParameterSet(earlierId, firstSet);
                    optimizer.RegisterCapturedParameterSet(laterId, secondSet);
                    optimizer.RegisterRunning(earlierId, firstSet);
                    optimizer.RegisterRunning(laterId, secondSet);

                    using var barrier = new Barrier(2);
                    var tasks = new[]
                    {
                        Task.Run(() => { barrier.SignalAndWait(); optimizer.Emit(equalObjectiveJson, earlierId); }),
                        Task.Run(() => { barrier.SignalAndWait(); optimizer.Emit(equalObjectiveJson, laterId); })
                    };
                    Task.WaitAll(tasks);

                    var winner = optimizer.WinningPeriod;
                    var rows = optimizer.CapturedRunRows.ToList();
                    Assert.AreEqual(2, rows.Count, "both completions must be captured");
                    var ranked = WLOptimizationTable.RankRows(WLTableConfig.ParseFromConfig(), rows);
                    var rankOne = ranked[0].Parameters["Period"];
                    if (rankOne != winner)
                    {
                        mismatches.Add($"iteration {iteration}: native winner Period={winner}, table rank 1 Period={rankOne}");
                    }
                }

                Assert.IsEmpty(mismatches,
                    "concurrent equal-objective completions must publish the set MoveAhead kept: " + string.Join("; ", mismatches.Take(5)));
            }
            finally
            {
                Config.Set("wl-optimization-table", previousTable);
                Config.Set("results-destination-folder", previousResults);
                Config.Set("optimization-criterion", previousCriterion);
                Config.Set("constraints", previousConstraints);
                Config.Set("parameters", previousParameters);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void FailedRowIsInfeasibleAndNeverTakesRankOne()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"wl-failed-row-{Guid.NewGuid():N}");
            var constraint = new Constraint("Statistics.Total Orders", ComparisonOperatorTypes.Greater, 0m);
            var options = new WLTableOptions
            {
                ObjectiveColumn = "Statistics.Sharpe Ratio",
                MaximizeObjective = true,
                Constraints = new[] { constraint }
            };
            var crashed = WLRunRow.FromBacktestResult("crashed",
                new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } }), null, options);
            var rejected = WLRunRow.FromBacktestResult("rejected",
                new ParameterSet(2, new Dictionary<string, string> { { "Period", "2" } }),
                "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"5\",\"Total Orders\":\"0\"}}", options);
            var accepted = WLRunRow.FromBacktestResult("accepted",
                new ParameterSet(3, new Dictionary<string, string> { { "Period", "3" } }),
                "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1\",\"Total Orders\":\"1\"}}", options);
            try
            {
                Assert.IsFalse(crashed.IsFeasible, "a failed child must not be treated as constraint-satisfying");
                Assert.IsFalse(rejected.IsFeasible);
                Assert.IsTrue(accepted.IsFeasible);

                WLOptimizationTable.Write(directory, options, new[] { crashed, rejected, accepted });
                var json = JObject.Parse(File.ReadAllText(Path.Combine(directory, WLOptimizationTable.JsonFileName)));
                var rows = ((JArray)json["rows"]).ToDictionary(row => row["runId"].ToString(), row => row);
                Assert.AreEqual("accepted", rows.Single(pair => (int)pair.Value["rank"] == 1).Key);
                Assert.AreNotEqual(1, (int)rows["crashed"]["rank"]);
                Assert.IsFalse((bool)rows["crashed"]["feasible"]);
                Assert.IsTrue((bool)rows["crashed"]["failed"]);
                Assert.IsFalse((bool)rows["rejected"]["feasible"]);
                Assert.IsFalse((bool)rows["rejected"]["failed"]);
                Assert.IsTrue((bool)rows["accepted"]["feasible"]);

                var csv = File.ReadAllText(Path.Combine(directory, WLOptimizationTable.CsvFileName));
                StringAssert.Contains(",feasible,failed", csv.Split('\n')[0]);
                StringAssert.Contains(",false,true", csv);
                StringAssert.Contains(",false,false", csv);

                // With no accepted row at all, no row may be published as rank 1.
                WLOptimizationTable.Write(directory, options, new[] { crashed, rejected });
                var noWinner = JObject.Parse(File.ReadAllText(Path.Combine(directory, WLOptimizationTable.JsonFileName)));
                Assert.IsTrue(((JArray)noWinner["rows"]).All(row => (int)row["rank"] == 0),
                    "a failed/rejected-only table has no rank 1");
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void StandardTableObjectiveTieMatchesNativeSelection()
        {
            var previousCriterion = Config.Get("optimization-criterion", string.Empty);
            var previousMetrics = Config.Get("wl-optimization-table-metrics", string.Empty);
            var previousTieOrder = Config.Get("wl-optimization-table-parameter-tie-order", string.Empty);
            try
            {
                Config.Set("optimization-criterion", "{\"target\":\"Statistics.Sharpe Ratio\",\"extremum\":\"max\"}");
                Config.Set("wl-optimization-table-metrics", string.Empty);
                Config.Set("wl-optimization-table-parameter-tie-order", string.Empty);
                var options = WLTableConfig.ParseFromConfig();
                Assert.IsTrue(options.TieByCompletionOrder, "standard tables must keep native completion order on ties");

                var firstJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1\",\"OrderListHash\":\"first\"}}";
                var secondJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1\",\"OrderListHash\":\"second\"}}";
                var target = new Target("Statistics.Sharpe Ratio", new Maximization(), null);
                Assert.IsTrue(target.MoveAhead(firstJson));
                Assert.IsFalse(target.MoveAhead(secondJson), "native keeps the first completion on an equal objective");

                var rows = new[]
                {
                    WLRunRow.FromBacktestResult("first", new ParameterSet(1, new Dictionary<string, string> { { "Period", "2" } }), firstJson, options),
                    WLRunRow.FromBacktestResult("later", new ParameterSet(2, new Dictionary<string, string> { { "Period", "10" } }), secondJson, options)
                };
                Assert.AreEqual("first", WLOptimizationTable.RankRows(options, rows)[0].RunId,
                    "ordinal text '10' < '2' must not displace the native winner");
            }
            finally
            {
                Config.Set("optimization-criterion", previousCriterion);
                Config.Set("wl-optimization-table-metrics", previousMetrics);
                Config.Set("wl-optimization-table-parameter-tie-order", previousTieOrder);
            }
        }

        [Test]
        public void EfficiencyRatioIsNullWhenInSampleReturnIsNotPositive()
        {
            Assert.IsNull(new WLWalkForwardWindow { InSampleAnnualReturn = 0m, OutOfSampleAnnualReturn = 0.1m }.EfficiencyRatio);
            Assert.IsNull(new WLWalkForwardWindow { InSampleAnnualReturn = -0.2m, OutOfSampleAnnualReturn = -0.1m }.EfficiencyRatio);
            Assert.AreEqual(0.5m, new WLWalkForwardWindow { InSampleAnnualReturn = 0.2m, OutOfSampleAnnualReturn = 0.1m }.EfficiencyRatio);
        }

        private static string ResultStyleOrdersJson(IReadOnlyDictionary<int, Order> orders)
        {
            var settings = new JsonSerializerSettings
            {
                ContractResolver = new DefaultContractResolver
                {
                    NamingStrategy = new CamelCaseNamingStrategy
                    {
                        ProcessDictionaryKeys = false,
                        OverrideSpecifiedNames = true
                    }
                }
            };
            return JsonConvert.SerializeObject(new
            {
                State = new Dictionary<string, string> { ["Status"] = nameof(AlgorithmStatus.Completed) },
                orders
            }, settings);
        }

        private static void AssertNativeHashParity(Order order)
        {
            var orders = new Dictionary<int, Order> { { 1, order } };
            var native = orders.GetHash();
            var row = WLRunRow.FromBacktestResult(
                "native",
                new ParameterSet(1, new Dictionary<string, string>()),
                ResultStyleOrdersJson(orders),
                new WLTableOptions());
            Assert.AreEqual(native, row.OrderListHash);
        }

        [Test]
        public void RuntimeErrorResultIsFailedInfeasibleAndNeverRankOne()
        {
            const string runtimeErrorJson = "{\"State\":{\"Status\":\"RuntimeError\"},\"Statistics\":{\"Sharpe Ratio\":\"9\"}}";
            var options = new WLTableOptions { ObjectiveColumn = "Statistics.Sharpe Ratio", MaximizeObjective = true };
            var row = WLRunRow.FromBacktestResult("runtime-error",
                new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } }), runtimeErrorJson, options);

            Assert.AreEqual("failed", row.ProcessStatus);
            Assert.IsTrue(row.IsFailed);
            Assert.IsFalse(row.IsFeasible);

            var ranked = WLOptimizationTable.RankRows(options, new[] { row });
            Assert.AreEqual(0, ranked[0].Rank,
                "a RuntimeError child must never be rank 1, even when it is the only row");

            // Native selection and the table now agree: an explicit RuntimeError is never kept.
            var target = new Target("Statistics.Sharpe Ratio", new Maximization(), null);
            Assert.IsFalse(target.MoveAhead(runtimeErrorJson),
                "native Target.MoveAhead must ignore an explicit RuntimeError result");
            Assert.IsNull(target.Current);

            // The real standard-table path must agree as well: no native winner and no warning,
            // while ranking is unchanged.
            var previousTable = Config.Get("wl-optimization-table", "false");
            var previousResults = Config.Get("results-destination-folder", string.Empty);
            var previousCriterion = Config.Get("optimization-criterion", string.Empty);
            var previousParameters = Config.Get("parameters", "[]");
            var previousConstraints = Config.Get("constraints", "[]");
            var previousLogHandler = Log.LogHandler;
            var directory = Path.Combine(TestContext.CurrentContext.TestDirectory, $"wl-native-warning-{Guid.NewGuid():N}");
            try
            {
                Config.Set("wl-optimization-table", "true");
                Config.Set("results-destination-folder", directory);
                Config.Set("optimization-criterion", "{\"target\":\"Statistics.Sharpe Ratio\",\"extremum\":\"max\"}");
                Config.Set("parameters", "[{\"name\":\"Period\",\"min\":1,\"max\":1,\"step\":1}]");
                Config.Set("constraints", "[]");

                var logHandler = new QueueLogHandler();
                Log.LogHandler = logHandler;
                var parameterSet = new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } });
                using var optimizer = new CaptureProbeOptimizer(Program.BuildOptimizationPacket());
                optimizer.RegisterCapturedParameterSet("runtime-error", parameterSet);
                optimizer.RegisterRunning("runtime-error", parameterSet);
                optimizer.Emit(runtimeErrorJson, "runtime-error");
                Assert.IsNull(optimizer.WinningPeriod, "native selection must not keep the failed child");

                optimizer.WriteOptimizationTableIfEnabled();

                var published = JObject.Parse(File.ReadAllText(Path.Combine(directory, WLOptimizationTable.JsonFileName)));
                Assert.IsNull(published["nativeSelectionWarning"]?.Value<string>(),
                    "agreeing native/table selection must not emit a warning");

                var csv = File.ReadAllText(Path.Combine(directory, WLOptimizationTable.CsvFileName));
                StringAssert.Contains(",native_selection_warning", csv.Split('\n')[0]);
                Assert.IsFalse(csv.Contains("native optimizer selected", StringComparison.Ordinal));

                Assert.AreEqual(0,
                    logHandler.Logs.Count(entry => entry.Message.Contains("native optimizer selected a failed child")),
                    "no warning line should be logged when native selection agrees");
            }
            finally
            {
                Log.LogHandler = previousLogHandler;
                Config.Set("wl-optimization-table", previousTable);
                Config.Set("results-destination-folder", previousResults);
                Config.Set("optimization-criterion", previousCriterion);
                Config.Set("parameters", previousParameters);
                Config.Set("constraints", previousConstraints);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void RuntimeErrorResultBesideCompletedRowNeverRankOne()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"wl-runtime-error-{Guid.NewGuid():N}");
            var options = new WLTableOptions { ObjectiveColumn = "Statistics.Sharpe Ratio", MaximizeObjective = true };
            const string errorJson = "{\"State\":{\"Status\":\"RuntimeError\"},\"Statistics\":{\"Sharpe Ratio\":\"9\"}}";
            const string goodJson = "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1\"}}";
            var error = WLRunRow.FromBacktestResult("runtime-error",
                new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } }), errorJson, options);
            var good = WLRunRow.FromBacktestResult("completed",
                new ParameterSet(2, new Dictionary<string, string> { { "Period", "2" } }), goodJson, options);
            try
            {
                var ranked = WLOptimizationTable.RankRows(options, new[] { error, good });
                Assert.AreEqual("completed", ranked[0].RunId);
                Assert.AreEqual(1, ranked[0].Rank);
                var failedRow = ranked.Single(row => row.RunId == "runtime-error");
                Assert.AreEqual(2, failedRow.Rank, "a failed child must sort behind the accepted row");
                Assert.IsTrue(failedRow.IsFailed);
                Assert.IsFalse(failedRow.IsFeasible);

                WLOptimizationTable.Write(directory, options, new[] { error, good });
                var json = JObject.Parse(File.ReadAllText(Path.Combine(directory, WLOptimizationTable.JsonFileName)));
                var rows = ((JArray)json["rows"]).ToDictionary(row => row["runId"].ToString(), row => row);
                Assert.AreEqual(1, (int)rows["completed"]["rank"]);
                Assert.AreEqual(2, (int)rows["runtime-error"]["rank"]);
                Assert.IsTrue((bool)rows["runtime-error"]["failed"]);
                Assert.IsFalse((bool)rows["runtime-error"]["feasible"]);
                var csv = File.ReadAllText(Path.Combine(directory, WLOptimizationTable.CsvFileName));
                StringAssert.Contains("2,runtime-error,failed,", csv);
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void NonZeroExitWithResultFileIsFailedInfeasibleAndNeverRankOne()
        {
            if (Environment.OSVersion.Platform != PlatformID.Unix)
            {
                Assert.Ignore("This regression uses a /bin/sh child to simulate a failed Lean exit.");
            }

            var previousTable = Config.Get("wl-optimization-table", "false");
            var previousResults = Config.Get("results-destination-folder", string.Empty);
            var previousCriterion = Config.Get("optimization-criterion", string.Empty);
            var previousParameters = Config.Get("parameters", "[]");
            var previousLean = Config.Get("lean-binaries-location", string.Empty);
            var directory = Path.Combine(Path.GetTempPath(), $"wl-nonzero-exit-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(directory);
                Config.Set("wl-optimization-table", "true");
                Config.Set("results-destination-folder", directory);
                Config.Set("optimization-criterion", "{\"target\":\"Statistics.Sharpe Ratio\",\"extremum\":\"max\"}");
                Config.Set("parameters", "[{\"name\":\"Period\",\"min\":1,\"max\":2,\"step\":1}]");

                var script = Path.Combine(directory, "failing-lean.sh");
                File.WriteAllText(script,
                    "#!/bin/sh\n" +
                    "while [ $# -gt 0 ]; do\n" +
                    "  case \"$1\" in\n" +
                    "    --results-destination-folder) dir=\"$2\"; shift 2;;\n" +
                    "    --algorithm-id) id=\"$2\"; shift 2;;\n" +
                    "    *) shift;;\n" +
                    "  esac\n" +
                    "done\n" +
                    "printf '%s' '{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"9\"}}' > \"$dir/$id.json\"\n" +
                    "exit 7\n");
                File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Config.Set("lean-binaries-location", script);

                using var optimizer = new CaptureProbeOptimizer(Program.BuildOptimizationPacket());
                using var ended = new ManualResetEventSlim(false);
                optimizer.Ended += (s, e) => ended.Set();
                var previousLogHandler = Log.LogHandler;
                var logHandler = new QueueLogHandler();
                Log.LogHandler = logHandler;
                try
                {
                    var backtestId = optimizer.StartChild(
                        new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } }), "failed-exit");

                    // Subscribe and wait once: the row capture and native selection both happen
                    // before Ended, so no polling is needed (and no fast-exit race can hide it).
                    Assert.IsTrue(ended.Wait(TimeSpan.FromSeconds(15)),
                        "the child result must reach native selection");

                    Assert.AreEqual(1, optimizer.CapturedRunRows.Count, "the exited child's result must be captured");
                    var row = optimizer.CapturedRunRows.Single();
                    Assert.AreEqual("failed", row.ProcessStatus);
                    Assert.IsTrue(row.IsFailed);
                    Assert.IsFalse(row.IsFeasible);
                    var ranked = WLOptimizationTable.RankRows(WLTableConfig.ParseFromConfig(), optimizer.CapturedRunRows);
                    Assert.AreEqual(0, ranked[0].Rank,
                        "a child that exits nonzero must never be rank 1, even with a valid result file");

                    // The result file looks completed; the process exit code is the only signal that
                    // distinguishes this child from a completion. Native selection must reject it too.
                    Assert.IsTrue(File.Exists(Path.Combine(directory, backtestId, $"{backtestId}.json")),
                        "the failed child did write a valid-looking result file");
                    Assert.IsNull(optimizer.WinningPeriod,
                        "native selection must not keep the nonzero-exit child");

                    optimizer.WriteOptimizationTableIfEnabled();

                    var published = JObject.Parse(File.ReadAllText(Path.Combine(directory, WLOptimizationTable.JsonFileName)));
                    Assert.IsNull(published["nativeSelectionWarning"]?.Value<string>(),
                        "agreeing native/table selection must not emit a warning");

                    var csv = File.ReadAllText(Path.Combine(directory, WLOptimizationTable.CsvFileName));
                    StringAssert.Contains(",native_selection_warning", csv.Split('\n')[0]);
                    Assert.IsFalse(csv.Contains("native optimizer selected", StringComparison.Ordinal));
                    Assert.AreEqual(0,
                        logHandler.Logs.Count(entry => entry.Message.Contains("native optimizer selected a failed child")));
                }
                finally
                {
                    Log.LogHandler = previousLogHandler;
                }
            }
            finally
            {
                Config.Set("wl-optimization-table", previousTable);
                Config.Set("results-destination-folder", previousResults);
                Config.Set("optimization-criterion", previousCriterion);
                Config.Set("parameters", previousParameters);
                Config.Set("lean-binaries-location", previousLean);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void NormalNativeSelectionHasNoWarning()
        {
            var previousTable = Config.Get("wl-optimization-table", "false");
            var previousResults = Config.Get("results-destination-folder", string.Empty);
            var previousCriterion = Config.Get("optimization-criterion", string.Empty);
            var previousParameters = Config.Get("parameters", "[]");
            var previousConstraints = Config.Get("constraints", "[]");
            var previousLogHandler = Log.LogHandler;
            var directory = Path.Combine(TestContext.CurrentContext.TestDirectory, $"wl-no-warning-{Guid.NewGuid():N}");
            try
            {
                Config.Set("wl-optimization-table", "true");
                Config.Set("results-destination-folder", directory);
                Config.Set("optimization-criterion", "{\"target\":\"Statistics.Sharpe Ratio\",\"extremum\":\"max\"}");
                Config.Set("parameters", "[{\"name\":\"Period\",\"min\":1,\"max\":1,\"step\":1}]");
                Config.Set("constraints", "[]");

                var logHandler = new QueueLogHandler();
                Log.LogHandler = logHandler;
                var parameterSet = new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } });
                using var optimizer = new CaptureProbeOptimizer(Program.BuildOptimizationPacket());
                optimizer.RegisterCapturedParameterSet("normal", parameterSet);
                optimizer.RegisterRunning("normal", parameterSet);
                optimizer.Emit(
                    "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"1\",\"OrderListHash\":\"h\"}}",
                    "normal");
                optimizer.WriteOptimizationTableIfEnabled();

                var published = JObject.Parse(File.ReadAllText(Path.Combine(directory, WLOptimizationTable.JsonFileName)));
                Assert.IsNull(published["nativeSelectionWarning"]?.Value<string>(),
                    "a normal accepted selection must not produce a warning");

                var csv = File.ReadAllText(Path.Combine(directory, WLOptimizationTable.CsvFileName));
                StringAssert.Contains(",native_selection_warning", csv.Split('\n')[0]);
                Assert.IsFalse(csv.Contains("native optimizer selected", StringComparison.Ordinal));

                Assert.AreEqual(0,
                    logHandler.Logs.Count(entry => entry.Message.Contains("native optimizer selected a failed child")),
                    "a normal run must not log a warning line");
            }
            finally
            {
                Log.LogHandler = previousLogHandler;
                Config.Set("wl-optimization-table", previousTable);
                Config.Set("results-destination-folder", previousResults);
                Config.Set("optimization-criterion", previousCriterion);
                Config.Set("parameters", previousParameters);
                Config.Set("constraints", previousConstraints);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void NativeWarningUsesRunIdWhenWinnerSharesParametersWithFailedSibling()
        {
            var previousTable = Config.Get("wl-optimization-table", "false");
            var previousResults = Config.Get("results-destination-folder", string.Empty);
            var previousCriterion = Config.Get("optimization-criterion", string.Empty);
            var previousParameters = Config.Get("parameters", "[]");
            var previousConstraints = Config.Get("constraints", "[]");
            var previousLogHandler = Log.LogHandler;
            var directory = Path.Combine(TestContext.CurrentContext.TestDirectory, $"wl-warning-runid-{Guid.NewGuid():N}");
            try
            {
                Config.Set("wl-optimization-table", "true");
                Config.Set("results-destination-folder", directory);
                Config.Set("optimization-criterion", "{\"target\":\"Statistics.Sharpe Ratio\",\"extremum\":\"max\"}");
                Config.Set("parameters", "[{\"name\":\"Period\",\"min\":1,\"max\":1,\"step\":1}]");
                Config.Set("constraints", "[]");

                var logHandler = new QueueLogHandler();
                Log.LogHandler = logHandler;
                var parameterSet = new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } });
                using var optimizer = new CaptureProbeOptimizer(Program.BuildOptimizationPacket());
                optimizer.RegisterCapturedParameterSet("winner", parameterSet);
                optimizer.RegisterRunning("winner", parameterSet);
                optimizer.RegisterCapturedParameterSet("failed-sibling", parameterSet);
                optimizer.RegisterRunning("failed-sibling", parameterSet);
                optimizer.Emit(
                    "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"5\"}}", "winner");
                optimizer.Emit(
                    "{\"State\":{\"Status\":\"RuntimeError\"},\"Statistics\":{\"Sharpe Ratio\":\"1\"}}", "failed-sibling");

                Assert.AreEqual("winner", optimizer.Solution?.BacktestId);
                optimizer.WriteOptimizationTableIfEnabled();

                var published = JObject.Parse(File.ReadAllText(Path.Combine(directory, WLOptimizationTable.JsonFileName)));
                var rows = ((JArray)published["rows"]).ToDictionary(row => row["runId"].ToString(), row => row);
                Assert.IsTrue((bool)rows["failed-sibling"]["failed"], "the sibling is still a failed table row");
                Assert.IsNull(published["nativeSelectionWarning"]?.Value<string>(),
                    "a successful winner must not be blamed for a failed sibling with the same parameters");

                var csv = File.ReadAllText(Path.Combine(directory, WLOptimizationTable.CsvFileName));
                Assert.IsFalse(csv.Contains("native optimizer selected", StringComparison.Ordinal));
                Assert.AreEqual(0,
                    logHandler.Logs.Count(entry => entry.Message.Contains("native optimizer selected a failed child")));
            }
            finally
            {
                Log.LogHandler = previousLogHandler;
                Config.Set("wl-optimization-table", previousTable);
                Config.Set("results-destination-folder", previousResults);
                Config.Set("optimization-criterion", previousCriterion);
                Config.Set("parameters", previousParameters);
                Config.Set("constraints", previousConstraints);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void NativeWarningWithUncapturedWinnerRowDoesNotBlameSibling()
        {
            var previousTable = Config.Get("wl-optimization-table", "false");
            var previousResults = Config.Get("results-destination-folder", string.Empty);
            var previousCriterion = Config.Get("optimization-criterion", string.Empty);
            var previousParameters = Config.Get("parameters", "[]");
            var previousConstraints = Config.Get("constraints", "[]");
            var previousLogHandler = Log.LogHandler;
            var directory = Path.Combine(TestContext.CurrentContext.TestDirectory, $"wl-warning-missing-row-{Guid.NewGuid():N}");
            try
            {
                Config.Set("wl-optimization-table", "true");
                Config.Set("results-destination-folder", directory);
                Config.Set("optimization-criterion", "{\"target\":\"Statistics.Sharpe Ratio\",\"extremum\":\"max\"}");
                Config.Set("parameters", "[{\"name\":\"Period\",\"min\":1,\"max\":1,\"step\":1}]");
                Config.Set("constraints", "[]");

                var logHandler = new QueueLogHandler();
                Log.LogHandler = logHandler;
                var parameterSet = new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } });
                using var optimizer = new CaptureProbeOptimizer(Program.BuildOptimizationPacket());

                // The winner has no captured row; the failed sibling has identical parameters.
                optimizer.RegisterRunning("winner", parameterSet);
                optimizer.Emit(
                    "{\"State\":{\"Status\":\"Completed\"},\"Statistics\":{\"Sharpe Ratio\":\"5\"}}", "winner");
                optimizer.RegisterCapturedParameterSet("failed-sibling", parameterSet);
                optimizer.RegisterRunning("failed-sibling", parameterSet);
                optimizer.Emit(
                    "{\"State\":{\"Status\":\"RuntimeError\"},\"Statistics\":{\"Sharpe Ratio\":\"1\"}}", "failed-sibling");

                Assert.AreEqual("winner", optimizer.Solution?.BacktestId);
                Assert.AreEqual(1, optimizer.CapturedRunRows.Count, "only the failed sibling was captured");
                optimizer.WriteOptimizationTableIfEnabled();

                var published = JObject.Parse(File.ReadAllText(Path.Combine(directory, WLOptimizationTable.JsonFileName)));
                Assert.IsNull(published["nativeSelectionWarning"]?.Value<string>(),
                    "a known winner id with no captured row must not blame a sibling");

                var csv = File.ReadAllText(Path.Combine(directory, WLOptimizationTable.CsvFileName));
                Assert.IsFalse(csv.Contains("native optimizer selected", StringComparison.Ordinal));
                Assert.AreEqual(0,
                    logHandler.Logs.Count(entry => entry.Message.Contains("native optimizer selected a failed child")));
            }
            finally
            {
                Log.LogHandler = previousLogHandler;
                Config.Set("wl-optimization-table", previousTable);
                Config.Set("results-destination-folder", previousResults);
                Config.Set("optimization-criterion", previousCriterion);
                Config.Set("parameters", previousParameters);
                Config.Set("constraints", previousConstraints);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void NativeSelectionWarningSafetyNetStillReportsInjectedFailedRow()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"wl-warning-safety-net-{Guid.NewGuid():N}");
            var options = new WLTableOptions { ObjectiveColumn = "Statistics.Sharpe Ratio", MaximizeObjective = true };
            var failed = WLRunRow.FromBacktestResult("failed",
                new ParameterSet(1, new Dictionary<string, string> { { "Period", "1" } }),
                "{\"State\":{\"Status\":\"RuntimeError\"},\"Statistics\":{\"Sharpe Ratio\":\"9\"}}",
                options);
            var previousLogHandler = Log.LogHandler;
            var logHandler = new QueueLogHandler();
            Log.LogHandler = logHandler;
            try
            {
                // The warning stays as a safety net for any writer handed a failed native selection,
                // even though the native optimizer no longer produces one.
                WLOptimizationTable.Write(directory, options, new[] { failed }, failed.Parameters);

                var published = JObject.Parse(File.ReadAllText(Path.Combine(directory, WLOptimizationTable.JsonFileName)));
                var warning = published["nativeSelectionWarning"]?.Value<string>();
                Assert.IsNotNull(warning);
                StringAssert.Contains("State.Status=RuntimeError", warning);
                var csv = File.ReadAllText(Path.Combine(directory, WLOptimizationTable.CsvFileName));
                StringAssert.Contains("native optimizer selected a failed child", csv);
                StringAssert.Contains("State.Status=RuntimeError", csv);
                Assert.AreEqual(1,
                    logHandler.Logs.Count(entry => entry.Message.Contains("native optimizer selected a failed child")));
            }
            finally
            {
                Log.LogHandler = previousLogHandler;
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public void WalkForwardSummaryReportsNativeSelectionWarning()
        {
            var directory = Path.Combine(TestContext.CurrentContext.TestDirectory, $"wl-wfo-summary-{Guid.NewGuid():N}");
            try
            {
                var window = new WLWalkForwardWindow
                {
                    Index = 0,
                    InSampleStart = new DateTime(2024, 1, 1),
                    InSampleEndExclusive = new DateTime(2024, 1, 3),
                    OutOfSampleStart = new DateTime(2024, 1, 3),
                    OutOfSampleEndExclusive = new DateTime(2024, 1, 4),
                    SelectedParameters = new Dictionary<string, string> { { "Period", "1" } }
                };
                const string warning = "native optimizer selected a failed child (State.Status=RuntimeError, exit=0)";
                // Reflection keeps this assertion compilable against the pre-fix head, where the
                // property (and the summary field) simply do not exist.
                typeof(WLWalkForwardWindow).GetProperty("NativeSelectionWarning")?.SetValue(window, warning);

                WLWalkForward.WriteSummary(directory, new[] { window });

                var summary = JArray.Parse(File.ReadAllText(Path.Combine(directory, "wl-walk-forward-summary.json")));
                Assert.AreEqual(warning, summary[0]["nativeSelectionWarning"]?.Value<string>(),
                    "the WFO summary must carry the native-selection warning");
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        private sealed class CaptureProbeOptimizer : ConsoleLeanOptimizer
        {
            public CaptureProbeOptimizer(OptimizationNodePacket packet) : base(packet)
            {
            }

            public void Emit(string jsonBacktestResult, string backtestId)
            {
                NewResult(jsonBacktestResult, backtestId);
            }

            public string StartChild(ParameterSet parameterSet, string backtestName)
            {
                // Production launches under this lock; do the same here so a fast Exited callback
                // cannot consume the id before it is registered as running.
                lock (RunningParameterSetForBacktest)
                {
                    var backtestId = RunLean(parameterSet, backtestName);
                    RegisterRunning(backtestId, parameterSet);
                    return backtestId;
                }
            }

            public void RegisterRunning(string backtestId, ParameterSet parameterSet)
            {
                RunningParameterSetForBacktest[backtestId] = parameterSet;
            }

            public OptimizationResult Solution => Strategy.Solution;

            public string WinningPeriod => Strategy.Solution?.ParameterSet?.Value.TryGetValue("Period", out var period) == true
                ? period
                : null;
        }

        private sealed class WalkForwardDateProbe : WLStrategyBase
        {
            public override void Initialize()
            {
                UseWLWalkForwardDates();
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
            }
        }
    }
}