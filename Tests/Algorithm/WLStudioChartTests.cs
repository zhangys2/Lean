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
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Packets;
using QuantConnect.Securities;
using QuantConnect.Tests;
using QuantConnect.Tests.Common.Securities;
using QuantConnect.Tests.Engine.DataFeeds;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
    [NonParallelizable]
    public class WLStudioChartTests
    {
        private static readonly DateTime Day = new(2013, 10, 7);
        private static readonly Dictionary<string, string> PinnedHashes = new()
        {
            ["WLStyleFillForwardRegressionAlgorithm"] = "1c66a41541c7397e1e019825d8cffbae",
            ["WLStyleIndicatorSeriesRegressionAlgorithm"] = "774943f536505c3ea41a9b4ef2a050c4",
            ["WLStyleStopLimitRegressionAlgorithm"] = "ae368cfd9a5aec97e36cc3a338c5604e",
            ["WLStyleMarketOnOpenRegressionAlgorithm"] = "ce894bc642abfb5804422c522b959fbc",
            ["WLStyleMarketOnOpenExtendedHoursRegressionAlgorithm"] = "f9bd37c886adf0aefaed819c6b7fe2a5",
            ["WLStyleMarketOnCloseRegressionAlgorithm"] = "7547fa953e761e712a2325cd9b422518",
            ["WLStyleMarketOnCloseCutoffRegressionAlgorithm"] = "d41d8cd98f00b204e9800998ecf8427e",
            ["WLStylePortfolioRotationRegressionAlgorithm"] = "32327c536aebb3b90a6a564a901ce8d9",
            ["WLStylePortfolioStaleSymbolRegressionAlgorithm"] = "d41d8cd98f00b204e9800998ecf8427e",
            ["WLStyleOrderTimingRegressionAlgorithm"] = "bef165b8ea25307e44f2818149ae7c0d",
            ["WLStyleOvernightStopRegressionAlgorithm"] = "374889f72ee7ba04047be68429483f98",
            ["WLStylePerSymbolGapRegressionAlgorithm"] = "ee53618be311cf4e4701972085605649",
            ["WLStylePreExecuteCrossSymbolRegressionAlgorithm"] = "003718c4d6ab89302a5a766898f3d3e0"
        };

        [Test]
        public void OffPathWritesNothingAndCreatesNoCaptureState()
        {
            var algorithm = NewProbe(new Dictionary<string, string>());
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 5; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            algorithm.Complete();

            Assert.AreEqual(0, store.Saves);
            Assert.IsEmpty(store.Keys);
            Assert.IsFalse(algorithm.CaptureEnabled);
        }

        [TestCase("wl-charts", "yes")]
        [TestCase("wl-charts", "TRUEish")]
        [TestCase("wl-charts-symbols", "")]
        [TestCase("wl-charts-symbols", "SPY,SPY")]
        [TestCase("wl-charts-start", "2013-10-06")]
        [TestCase("wl-charts-start", "2013-10-07T25:00:00")]
        [TestCase("wl-charts-end", "2013-10-08")]
        [TestCase("wl-charts-max-bars", "0")]
        [TestCase("wl-charts-max-markers", "-1")]
        [TestCase("wl-charts-max-indicators", "x")]
        [TestCase("wl-charts-max-points", "0")]
        [TestCase("wl-charts-max-symbols", "0")]
        [TestCase("wl-charts-max-bytes", "255")]
        [TestCase("wl-charts-max-run-points", "0")]
        [TestCase("wl-charts-max-run-bytes", "255")]
        [TestCase("wl-charts-indicators", "STOCH")]
        public void InvalidParametersFailBeforeFirstBar(string key, string value)
        {
            var parameters = new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = "true",
                [WLStrategyBase.StudioChartsSymbolsKey] = "SPY",
                [key] = value
            };
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);

            Assert.That(() => algorithm.FinishSetup(), Throws.Exception, key);
            Assert.AreEqual(0, store.Saves, "initialization must fail before any chart write");
        }

        [Test]
        public void PresentNullSwitchFailsAtSetup()
        {
            var algorithm = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = null,
                [WLStrategyBase.StudioChartsSymbolsKey] = "SPY"
            });
            Assert.That(() => algorithm.FinishSetup(), Throws.ArgumentException);
        }

        [Test]
        public void ExplicitFalseIgnoresSubordinateKeys()
        {
            var algorithm = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = "false",
                [WLStrategyBase.StudioChartsSymbolsKey] = "SPY",
                [WLStrategyBase.StudioChartsMaxBarsKey] = "0"
            });
            algorithm.FinishSetup();
            Assert.IsFalse(algorithm.CaptureEnabled);
        }

        [Test]
        public void TimestampsCarryOffsetAcrossDstFoldAndGap()
        {
            var algorithm = NewProbe(Enabled("SPY", "2013-11-03", "2013-11-03"));
            algorithm.SetRunDates(new DateTime(2013, 11, 3), new DateTime(2013, 11, 3));
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            algorithm.Feed(new DateTime(2013, 11, 3, 1, 30, 0), 10m);
            algorithm.Feed(new DateTime(2013, 11, 3, 9, 31, 0), 11m);
            algorithm.Complete();

            var bars = (JArray)Json(store)["bars"];
            var first = bars[0];
            StringAssert.EndsWith("-04:00", Local(first));
            Assert.AreEqual("2013-11-03T05:31:00Z", Utc(first));
            StringAssert.EndsWith("-05:00", Local(bars[1]));
            Assert.AreEqual("2013-11-03T14:32:00Z", Utc(bars[1]));

            var gap = NewProbe(Enabled("SPY", "2014-03-09", "2014-03-09"));
            gap.SetRunDates(new DateTime(2014, 3, 9), new DateTime(2014, 3, 9));
            var gapStore = new CountingObjectStore();
            gap.SetObjectStore(gapStore);
            gap.FinishSetup();
            gap.Feed(new DateTime(2014, 3, 9, 9, 31, 0), 12m);
            gap.Complete();
            StringAssert.EndsWith("-04:00", Local(((JArray)Json(gapStore)["bars"])[0]));
        }

        [Test]
        public void HalfDayGapAndInclusiveBoundaries()
        {
            var algorithm = NewProbe(Enabled("SPY", "2013-11-29T09:30:00", "2013-11-29T12:00:00"));
            algorithm.SetRunDates(new DateTime(2013, 11, 29), new DateTime(2013, 11, 29));
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            algorithm.Feed(new DateTime(2013, 11, 29, 9, 29, 0), 1m); // end 09:30, included
            algorithm.Feed(new DateTime(2013, 11, 29, 10, 5, 0), 2m); // gap day, inside
            algorithm.Feed(new DateTime(2013, 11, 29, 12, 0, 0), 3m); // end 12:01, excluded
            algorithm.Feed(new DateTime(2013, 11, 30, 9, 31, 0), 4m); // outside
            algorithm.Complete();

            var bars = (JArray)Json(store)["bars"];
            Assert.AreEqual(2, bars.Count);
            Assert.AreEqual("2013-11-29T09:30:00-05:00", Local(bars[0]));
            Assert.AreEqual("2013-11-29T10:06:00-05:00", Local(bars[1]));
        }

        [Test]
        public void MissingSymbolAndSidIdentityUseSeparateKeys()
        {
            var algorithm = NewProbe(Enabled("SPY,QQQ", null, null));
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            algorithm.Feed(Day.AddHours(9.5), 100m);
            algorithm.Complete();

            var spyKey = store.Keys.Single(key =>
                key.Contains("SPY", StringComparison.Ordinal) && key.EndsWith("R735QTJ8XC9X.json", StringComparison.Ordinal));
            var spy = Json(store, spyKey);
            Assert.AreEqual("SPY", spy.Value<string>("symbol"));
            Assert.AreEqual("SPY R735QTJ8XC9X", spy.Value<string>("symbolId"));
            var missingKey = store.Keys.Single(key =>
                key.Contains("QQQ", StringComparison.Ordinal) && key.EndsWith(".json", StringComparison.Ordinal));
            var missing = Json(store, missingKey);
            Assert.AreEqual("missing", missing.Value<string>("status"));
            StringAssert.StartsWith("QQQ ", missing.Value<string>("symbolId"));
            Assert.AreNotEqual(JTokenType.Null, missing["symbolId"].Type);
            Assert.IsEmpty((JArray)missing["bars"]);
        }

        [Test]
        public void WarmupIsRecordedAndExcludedWithIndicatorReplay()
        {
            var parameters = Enabled("SPY", null, null);
            parameters[WLStrategyBase.StudioChartsIndicatorsKey] = "SMA";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 3; index++)
            {
                algorithm.Feed(Day.AddDays(-1).AddMinutes(9 * 60 + 31 + index), 50m + index);
            }
            algorithm.FinishWarmup();
            for (var index = 0; index < 25; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            algorithm.Complete();

            var document = Json(store);
            Assert.AreEqual(3, document.Value<int>("warmupBars"));
            Assert.AreEqual(25, ((JArray)document["bars"]).Count);
            var values = (JArray)document["indicators"][0]["series"][0]["values"];
            Assert.AreEqual(9, values.Count);
            Assert.IsTrue(values.All(value => Local(value).StartsWith("2013-10-07", StringComparison.Ordinal)));
        }

        [Test]
        public void BucketsPreserveOpenHighLowCloseVolumeAndLateFill()
        {
            var parameters = Enabled("SPY", null, null);
            parameters[WLStrategyBase.StudioChartsMaxBarsKey] = "3";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            var closes = new[] { 10m, 12m, 11m, 13m, 12m, 20m };
            for (var index = 0; index < closes.Length; index++)
            {
                var time = Day.AddHours(9).AddMinutes(31 + index);
                var high = index == closes.Length - 1 ? 25m : closes[index] + 1m;
                var low = closes[index] - 1m;
                algorithm.Feed(time, closes[index], high, low, closes[index], 10m + index);
            }
            algorithm.Complete();

            var document = Json(store);
            var bars = (JArray)document["bars"];
            // Occupancy-based span: six contiguous minute bars with max-bars=3 → three 2-minute buckets.
            Assert.AreEqual(3, bars.Count, "deterministic buckets must cover the whole interval");
            Assert.AreEqual(10m, bars[0].Value<decimal>("open"));
            Assert.AreEqual(13m, bars[0].Value<decimal>("high"));
            Assert.AreEqual(9m, bars[0].Value<decimal>("low"));
            Assert.AreEqual(12m, bars[0].Value<decimal>("close"));
            Assert.AreEqual(21m, bars[0].Value<decimal>("volume"));
            Assert.AreEqual(20m, bars[bars.Count - 1].Value<decimal>("close"));
            Assert.AreEqual(25m, bars[bars.Count - 1].Value<decimal>("high"));
            Assert.AreEqual(75m, bars.Sum(bar => bar.Value<decimal>("volume")));
            Assert.AreEqual(6, bars.Sum(bar => bar.Value<int>("sourceBars")));
            Assert.Greater(document["range"].Value<long>("bucketSpanTicks"), 0);
        }

        [Test]
        public void ExactCapacityIsNotTruncation()
        {
            var parameters = Enabled("SPY", null, null);
            parameters[WLStrategyBase.StudioChartsMaxBarsKey] = "3";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 3; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m);
            }
            algorithm.Complete();

            var document = Json(store);
            Assert.AreEqual("complete", document.Value<string>("status"));
            Assert.IsEmpty((JArray)document["truncations"]);
            Assert.AreEqual(3, ((JArray)document["bars"]).Count);
        }

        [TestCase("wl-charts-max-points", "6", "points")]
        public void EachPerSymbolBudgetRecordsExactTruncation(string key, string value, string expectedBudget)
        {
            var parameters = Enabled("SPY", null, null);
            parameters[key] = value;
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 10; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            algorithm.Complete();

            var document = Json(store);
            Assert.AreEqual("truncated", document.Value<string>("status"));
            var truncation = ((JArray)document["truncations"])
                .Single(row => row.Value<string>("budget") == expectedBudget);
            Assert.Greater(truncation.Value<int>("dropped"), 0);
            Assert.GreaterOrEqual(truncation.Value<int>("kept"), 0);
            Assert.AreEqual(int.Parse(value, CultureInfo.InvariantCulture), truncation.Value<int>("limit"));
            StringAssert.EndsWith("Z", truncation.Value<string>("fromUtc"));
        }

        [Test]
        public void ByteBudgetRejectsAnOversizeArtifact()
        {
            var parameters = Enabled("SPY", null, null);
            parameters[WLStrategyBase.StudioChartsMaxBytesKey] = "600";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 10; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            algorithm.Complete();

            var document = Json(store);
            Assert.AreEqual("rejected", document.Value<string>("status"));
            Assert.AreEqual("SPY R735QTJ8XC9X", document.Value<string>("symbolId"));
            Assert.AreEqual("total-budget-exceeded",
                ((JObject)document["rejection"]).Value<string>("reason"));
        }

        [Test]
        public void IndicatorCapRecordsExactTruncation()
        {
            var parameters = Enabled("SPY", null, null);
            parameters[WLStrategyBase.StudioChartsIndicatorsKey] = "SMA";
            parameters[WLStrategyBase.StudioChartsMaxIndicatorsKey] = "1";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 40; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            algorithm.Complete();

            var document = Json(store);
            var truncation = ((JArray)document["truncations"])
                .Single(row => row.Value<string>("budget") == "indicators");
            Assert.AreEqual(1, truncation.Value<int>("limit"));
            Assert.AreEqual(1, truncation.Value<int>("kept"));
            Assert.Greater(truncation.Value<int>("dropped"), 0);
        }

        [Test]
        public void RunBudgetsRejectRatherThanPublishPartialArtifacts()
        {
            var parameters = Enabled("SPY,IBM", null, null);
            parameters[WLStrategyBase.StudioChartsMaxRunPointsKey] = "3";
            parameters[WLStrategyBase.StudioChartsMaxBytesKey] = "3000";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 5; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m);
            }
            algorithm.Complete();

            var documents = store.Keys.Select(key => Json(store, key)).ToList();
            Assert.AreEqual(2, documents.Count);
            Assert.IsTrue(documents.Any(document => document.Value<string>("status") == "rejected"));
            Assert.IsTrue(documents.Any(document =>
                ((JObject)document["rejection"]).Value<string>("reason") == "run-budget-exceeded"));
        }

        [Test]
        public void AllLeanNativeIndicatorFamiliesHaveReadyValues()
        {
            var parameters = Enabled("SPY", null, null);
            parameters[WLStrategyBase.StudioChartsIndicatorsKey] = "SMA,EMA,BB,RSI,MACD,ATR";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 40; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            algorithm.Complete();

            var document = Json(store);
            var families = (JArray)document["indicators"];
            Assert.AreEqual(6, families.Count);
            var names = families.Select(family => family.Value<string>("name")).ToArray();
            CollectionAssert.AreEquivalent(new[] { "SMA", "EMA", "BB", "RSI", "MACD", "ATR" }, names);
            foreach (var family in families)
            {
                var series = (JArray)family["series"];
                Assert.IsNotEmpty(series);
                Assert.IsTrue(series.Any(row => ((JArray)row["values"]).Count > 0), family.Value<string>("name"));
            }
            var sma = families.Single(family => family.Value<string>("name") == "SMA");
            var firstValue = ((JArray)sma["series"][0]["values"])[0].Value<double>("value");
            Assert.AreEqual(109.5d, firstValue, 1e-10);
        }

        [Test]
        public void ExecutedOffPathRegressionPinsAreUnchanged()
        {
            Assert.AreEqual(13, PinnedHashes.Count);
            var all = RegressionTests.GetLocalRegressionTestParameters()
                .Select(data => data.Arguments[0])
                .OfType<RegressionTests.AlgorithmStatisticsTestParameters>()
                .ToList();
            foreach (var pair in PinnedHashes)
            {
                var parameters = all.Single(item => item.Algorithm == pair.Key);
                Config.Reset();
                var results = AlgorithmRunner.RunLocalBacktest(
                    parameters.Algorithm,
                    new Dictionary<string, string> { ["OrderListHash"] = pair.Value },
                    parameters.Language,
                    parameters.ExpectedFinalStatus,
                    customConfigurations: parameters.CustomConfigurations);
                Assert.AreEqual(pair.Value, results.Results.FinalStatistics["OrderListHash"], pair.Key);
            }
        }

        private static Dictionary<string, string> Enabled(string symbols, string start, string end)
        {
            var parameters = new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = "true",
                [WLStrategyBase.StudioChartsSymbolsKey] = symbols
            };
            if (start != null) parameters[WLStrategyBase.StudioChartsStartKey] = start;
            if (end != null) parameters[WLStrategyBase.StudioChartsEndKey] = end;
            return parameters;
        }

        private static ChartProbe NewProbe(Dictionary<string, string> parameters)
        {
            var algorithm = new ChartProbe();
            algorithm.Initialize();
            algorithm.SetParameters(new Dictionary<string, string>(parameters));
            return algorithm;
        }

        private static JObject Json(CountingObjectStore store, string key)
        {
            using var reader = new JsonTextReader(new StringReader(Encoding.UTF8.GetString(store.ReadBytes(key))))
            {
                DateParseHandling = DateParseHandling.None
            };
            return JObject.Load(reader);
        }

        private static JObject Json(CountingObjectStore store) => Json(
            store, store.Keys.Single(key => key.StartsWith("wl-studio-chart/", StringComparison.Ordinal)));

        private static string Local(JToken row) => row["timeLocal"].Value<string>();
        private static string Utc(JToken row) => row["timeUtc"].Value<string>();

        private sealed class ChartProbe : WLStrategyBase
        {
            public bool CaptureEnabled =>
                typeof(WLStrategyBase)
                    .GetField("_studioChartOptions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                    ?.GetValue(this) != null;

            public void FinishSetup() => InitializeWLStudioCharts();

            public void FinishWarmup() => OnWarmupFinished();

            public void Complete() => OnEndOfAlgorithm();

            public void SetRunDates(DateTime start, DateTime end)
            {
                SetStartDate(start);
                SetEndDate(end);
            }

            public void Feed(DateTime local, decimal price) =>
                Feed(local, price, price + 1m, price - 1m, price, 10m);

            public void Feed(DateTime local, decimal open, decimal high, decimal low, decimal close, decimal volume)
            {
                var symbol = QuantConnect.Symbol.Create("SPY", SecurityType.Equity, Market.USA);
                var bar = new TradeBar(local, symbol, open, high, low, close, volume, TimeSpan.FromMinutes(1));
                var utc = local.ConvertToUtc(TimeZones.NewYork);
                var slice = new Slice(local, new BaseData[] { bar }, utc);
                SetDateTime(utc);
                SetCurrentSlice(slice);
                OnData(slice);
            }

            public override void Initialize()
            {
                SetStartDate(2013, 10, 7);
                SetEndDate(2013, 10, 7);
                SetCash(100000m);
                var processor = new FakeOrderProcessor { TransactionManager = Transactions };
                Transactions.SetOrderProcessor(processor);
                SubscriptionManager.SetDataManager(new DataManagerStub(this));
                AddEquity("SPY", Resolution.Minute);
            }

            protected override void Initialize(BarHistory bars) { }

            protected override void Execute(BarHistory bars, int idx) { }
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
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            public void Dispose() { }
        }
    }
}
