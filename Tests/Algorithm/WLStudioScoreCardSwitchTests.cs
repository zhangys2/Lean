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
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using NodaTime;
using NUnit.Framework;
using QuantConnect.Algorithm.CSharp.WLStyle;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Packets;
using QuantConnect.Statistics;
using QuantConnect.Tests.Engine.DataFeeds;

namespace QuantConnect.Tests.Algorithm
{
    /// <summary>
    /// Tests for the Studio scorecard switch (wl-scorecard): a run parameter that turns the opt-in
    /// WL ScoreCard on with default options after the strategy's Initialize has finished, only when
    /// the strategy has not enabled it itself. The switch follows the wl-charts pattern: absent
    /// means off, 'false' means off, any other value is refused at setup, and the starting equity
    /// is the cash after Studio's own overrides were applied.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class WLStudioScoreCardSwitchTests
    {
        [SetUp]
        public void ResetConfig()
        {
            // The probe reads the algorithm's own parameter map, but ApplyStudioOverrides also
            // inspects Config's "parameters"; a previous engine run in this process must not leak in.
            Config.Reset();
        }

        [Test]
        public void AbsentSwitchLeavesTheScoreCardOff()
        {
            var probe = NewProbe(new Dictionary<string, string>());
            probe.FinishSetup();

            Assert.IsFalse(probe.ScoreCardEnabled, "no parameter means no ScoreCard");
            probe.Complete();
            Assert.IsNull(probe.Report, "nothing was sampled, so there is no report");
        }

        [Test]
        public void FalseSwitchLeavesTheScoreCardOff()
        {
            var probe = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioScoreCardKey] = "false"
            });
            probe.FinishSetup();

            Assert.IsFalse(probe.ScoreCardEnabled, "'false' keeps the ScoreCard off");
        }

        [Test]
        public void TrueSwitchTurnsTheScoreCardOnWithDefaultOptions()
        {
            var probe = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioScoreCardKey] = "true"
            });
            var store = new CountingObjectStore();
            probe.SetObjectStore(store);
            var statistics = new CapturingStatisticsService();
            probe.SetStatisticsService(statistics);
            probe.FinishSetup();

            Assert.IsTrue(probe.ScoreCardEnabled, "'true' turns the ScoreCard on");
            Assert.AreEqual("wl-scorecard", probe.ScoreCardArtifactPrefix,
                "the switch uses the default options");

            probe.Feed(Utc(2024, 1, 20), 110m);
            probe.Feed(Utc(2024, 2, 20), 121m);
            probe.Complete();

            Assert.NotNull(probe.Report, "the switched-on ScoreCard produced a report");
            Assert.IsTrue(statistics.Summary.ContainsKey("WL_NetProfit"),
                "the report's summary metrics were published");
            Assert.IsTrue(store.Keys.Any(key => key.StartsWith("wl-scorecard/", StringComparison.Ordinal)),
                "the default artifacts were written under the default prefix");
        }

        [Test]
        public void TrueSwitchDoesNotOverrideAStrategyThatEnabledItself()
        {
            var probe = new SelfEnabledProbe();
            probe.Initialize();
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioScoreCardKey] = "true"
            });
            var store = new CountingObjectStore();
            probe.SetObjectStore(store);

            // Must not throw (enabling twice throws) and must keep the strategy's own options.
            probe.FinishSetup();

            Assert.IsTrue(probe.ScoreCardEnabled);
            Assert.AreEqual("my-own-prefix", probe.ScoreCardArtifactPrefix,
                "the strategy's own options win over the switch");
            probe.Feed(Utc(2024, 1, 20), 110m);
            probe.Complete();
            Assert.IsTrue(store.Keys.Any(key => key.StartsWith("my-own-prefix/", StringComparison.Ordinal)),
                "the artifacts went to the strategy's own prefix");
            Assert.IsFalse(store.Keys.Any(key => key.StartsWith("wl-scorecard/", StringComparison.Ordinal)),
                "the switch did not re-enable the ScoreCard with default options");
        }

        [TestCase("yes")]
        [TestCase("1")]
        [TestCase("TRUEish")]
        public void InvalidSwitchValuesAreRefusedAtSetup(string value)
        {
            var probe = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioScoreCardKey] = value
            });

            Assert.That(() => probe.FinishSetup(), Throws.ArgumentException,
                $"'{value}' is not 'true' or 'false'");
            Assert.IsFalse(probe.ScoreCardEnabled, "a refused switch enables nothing");
        }

        [Test]
        public void PresentNullSwitchIsRefusedAtSetup()
        {
            var probe = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioScoreCardKey] = null
            });

            Assert.That(() => probe.FinishSetup(), Throws.ArgumentException,
                "a present key with no value is refused, not read as off");
        }

        [Test]
        public void StartingEquityIsTheCashAfterStudioOverridesWereApplied()
        {
            // The switch is validated after ApplyStudioOverrides, so the starting equity the
            // ScoreCard records is the overridden cash, not the strategy's own SetCash value.
            var probe = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioScoreCardKey] = "true",
                [WLStrategyBase.StudioCashKey] = "50000"
            });
            probe.FinishSetup();

            Assert.IsTrue(probe.ScoreCardEnabled);
            Assert.AreEqual(50000m, probe.ScoreCardStartingEquity,
                "the starting equity is the cash after Studio's own overrides were applied");
            Assert.AreEqual(50000m, probe.Portfolio.CashBook[probe.AccountCurrency].Amount,
                "the override really set the cash");
        }

        [Test]
        public void OrdersAndClosedTradesAreIdenticalWithAndWithoutTheSwitch()
        {
            // A real engine run of a strategy that never enables the ScoreCard itself: the switch
            // only samples and writes artifacts, so orders and closed trades must be identical.
            // Both runs go through the real production PostInitialize, and the with-run must
            // actually have the ScoreCard on — a switch that did nothing would pass a pure
            // orders/trades comparison.
            var without = RunSmaCross(new Dictionary<string, string>());
            var with = RunSmaCross(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioScoreCardKey] = "true"
            });

            Assert.AreNotEqual(0, without.TradeCount, "the strategy trades on the sample data");
            Assert.IsFalse(without.ScoreCardEnabled,
                "without the parameter the production PostInitialize leaves the ScoreCard off");
            Assert.IsTrue(with.ScoreCardEnabled,
                "the production PostInitialize turned the ScoreCard on for the with-run");
            Assert.AreEqual(without.Orders, with.Orders,
                "the switch must not change the orders");
            Assert.AreEqual(without.Trades, with.Trades,
                "the switch must not change the closed trades");
        }

        [Test]
        public void ProductionPostInitializeTakesTheStartingEquityAfterTheOverrides()
        {
            // The real engine run goes through WLStrategyBase.PostInitialize, which applies
            // Studio's overrides before the switch reads the cash: the ScoreCard's starting
            // equity is the overridden cash, not the strategy's own SetCash value.
            var run = RunSmaCross(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioScoreCardKey] = "true",
                [WLStrategyBase.StudioCashKey] = "50000"
            });

            Assert.IsTrue(run.ScoreCardEnabled, "the switch turned the ScoreCard on");
            Assert.AreEqual(50000m, run.ScoreCardStartingEquity,
                "the starting equity is the cash after Studio's own overrides were applied");
        }

        private static (string Orders, string Trades, int TradeCount, bool ScoreCardEnabled,
            decimal ScoreCardStartingEquity) RunSmaCross(
            Dictionary<string, string> parameters)
        {
            Config.Reset();
            AlgorithmRunner.RunLocalBacktest(
                nameof(SmaCrossWLStyle),
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed,
                startDate: new DateTime(2013, 10, 7),
                endDate: new DateTime(2013, 10, 10),
                customConfigurations: new Dictionary<string, string>
                {
                    ["parameters"] = JsonConvert.SerializeObject(parameters)
                });

            var algorithm = AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;
            var orders = algorithm.Transactions.GetOrderTickets()
                .OrderBy(ticket => ticket.OrderId)
                .Select(ticket => string.Join("|",
                    ticket.OrderId, ticket.Symbol.Value, ticket.Quantity, ticket.OrderType,
                    ticket.Status, ticket.Time.ToString("O"), ticket.Tag ?? string.Empty,
                    ticket.QuantityFilled, ticket.AverageFillPrice))
                .ToArray();
            var closedTrades = algorithm.TradeBuilder.ClosedTrades;
            var trades = closedTrades
                .Select(trade => string.Join("|",
                    trade.Symbol.Value, trade.EntryTime.ToString("O"), trade.ExitTime.ToString("O"),
                    trade.Quantity, trade.EntryPrice, trade.ExitPrice, trade.ProfitLoss,
                    trade.TotalFees, trade.Direction))
                .ToArray();
            // The ScoreCard state the production PostInitialize left in the run algorithm.
            var options = typeof(WLStrategyBase)
                .GetField("_wlScoreCardOptions", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(algorithm);
            var startingEquity = typeof(WLStrategyBase)
                .GetField("_wlScoreCardStartingEquity", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(algorithm);
            return (string.Join("\n", orders), string.Join("\n", trades), closedTrades.Count,
                options != null, startingEquity is decimal equity ? equity : 0m);
        }

        private static DateTime Utc(int year, int month, int day) =>
            new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

        private static SwitchProbe NewProbe(Dictionary<string, string> parameters)
        {
            var probe = new SwitchProbe();
            probe.Initialize();
            probe.SetParameters(new Dictionary<string, string>(parameters));
            return probe;
        }

        /// <summary>
        /// A strategy that never enables the ScoreCard itself. FinishSetup runs the real
        /// production PostInitialize (WLStrategyBase.PostInitialize): Studio's overrides, then
        /// the switch, then the charts switch and the engine's own post-initialize — the same
        /// code path a real run takes, so these tests do not pass behind a helper's duplicate
        /// sequence.
        /// </summary>
        private class SwitchProbe : WLStrategyBase
        {
            public bool ScoreCardEnabled =>
                typeof(WLStrategyBase)
                    .GetField("_wlScoreCardOptions", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.GetValue(this) != null;

            public string ScoreCardArtifactPrefix =>
                ((WLScoreCardOptions)typeof(WLStrategyBase)
                    .GetField("_wlScoreCardOptions", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(this))?.ArtifactKeyPrefix;

            public decimal ScoreCardStartingEquity =>
                (decimal)typeof(WLStrategyBase)
                    .GetField("_wlScoreCardStartingEquity", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(this);

            public WLBacktestReport Report => WLBacktestReport;

            public void FinishSetup() => PostInitialize();

            public void Complete() => OnEndOfAlgorithm();

            public void Feed(DateTime utcTime, decimal cash)
            {
                SetCash(cash);
                var localTime = Instant.FromDateTimeUtc(utcTime).InZone(TimeZone).LocalDateTime.ToDateTimeUnspecified();
                var symbol = QuantConnect.Symbol.Create("SPY", SecurityType.Equity, QuantConnect.Market.USA);
                var bar = new TradeBar(localTime, symbol, cash, cash, cash, cash, 100m, TimeSpan.FromMinutes(1));
                var slice = new Slice(localTime, new BaseData[] { bar }, utcTime);
                SetDateTime(utcTime);
                SetCurrentSlice(slice);
                OnData(slice);
                ((IBacktestSliceHooks)this).AfterClosingScan(slice);
            }

            public override void Initialize()
            {
                SetAlgorithmId(GetType().Name);
                SetCash(100m);
                SetTimeZone("America/Los_Angeles");
                // The real PostInitialize refuses an end date before the start date, and a bare
                // probe has no data feed to create the default benchmark security with.
                SetStartDate(2024, 1, 1);
                SetEndDate(2024, 12, 31);
                SetBenchmark((_) => 100m);
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
            }
        }

        /// <summary>A strategy that enables the ScoreCard itself, with its own options.</summary>
        private sealed class SelfEnabledProbe : SwitchProbe
        {
            public override void Initialize()
            {
                base.Initialize();
                EnableWLScoreCard(new WLScoreCardOptions { ArtifactKeyPrefix = "my-own-prefix" });
            }
        }

        private sealed class CapturingStatisticsService : IStatisticsService
        {
            public Dictionary<string, string> Summary { get; } = new(StringComparer.Ordinal);
            public int Writes { get; private set; }

            public StatisticsResults StatisticsResults() => new();

            public void SetSummaryStatistic(string name, string value)
            {
                Writes++;
                Summary[name] = value;
            }
        }

        private sealed class CountingObjectStore : IObjectStore
        {
            private readonly Dictionary<string, byte[]> _items = new(StringComparer.Ordinal);
            public int Saves { get; private set; }
            public long MaxSize => long.MaxValue;
            public int MaxFiles => int.MaxValue;
            public ICollection<string> Keys => _items.Keys;

            public event EventHandler<ObjectStoreErrorRaisedEventArgs> ErrorRaised
            {
                add { } remove { }
            }

            public void Initialize(int userId, int projectId, string userToken, Controls controls, AlgorithmMode algorithmMode) { }
            public bool ContainsKey(string path) => _items.ContainsKey(path);
            public byte[] ReadBytes(string path) => _items[path];
            public bool SaveBytes(string path, byte[] contents) { Saves++; _items[path] = contents; return true; }
            public bool Delete(string path) => _items.Remove(path);
            public string GetFilePath(string path) => path;
            public void Clear() => _items.Clear();
            public IEnumerator<KeyValuePair<string, byte[]>> GetEnumerator() => _items.GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            public void Dispose() { }
        }
    }
}
