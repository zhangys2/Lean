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
 *
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using NUnit.Framework;
using QuantConnect.Configuration;
using QuantConnect.Optimizer;
using QuantConnect.Optimizer.Launcher;
using QuantConnect.Optimizer.Objectives;
using QuantConnect.Optimizer.Parameters;
using QuantConnect.Optimizer.Strategies;

namespace QuantConnect.Tests.Optimizer
{
    /// <summary>
    /// A failed child (explicit non-Completed status, nonzero exit or no result) must never become
    /// <see cref="StepBaseOptimizationStrategy.Solution"/>, must never move the target, and must still
    /// close its round so strategies such as Euler can keep refining.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class NativeFailedChildSelectionTests
    {
        private const string RuntimeErrorJson =
            "{\"State\":{\"Status\":\"RuntimeError\"},\"Statistics\":{\"Sharpe Ratio\":\"9\"}}";

        private string _directory;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), $"p4fu1-native-{Guid.NewGuid():N}");
            Config.Set("results-destination-folder", _directory);
        }

        [TearDown]
        public void TearDown()
        {
            Config.Set("results-destination-folder", string.Empty);
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }

        private static string CompletedJson(decimal sharpe)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"{{\"State\":{{\"Status\":\"Completed\"}},\"Statistics\":{{\"Sharpe Ratio\":\"{sharpe}\"}}}}");
        }

        private static OptimizationNodePacket GridPacket()
        {
            return new OptimizationNodePacket
            {
                OptimizationStrategy = typeof(GridSearchOptimizationStrategy).FullName,
                Criterion = new Target("Statistics.Sharpe Ratio", new Maximization(), null),
                OptimizationParameters = new HashSet<OptimizationParameter>
                {
                    new OptimizationStepParameter("Period", 1, 2, 1)
                },
                MaximumConcurrentBacktests = 2
            };
        }

        private static ParameterSet Period(int value)
        {
            return new ParameterSet(value, new Dictionary<string, string> { { "Period", value.ToString(CultureInfo.InvariantCulture) } });
        }

        [Test]
        public void RuntimeErrorResultAloneIsNotSelected()
        {
            using var optimizer = new NativeSelectionProbe(GridPacket());
            optimizer.Register("bad", Period(1));

            optimizer.Emit(RuntimeErrorJson, "bad");

            Assert.IsNull(optimizer.Solution, "a RuntimeError child must not become Strategy.Solution");
            Assert.IsNull(optimizer.Current, "a RuntimeError child must not move the target");
        }

        [Test]
        public void NonZeroExitResultAloneIsNotSelected()
        {
            using var optimizer = new NativeSelectionProbe(GridPacket());
            optimizer.Register("bad", Period(1));

            optimizer.Emit(CompletedJson(9m), "bad", 7);

            Assert.IsNull(optimizer.Solution, "a nonzero-exit child must not become Strategy.Solution");
            Assert.IsNull(optimizer.Current, "a nonzero-exit child must not move the target");
        }

        [Test]
        public void RuntimeErrorResultBesideGoodChildIsNotSelected()
        {
            using var optimizer = new NativeSelectionProbe(GridPacket());
            optimizer.Register("good", Period(1));
            optimizer.Register("bad", Period(2));

            optimizer.Emit(CompletedJson(1m), "good");
            optimizer.Emit(RuntimeErrorJson, "bad");

            Assert.AreEqual("good", optimizer.Solution?.BacktestId);
            Assert.AreEqual(1m, optimizer.Current, "the failed child's better objective must not displace the good solution");
        }

        [Test]
        public void NonZeroExitResultBesideGoodChildIsNotSelected()
        {
            using var optimizer = new NativeSelectionProbe(GridPacket());
            optimizer.Register("good", Period(1));
            optimizer.Register("bad", Period(2));

            optimizer.Emit(CompletedJson(1m), "good");
            optimizer.Emit(CompletedJson(9m), "bad", 7);

            Assert.AreEqual("good", optimizer.Solution?.BacktestId);
            Assert.AreEqual(1m, optimizer.Current, "the failed child's better objective must not displace the good solution");
        }

        [TestCase("{\"Statistics\":{\"Profit\":\"10\"}}", true, TestName = "AbsentStateIsSelectable")]
        [TestCase("{\"StAtE\":{\"sTaTuS\":\"cOmPlEtEd\"},\"Statistics\":{\"Profit\":\"10\"}}", true, TestName = "CaseInsensitiveStateIsSelectable")]
        [TestCase("{\"State\":{\"Status\":\"\"},\"Statistics\":{\"Profit\":\"10\"}}", false, TestName = "EmptyStatusIsRejected")]
        [TestCase("{\"State\":{\"Status\":null},\"Statistics\":{\"Profit\":\"10\"}}", false, TestName = "NullStatusIsRejected")]
        [TestCase("{\"State\":{\"Status\":{}},\"Statistics\":{\"Profit\":\"10\"}}", false, TestName = "ObjectStatusIsRejectedWithoutThrowing")]
        [TestCase("{\"State\":{\"Status\":9},\"Statistics\":{\"Profit\":\"10\"}}", false, TestName = "NumericStatusIsRejected")]
        [TestCase("{\"State\":{},\"Statistics\":{\"Profit\":\"10\"}}", false, TestName = "MissingStatusIsRejected")]
        [TestCase("{\"State\":\"Completed\",\"Statistics\":{\"Profit\":\"10\"}}", false, TestName = "ScalarStateIsRejected")]
        public void StatusParsingIsStrictButNeverThrows(string json, bool selectable)
        {
            var target = new Target("Statistics.Profit", new Maximization(), null);

            Assert.DoesNotThrow(() =>
            {
                Assert.AreEqual(selectable, target.MoveAhead(json));
            });
            Assert.AreEqual(selectable ? 10m : (decimal?)null, target.Current);
        }

        private static OptimizationNodePacket EulerPacket(decimal minStep = 5)
        {
            return new OptimizationNodePacket
            {
                OptimizationStrategy = typeof(CountingEulerStrategy).AssemblyQualifiedName,
                Criterion = new Target("Statistics.Profit", new Maximization(), null),
                OptimizationParameters = new HashSet<OptimizationParameter>
                {
                    new OptimizationStepParameter("x", 0, 10, 10, minStep)
                },
                OptimizationStrategySettings = new StepBaseOptimizationStrategySettings { DefaultSegmentAmount = 2 },
                MaximumConcurrentBacktests = 4
            };
        }

        [TestCase("RuntimeError", true)]
        [TestCase("RuntimeError", false)]
        [TestCase("NonZeroExit", true)]
        [TestCase("NonZeroExit", false)]
        [TestCase("NoJson", true)]
        [TestCase("NoJson", false)]
        public void EulerRefinesWhenOneChildOfTheRoundFails(string failureMode, bool failureLast)
        {
            using var optimizer = new EulerProbe(EulerPacket());
            optimizer.Start();
            CollectionAssert.AreEqual(new[] { "0", "10" }, optimizer.ScheduledX);

            var winnerId = optimizer.IdFor("0");
            var failedId = optimizer.IdFor("10");
            var failureJson = failureMode == "RuntimeError"
                ? RuntimeErrorFailure(999m)
                : failureMode == "NoJson" ? string.Empty : BacktestResult.Create(999m).ToJson();
            var failureExit = failureMode == "NonZeroExit" ? 7 : 0;
            var winnerJson = BacktestResult.Create(10m).ToJson();

            if (failureLast)
            {
                optimizer.Emit(winnerId, winnerJson);
                optimizer.Emit(failedId, failureJson, failureExit);
            }
            else
            {
                optimizer.Emit(failedId, failureJson, failureExit);
                optimizer.Emit(winnerId, winnerJson);
            }

            CollectionAssert.AreEqual(new[] { "0", "10", "0", "5" }, optimizer.ScheduledX,
                "the failed child must close its Euler round so refinement is scheduled");
            Assert.AreEqual(0, optimizer.EndedCount, "a refinement round is still running");
            Assert.AreEqual(winnerId, optimizer.Solution?.BacktestId, "only the eligible child can win");

            // Count the actual strategy deliveries: one terminal null payload per failed id,
            // one eligible payload for the winner, and nothing twice.
            var deliveries = optimizer.StrategyProbe.Deliveries;
            var failedDeliveries = deliveries.Where(delivery => delivery.BacktestId == failedId).ToList();
            Assert.AreEqual(1, failedDeliveries.Count, "exactly one terminal push for the failed child");
            Assert.IsNull(failedDeliveries[0].JsonBacktestResult,
                "a failed child must be delivered as a null payload, never as failed JSON");
            var winnerDeliveries = deliveries.Where(delivery => delivery.BacktestId == winnerId).ToList();
            Assert.AreEqual(1, winnerDeliveries.Count, "exactly one terminal push for the winner");
            Assert.IsNotNull(winnerDeliveries[0].JsonBacktestResult);

            var refinementIds = optimizer.LaunchedIds.Skip(2).ToList();
            optimizer.Emit(refinementIds[0], BacktestResult.Create(1m).ToJson());
            optimizer.Emit(refinementIds[1], BacktestResult.Create(2m).ToJson());

            Assert.AreEqual(1, optimizer.EndedCount, "Ended fires once the refinement round completes");
            Assert.AreEqual(winnerId, optimizer.Solution?.BacktestId);
            Assert.AreEqual(4, optimizer.StrategyProbe.Deliveries.Count,
                "each of the four backtests is delivered once; the initial seed is excluded");
        }

        [Test]
        public void EulerEndsWhenALaterRoundIsAllFailedWhileRefinementIsStillPossible()
        {
            // minStep 1 leaves the refinement step 5 > 1: another round is possible, so the
            // assertion that none is launched is meaningful.
            using var optimizer = new EulerProbe(EulerPacket(minStep: 1));
            optimizer.Start();

            var first = optimizer.LaunchedIds.Take(2).ToList();
            optimizer.Emit(first[0], BacktestResult.Create(10m).ToJson());
            optimizer.Emit(first[1], BacktestResult.Create(1m).ToJson());
            CollectionAssert.AreEqual(new[] { "0", "10", "0", "5" }, optimizer.ScheduledX);

            var refinement = optimizer.LaunchedIds.Skip(2).Take(2).ToList();
            optimizer.Emit(refinement[0], RuntimeErrorFailure(999m));
            optimizer.Emit(refinement[1], RuntimeErrorFailure(999m));

            CollectionAssert.AreEqual(new[] { "0", "10", "0", "5" }, optimizer.ScheduledX,
                "an all-failed later round must not refine again around a stale winner");
            Assert.AreEqual(4, optimizer.LaunchedIds.Count, "no extra refinement round was launched");
            Assert.AreEqual(1, optimizer.EndedCount, "Ended fires exactly once");
            Assert.AreEqual(first[0], optimizer.Solution?.BacktestId,
                "a failed child must not displace the earlier completed winner");

            var failedDeliveries = optimizer.StrategyProbe.Deliveries
                .Where(delivery => delivery.BacktestId == refinement[0] || delivery.BacktestId == refinement[1])
                .ToList();
            Assert.AreEqual(2, failedDeliveries.Count, "each failed child is delivered exactly once");
            Assert.IsTrue(failedDeliveries.All(delivery => delivery.JsonBacktestResult == null),
                "failed children are delivered as null payloads");
        }

        private static string RuntimeErrorFailure(decimal profit)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"{{\"State\":{{\"Status\":\"RuntimeError\"}},\"Statistics\":{{\"Profit\":\"{profit}\"}}}}");
        }

        private sealed class CountingEulerStrategy : EulerSearchOptimizationStrategy
        {
            public List<(string BacktestId, string JsonBacktestResult)> Deliveries { get; } =
                new List<(string, string)>();

            public override void PushNewResults(OptimizationResult result)
            {
                if (!ReferenceEquals(result, OptimizationResult.Initial))
                {
                    Deliveries.Add((result.BacktestId, result.JsonBacktestResult));
                }

                base.PushNewResults(result);
            }
        }

        private sealed class NativeSelectionProbe : ConsoleLeanOptimizer
        {
            public NativeSelectionProbe(OptimizationNodePacket packet) : base(packet)
            {
            }

            public OptimizationResult Solution => Strategy.Solution;

            public decimal? Current => OptimizationTarget.Current;

            public void Register(string backtestId, ParameterSet parameterSet)
            {
                RunningParameterSetForBacktest[backtestId] = parameterSet;
            }

            public void Emit(string jsonBacktestResult, string backtestId, int? exitCode = null)
            {
                // Direct, parameterized call to the internal exit-code-aware entry point.
                RecordResult(jsonBacktestResult, backtestId, exitCode);
            }

            protected override void SendUpdate()
            {
            }
        }

        private sealed class EulerProbe : ConsoleLeanOptimizer
        {
            private readonly Dictionary<string, ParameterSet> _byId = new Dictionary<string, ParameterSet>();

            public EulerProbe(OptimizationNodePacket packet) : base(packet)
            {
                Strategy.NewParameterSet += (s, parameterSet) => ScheduledX.Add(parameterSet.Value["x"]);
                Ended += (s, e) => EndedCount++;
            }

            public List<string> ScheduledX { get; } = new List<string>();

            public IReadOnlyList<string> LaunchedIds => _byId.Keys.ToList();

            public int EndedCount { get; private set; }

            public CountingEulerStrategy StrategyProbe => (CountingEulerStrategy)Strategy;

            public OptimizationResult Solution => Strategy.Solution;

            public string IdFor(string x)
            {
                return _byId.Single(pair => pair.Value.Value["x"] == x).Key;
            }

            public void Emit(string backtestId, string jsonBacktestResult, int? exitCode = null)
            {
                RecordResult(jsonBacktestResult, backtestId, exitCode);
            }

            protected override string RunLean(ParameterSet parameterSet, string backtestName)
            {
                var backtestId = $"backtest-{_byId.Count + 1}";
                _byId[backtestId] = parameterSet;
                return backtestId;
            }

            protected override void AbortLean(string backtestId)
            {
            }

            protected override void SendUpdate()
            {
            }
        }
    }
}
