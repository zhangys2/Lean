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
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Data;
using QuantConnect.Interfaces;
using QuantConnect.Optimizer;
using QuantConnect.Optimizer.Objectives;
using QuantConnect.Optimizer.Parameters;
using QuantConnect.Optimizer.Strategies;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
    public class WLPhase4ParameterExportTests
    {
        private static string ScratchDirectory
        {
            get
            {
                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tmp", "lean-p4", "t6");
                Directory.CreateDirectory(directory);
                return directory;
            }
        }

        [Test]
        public void WritesInvariantGridAndDisabledDefaultAndDeserializesForLean()
        {
            var originalCulture = CultureInfo.CurrentCulture;
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                WLParameterExport.Write(path, new[]
                {
                    new WLParameterSpec("period", typeof(int), 2, 1, 3, 1),
                    new WLParameterSpec("threshold", typeof(decimal), 0.2m, 0.1m, 0.3m, 0.2m),
                    new WLParameterSpec("fixed", typeof(decimal), 0.25m, 0.1m, 0.3m, 0.1m, Enabled: false)
                }, new WLOptimizationExportOptions { MaximumGridRuns = 6 });

                var config = JObject.Parse(File.ReadAllText(path));
                Assert.AreEqual(
                    "QuantConnect.Optimizer.Strategies.GridSearchOptimizationStrategy",
                    (string)config["optimization-strategy"]);
                Assert.AreEqual("Statistics.Net Profit", (string)config["optimization-criterion"]["target"]);
                Assert.AreEqual(3, config["parameters"].Count());
                Assert.AreEqual("0.1", (string)config["parameters"][1]["min"]);
                Assert.AreEqual("0.3", (string)config["parameters"][1]["max"]);
                Assert.AreEqual("0.25", (string)config["parameters"][2]["min"]);
                Assert.AreEqual("0.25", (string)config["parameters"][2]["max"]);
                Assert.AreEqual("0.2", (string)config["parameters"][1]["minStep"]);

                var parsed = JsonConvert.DeserializeObject<HashSet<OptimizationParameter>>(config["parameters"].ToString());
                Assert.AreEqual(3, parsed.Count);
                Assert.IsTrue(parsed.All(parameter => parameter is OptimizationStepParameter));

                var grid = new GridSearchOptimizationStrategy();
                grid.Initialize(
                    new Target("Statistics.Net Profit", new Maximization(), null),
                    new List<Constraint>(),
                    parsed,
                    new StepBaseOptimizationStrategySettings());
                var candidates = new List<ParameterSet>();
                grid.NewParameterSet += (_, candidate) => candidates.Add(candidate);
                grid.PushNewResults(OptimizationResult.Initial);
                Assert.AreEqual(6, candidates.Count);
                Assert.AreEqual(6, candidates.Select(candidate => string.Join(",", candidate.Value.OrderBy(pair => pair.Key))).Distinct().Count());
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }

        [Test]
        public void RejectsInvalidObjectiveNameAndCliParameterSyntax()
        {
            var range = new[] { new WLParameterSpec("period", typeof(int), 2, 1, 3, 1) };
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            Assert.Throws<ArgumentException>(() => WLParameterExport.Write(
                path, range, new WLOptimizationExportOptions { Objective = "Statistics.NotARealMetric" }));
            Assert.Throws<ArgumentException>(() => WLParameterExport.Write(
                path, new[] { range[0] with { Name = "bad,name" } }, new WLOptimizationExportOptions()));
            Assert.Throws<ArgumentException>(() => WLParameterExport.Write(
                path, new[] { range[0] with { Name = "bad'name" } }, new WLOptimizationExportOptions()));
        }

        [Test]
        public void RefusesOversizedCartesianGridBeforeWriting()
        {
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            Assert.Throws<InvalidOperationException>(() => WLParameterExport.Write(path, new[]
            {
                new WLParameterSpec("a", typeof(int), 1, 1, 3, 1),
                new WLParameterSpec("b", typeof(decimal), 0.1m, 0.1m, 0.3m, 0.1m)
            }, new WLOptimizationExportOptions { MaximumGridRuns = 8 }));
            Assert.IsFalse(File.Exists(path));
        }

        [Test]
        public void RejectsEmptyDiscoveredRangesAndBaseConfigOverwrite()
        {
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            Assert.Throws<InvalidOperationException>(() => WLParameterExport.Write(
                path, Array.Empty<WLParameterSpec>(), new WLOptimizationExportOptions()));
            Assert.Throws<ArgumentException>(() => WLParameterExport.Write(
                path,
                new[] { new WLParameterSpec("period", typeof(int), 2, 1, 3, 1) },
                new WLOptimizationExportOptions { BaseConfigPath = path }));
        }

        [Test]
        public void RejectsStaleRequestedNames()
        {
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            Assert.Throws<ArgumentException>(() => WLParameterExport.Write(
                path,
                new[] { new WLParameterSpec("period", typeof(int), 2, 1, 3, 1) },
                new WLOptimizationExportOptions { RequestedNames = new[] { "missing" } }));
        }

        [Test]
        public void DoesNotOverwriteAnExistingConfigFile()
        {
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, "caller-config");
            try
            {
                Assert.Throws<IOException>(() => WLParameterExport.Write(
                    path,
                    new[] { new WLParameterSpec("period", typeof(int), 2, 1, 3, 1) },
                    new WLOptimizationExportOptions()));
                Assert.AreEqual("caller-config", File.ReadAllText(path));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Test]
        public void IntegerGridEnumeratesStringsAcceptedByAddParameterInt()
        {
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            try
            {
                WLParameterExport.Write(path, new[]
                {
                    new WLParameterSpec("period", typeof(int), 2, 1, 3, 1),
                    new WLParameterSpec("threshold", typeof(decimal), 0.2m, 0.1m, 0.3m, 0.2m)
                }, new WLOptimizationExportOptions { MaximumGridRuns = 6 });

                var config = JObject.Parse(File.ReadAllText(path));
                foreach (var field in new[] { "min", "max", "step", "minStep" })
                {
                    Assert.AreEqual(JTokenType.Integer, config["parameters"][0][field].Type, field);
                }

                var parsed = JsonConvert.DeserializeObject<HashSet<OptimizationParameter>>(config["parameters"].ToString());
                var grid = new GridSearchOptimizationStrategy();
                grid.Initialize(
                    new Target("Statistics.Net Profit", new Maximization(), null),
                    new List<Constraint>(),
                    parsed,
                    new StepBaseOptimizationStrategySettings());
                var candidates = new List<ParameterSet>();
                grid.NewParameterSet += (_, candidate) => candidates.Add(candidate);
                grid.PushNewResults(OptimizationResult.Initial);

                var periods = candidates.Select(candidate => candidate.Value["period"]).Distinct().OrderBy(value => value).ToArray();
                CollectionAssert.AreEqual(new[] { "1", "2", "3" }, periods);
                foreach (var period in periods)
                {
                    var expected = int.Parse(period, CultureInfo.InvariantCulture);
                    Assert.AreEqual(expected, Convert.ChangeType(period, typeof(int), CultureInfo.InvariantCulture));
                    var probe = new IntParameterProbe();
                    probe.SetParameters(new Dictionary<string, string> { ["period"] = period });
                    Assert.AreEqual(expected, probe.RegisterPeriod());
                }
            }
            finally
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }

        [Test]
        public void GridCountMatchesLeanEnumeratorAtDecimalBoundaries()
        {
            var onePointPath = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            try
            {
                Assert.DoesNotThrow(() => WLParameterExport.Write(onePointPath, new[]
                {
                    new WLParameterSpec("wide", typeof(decimal), 0m, 0m,
                        59999999999999999999999999999m, 60000000000000000000000000000m)
                }, new WLOptimizationExportOptions { MaximumGridRuns = 10 }));
                Assert.IsTrue(File.Exists(onePointPath));
            }
            finally
            {
                if (File.Exists(onePointPath))
                {
                    File.Delete(onePointPath);
                }
            }

            var hugePath = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            Assert.Throws<InvalidOperationException>(() => WLParameterExport.Write(hugePath, new[]
            {
                new WLParameterSpec("tiny", typeof(decimal), 1000000000m, 1000000000m, 1000000000m,
                    0.0000000000000000000000000001m)
            }, new WLOptimizationExportOptions()));
            Assert.IsFalse(File.Exists(hugePath));
        }

        [Test]
        public void ObjectiveAllowlistRefusesMissingAndMisParsedMetrics()
        {
            var range = new[] { new WLParameterSpec("period", typeof(int), 2, 1, 3, 1) };
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            foreach (var objective in new[]
            {
                "Statistics.WL_APR", "Statistics.WL_NetProfit", "Statistics.WL_ProfitFactor",
                "Statistics.WL_Sharpe", "Statistics.Total Fees"
            })
            {
                Assert.Throws<ArgumentException>(() => WLParameterExport.Write(
                    path, range, new WLOptimizationExportOptions { Objective = objective }), objective);
                Assert.IsFalse(File.Exists(path));
            }

            // StatisticsBuilder formats fees as "$0.00"; ToDecimal treats '$' as a digit and
            // inverts the order, so the optimizer cannot rank this metric.
            string FeeResult(string fee) => new JObject
            {
                ["Statistics"] = new JObject { ["Total Fees"] = fee }
            }.ToString();
            var maximize = new Target("Statistics.Total Fees", new Maximization(), null);
            Assert.IsTrue(maximize.MoveAhead(FeeResult("$12.34")));
            // Inverted: the cheaper fee now beats the more expensive one under max.
            Assert.IsTrue(maximize.MoveAhead(FeeResult("$3.44")));

            var acceptedPath = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            try
            {
                Assert.DoesNotThrow(() => WLParameterExport.Write(
                    acceptedPath, range, new WLOptimizationExportOptions { Objective = "Statistics.Net Profit" }));
            }
            finally
            {
                if (File.Exists(acceptedPath))
                {
                    File.Delete(acceptedPath);
                }
            }
        }

        [Test]
        public void RejectsLeadingHyphenParameterName()
        {
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            Assert.Throws<ArgumentException>(() => WLParameterExport.Write(path, new[]
            {
                new WLParameterSpec("-period", typeof(int), 2, 1, 3, 1)
            }, new WLOptimizationExportOptions()));
            Assert.IsFalse(File.Exists(path));
        }

        [Test]
        public void StrategyExportHookWritesTheRegisteredIntegerRange()
        {
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var probe = new IntParameterProbe();
                probe.SetParameters(new Dictionary<string, string>());
                probe.WriteExport(path, new WLOptimizationExportOptions());

                var config = JObject.Parse(File.ReadAllText(path));
                Assert.AreEqual(1, config["parameters"].Count());
                Assert.AreEqual("period", (string)config["parameters"][0]["name"]);
                Assert.AreEqual(JTokenType.Integer, config["parameters"][0]["min"].Type);
                Assert.AreEqual(1, (long)config["parameters"][0]["min"]);
                Assert.AreEqual(3, (long)config["parameters"][0]["max"]);
            }
            finally
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }

        [Test]
        public void GridBudgetBoundariesMatchLeanEstimator()
        {
            AssertGridBudget(decimal.MaxValue, decimal.MaxValue, 1m, 1, 1);
            AssertGridBudget(1000000000m, 1000000000m, 0.0000000000000000000000000001m, 500000001, 500000001);
            AssertGridBudget(0m, 50000000000000000000000000000m, 10000000000000000000000000000m, 6, 6);

            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            Assert.Throws<InvalidOperationException>(() => WLParameterExport.Write(path, new[]
            {
                new WLParameterSpec("six", typeof(decimal), 0m, 0m,
                    50000000000000000000000000000m, 10000000000000000000000000000m)
            }, new WLOptimizationExportOptions { MaximumGridRuns = 5 }));
            Assert.IsFalse(File.Exists(path));
        }

        [Test]
        public void RejectsIntegerSpecsOutsideInt32()
        {
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            Assert.Throws<ArgumentException>(() => WLParameterExport.Write(path, new[]
            {
                new WLParameterSpec("period", typeof(int), 2147483648, 1, 2147483648, 1)
            }, new WLOptimizationExportOptions()));
            Assert.Throws<ArgumentException>(() => WLParameterExport.Write(path, new[]
            {
                new WLParameterSpec("negative", typeof(int), -2147483649, -2147483649, 0, 1)
            }, new WLOptimizationExportOptions()));
            Assert.Throws<ArgumentException>(() => WLParameterExport.Write(path, new[]
            {
                new WLParameterSpec("step", typeof(int), 0, 0, 1, 2147483648)
            }, new WLOptimizationExportOptions()));
            Assert.IsFalse(File.Exists(path));
        }

        [Test]
        public void RejectsGridsLargerThanALongBudgetAtLongMaxValue()
        {
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            Assert.Throws<InvalidOperationException>(() => WLParameterExport.Write(path, new[]
            {
                new WLParameterSpec("huge", typeof(decimal), 0m, 0m, decimal.MaxValue,
                    0.0000000000000000000000000001m)
            }, new WLOptimizationExportOptions { MaximumGridRuns = long.MaxValue }));
            Assert.IsFalse(File.Exists(path));
        }

        private static void AssertGridBudget(decimal min, decimal max, decimal step, long budget, int expectedEstimate)
        {
            var strategy = new GridSearchOptimizationStrategy();
            strategy.Initialize(
                new Target("Statistics.Net Profit", new Maximization(), null),
                new List<Constraint>(),
                new HashSet<OptimizationParameter> { new OptimizationStepParameter("grid", min, max, step) },
                new StepBaseOptimizationStrategySettings());
            Assert.AreEqual(expectedEstimate, strategy.GetTotalBacktestEstimate());

            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            try
            {
                Assert.DoesNotThrow(() => WLParameterExport.Write(path, new[]
                {
                    new WLParameterSpec("grid", typeof(decimal), min, min, max, step)
                }, new WLOptimizationExportOptions { MaximumGridRuns = budget }));
            }
            finally
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }

        [Test]
        public void RefusesSingleDimensionAboveLean32BitIndexLimit()
        {
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            Assert.Throws<InvalidOperationException>(() => WLParameterExport.Write(path, new[]
            {
                new WLParameterSpec("wide", typeof(decimal), 0m, 0m, int.MaxValue, 1m)
            }, new WLOptimizationExportOptions { MaximumGridRuns = long.MaxValue }));
            Assert.IsFalse(File.Exists(path));
        }

        [Test]
        public void RefusesCartesianProductAboveLean32BitIdLimit()
        {
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            Assert.Throws<InvalidOperationException>(() => WLParameterExport.Write(path, new[]
            {
                new WLParameterSpec("a", typeof(decimal), 0m, 0m, 59999m, 1m),
                new WLParameterSpec("b", typeof(decimal), 0m, 0m, 49999m, 1m)
            }, new WLOptimizationExportOptions { MaximumGridRuns = 3000000000 }));
            Assert.IsFalse(File.Exists(path));
        }

        [Test]
        public void AcceptsExactlyInt32MaxValueGridPoints()
        {
            var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N") + ".json");
            try
            {
                Assert.DoesNotThrow(() => WLParameterExport.Write(path, new[]
                {
                    new WLParameterSpec("exact", typeof(decimal), 0m, 0m, (decimal)int.MaxValue - 1m, 1m)
                }, new WLOptimizationExportOptions { MaximumGridRuns = int.MaxValue }));
                Assert.IsTrue(File.Exists(path));
            }
            finally
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }

        [Test]
        public void ParameterExportRegressionAlgorithmKeepsThePinnedOrderHash()
        {
            var run = AlgorithmRunner.RunLocalBacktest(
                nameof(QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ParameterExportRegressionAlgorithm),
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed);

            Assert.AreEqual("243faeb49aa36e88e492e9f648f69fa0", run.Results.FinalStatistics["OrderListHash"]);
        }

        private sealed class IntParameterProbe : WLStrategyBase
        {
            public override void Initialize()
            {
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int index)
            {
            }

            public int RegisterPeriod() => AddParameter("period", 2, 1, 3, 1);

            public void WriteExport(string path, WLOptimizationExportOptions options)
            {
                RegisterPeriod();
                ExportWLParameters(path, options);
            }
        }
    }
}
