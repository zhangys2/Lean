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
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using QuantConnect.Algorithm.CSharp.WLStyle;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Packets;
using QuantConnect.Securities;
using QuantConnect.Tests.Common.Securities;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
    [NonParallelizable]
    public class WLStudioChartTests
    {
        private const string RegressionName = nameof(WLStudioChartRegressionAlgorithm);
        private static readonly DateTime SessionDay = new(2013, 10, 7);

        // Pin values read from the pre-change checkout; chart capture must not alter them.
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
        public void ThirteenRegressionPinsAreUnchanged()
        {
            Assert.AreEqual(13, PinnedHashes.Count);
            foreach (var pair in PinnedHashes)
            {
                var type = typeof(WLStudioChartRegressionAlgorithm).Assembly.GetType(
                    "QuantConnect.Algorithm.CSharp." + pair.Key, throwOnError: true);
                var definition = (IRegressionAlgorithmDefinition)Activator.CreateInstance(type);
                Assert.AreEqual(pair.Value, definition.ExpectedStatistics["OrderListHash"], $"pin for {pair.Key}");
            }
        }

        [Test]
        public void ChartsOffByDefaultWriteNothing()
        {
            var algorithm = NewProbe(new Dictionary<string, string>());
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FeedBar(SessionDay.AddHours(9.5), 100m, 101m, 99m, 100m, 1000m);
            algorithm.Complete();

            Assert.AreEqual(0, store.Saves);
            Assert.IsEmpty(store.Keys);
        }

        [Test]
        public void SerializationHappensOnceAtEndWithOneSavePerSymbol()
        {
            var algorithm = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = "true",
                [WLStrategyBase.StudioChartsSymbolsKey] = "SPY,IBM"
            });
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            for (var bar = 0; bar < 5; bar++)
            {
                algorithm.FeedBar(SessionDay.AddMinutes(9 * 60 + 31 + bar), 100m + bar, 101m + bar, 99m + bar, 100m + bar, 1000m);
            }
            Assert.AreEqual(0, store.Saves, "no growing artifact may be rewritten per bar");

            algorithm.Complete();
            Assert.AreEqual(2, store.Saves);
            Assert.IsTrue(store.ContainsKey("wl-studio-chart/SPY.json"));
            Assert.IsTrue(store.ContainsKey("wl-studio-chart/IBM.json"));

            var afterFirst = store.Saves;
            algorithm.Complete();
            Assert.AreEqual(afterFirst, store.Saves, "finalization must be idempotent");
        }

        [Test]
        public void TimestampsAndMarketHoursBoundariesAreHonoured()
        {
            var algorithm = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = "true",
                [WLStrategyBase.StudioChartsSymbolsKey] = "SPY",
                [WLStrategyBase.StudioChartsStartKey] = "2013-10-07T09:30:00",
                [WLStrategyBase.StudioChartsEndKey] = "2013-10-07T16:00:00"
            });
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);

            // Extended-hours bar, the session opening bar, a mid-session bar, the closing bar,
            // and a post-close bar. timeLocal is the bar EndTime, as in Lean's own charts.
            algorithm.FeedBar(SessionDay.AddHours(4), 100m, 100m, 100m, 100m, 1m);
            algorithm.FeedBar(SessionDay.AddHours(9.5), 100m, 100m, 100m, 100m, 2m);
            algorithm.FeedBar(SessionDay.AddHours(10), 101m, 101m, 101m, 101m, 3m);
            algorithm.FeedBar(SessionDay.AddHours(15).AddMinutes(59), 102m, 102m, 102m, 102m, 4m);
            algorithm.FeedBar(SessionDay.AddHours(16), 103m, 103m, 103m, 103m, 5m);
            algorithm.Complete();

            var document = JObject.Parse(Text(store, "wl-studio-chart/SPY.json"));
            var bars = (JArray)document["bars"];
            Assert.AreEqual(3, bars.Count);
            CollectionAssert.AreEqual(
                new[]
                {
                    "2013-10-07T09:31:00",
                    "2013-10-07T10:01:00",
                    "2013-10-07T16:00:00"
                },
                bars.Select(row => TimeLocal(row)).ToArray());
            CollectionAssert.AreEqual(
                new[]
                {
                    "2013-10-07T13:31:00Z",
                    "2013-10-07T14:01:00Z",
                    "2013-10-07T20:00:00Z"
                },
                bars.Select(row => TimeUtc(row)).ToArray());
            Assert.AreEqual("America/New_York", document["range"].Value<string>("timeZone"));
        }

        [Test]
        public void MissingSymbolIsReportedWithoutFabricatingBars()
        {
            var algorithm = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = "true",
                [WLStrategyBase.StudioChartsSymbolsKey] = "SPY,QQQ"
            });
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FeedBar(SessionDay.AddHours(9.5), 100m, 100m, 100m, 100m, 1000m);
            algorithm.Complete();

            var spy = JObject.Parse(Text(store, "wl-studio-chart/SPY.json"));
            var qqq = JObject.Parse(Text(store, "wl-studio-chart/QQQ.json"));
            Assert.AreEqual("complete", spy.Value<string>("status"));
            Assert.AreEqual("missing", qqq.Value<string>("status"));
            Assert.IsEmpty((JArray)qqq["bars"]);
            Assert.IsEmpty((JArray)qqq["markers"]);
            Assert.AreEqual("missing", qqq["notices"][0].Value<string>("kind"));
            StringAssert.Contains("no bars delivered", qqq["notices"][0].Value<string>("reason"));
        }

        [Test]
        public void WarmupBarsAreExcludedFromArtifactAndIncludedInIndicatorWarmup()
        {
            var algorithm = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = "true",
                [WLStrategyBase.StudioChartsSymbolsKey] = "SPY",
                [WLStrategyBase.StudioChartsIndicatorsKey] = "SMA"
            });
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);

            // Three pre-session bars are warm-up: they must warm Lean's SMA but not be emitted.
            for (var bar = 0; bar < 3; bar++)
            {
                algorithm.FeedBar(SessionDay.AddDays(-1).AddMinutes(9 * 60 + 31 + bar), 50m, 50m, 50m, 50m, 10m);
            }
            for (var bar = 0; bar < 25; bar++)
            {
                algorithm.FeedBar(SessionDay.AddMinutes(9 * 60 + 31 + bar), 100m + bar, 100m + bar, 100m + bar, 100m + bar, 10m);
            }
            algorithm.Complete();

            var document = JObject.Parse(Text(store, "wl-studio-chart/SPY.json"));
            var bars = (JArray)document["bars"];
            Assert.AreEqual(25, bars.Count);
            Assert.IsFalse(bars.Any(row => TimeLocal(row).StartsWith("2013-10-04", StringComparison.Ordinal)));
            var sma = (JArray)document["indicators"][0]["series"][0]["values"];
            // 3 warm-up bars + 25 in-range bars with SMA(20) => 9 ready values, all in range.
            Assert.AreEqual(9, sma.Count);
            Assert.IsTrue(sma.All(row => TimeLocal(row).StartsWith("2013-10-07", StringComparison.Ordinal)));
        }

        [Test]
        public void BudgetEnforcementRecordsTruncatedMarker()
        {
            var algorithm = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = "true",
                [WLStrategyBase.StudioChartsSymbolsKey] = "SPY",
                [WLStrategyBase.StudioChartsMaxPointsKey] = "5"
            });
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            for (var bar = 0; bar < 25; bar++)
            {
                algorithm.FeedBar(SessionDay.AddMinutes(9 * 60 + 31 + bar), 100m, 100m, 100m, 100m, 10m);
            }
            algorithm.Complete();

            var document = JObject.Parse(Text(store, "wl-studio-chart/SPY.json"));
            Assert.AreEqual("truncated", document.Value<string>("status"));
            Assert.AreEqual(5, document["budget"].Value<int>("maxPoints"));
            Assert.IsTrue(document["budget"].Value<bool>("truncated"));
            Assert.AreEqual(5, ((JArray)document["bars"]).Count);
            var notice = document["notices"].Single(row => row.Value<string>("kind") == "truncated");
            Assert.AreEqual("over-budget", notice.Value<string>("reason"));
            Assert.Greater(notice.Value<int>("droppedBars"), 0);
        }

        [Test]
        public void OneIndicatorSeriesUsesLeanNativeWarmupAndValues()
        {
            var algorithm = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = "true",
                [WLStrategyBase.StudioChartsSymbolsKey] = "SPY",
                [WLStrategyBase.StudioChartsIndicatorsKey] = " SMA "
            });
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            var closes = new List<decimal>();
            for (var bar = 0; bar < 25; bar++)
            {
                var close = 100m + bar;
                closes.Add(close);
                algorithm.FeedBar(SessionDay.AddMinutes(9 * 60 + 31 + bar), close, close, close, close, 10m);
            }
            algorithm.Complete();

            var document = JObject.Parse(Text(store, "wl-studio-chart/SPY.json"));
            Assert.AreEqual(1, document["indicators"].Count());
            Assert.AreEqual("SMA", document["indicators"][0].Value<string>("name"));
            Assert.AreEqual("SMA(20)", document["indicators"][0].Value<string>("parameters"));
            var values = (JArray)document["indicators"][0]["series"][0]["values"];
            Assert.AreEqual(6, values.Count);
            var expected = closes.Take(20).Average();
            Assert.AreEqual((double)expected, values[0].Value<double>("value"), 1e-10);
            var bars = (JArray)document["bars"];
            Assert.AreEqual(TimeLocal(values[0]), TimeLocal(bars[19]));
        }

        [Test]
        public void MarkersComeFromActualFillsAndSurviveTruncation()
        {
            var document = RunRegression(
                new Dictionary<string, string> { [WLStrategyBase.StudioChartsMaxPointsKey] = "10" },
                out var orderEventsPath);
            var markers = (JArray)document["markers"];
            var fills = JArray.Parse(File.ReadAllText(orderEventsPath))
                .Where(row => row.Value<string>("status") == "filled")
                .ToList();

            Assert.AreEqual(2, fills.Count, "the regression must have two real fills");
            Assert.AreEqual(fills.Count, markers.Count, "markers are real fills, never recomputed signals");
            Assert.AreEqual("truncated", document.Value<string>("status"));
            Assert.AreEqual(8, ((JArray)document["bars"]).Count, "budget truncates bars but not markers");
            for (var index = 0; index < fills.Count; index++)
            {
                Assert.AreEqual(fills[index].Value<decimal>("fillPrice"), markers[index].Value<decimal>("fillPrice"));
                Assert.AreEqual(fills[index].Value<decimal>("fillQuantity"), markers[index].Value<decimal>("quantity"));
                var expectedUtc = DateTimeOffset.FromUnixTimeSeconds(fills[index].Value<long>("time")).UtcDateTime;
                var actualUtc = DateTime.Parse(
                    TimeUtc(markers[index]),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                Assert.AreEqual(expectedUtc, actualUtc);
                Assert.IsNotEmpty(markers[index].Value<string>("tag"));
            }
        }

        [Test]
        public void LocalRegressionHasKnownBarsFillsAndOneIndicatorSeries()
        {
            var document = RunRegression(
                new Dictionary<string, string>
                {
                    [WLStrategyBase.StudioChartsMaxPointsKey] = "10000",
                    [WLStrategyBase.StudioChartsIndicatorsKey] = "SMA"
                },
                out var orderEventsPath);

            Assert.AreEqual("complete", document.Value<string>("status"));
            Assert.AreEqual("SPY", document.Value<string>("symbol"));
            Assert.AreEqual("Minute", document.Value<string>("resolution"));
            var bars = (JArray)document["bars"];
            Assert.AreEqual(390, bars.Count, "one regular US equity session");
            Assert.AreEqual("2013-10-07T09:31:00", TimeLocal(bars[0]));
            Assert.AreEqual("2013-10-07T13:31:00Z", TimeUtc(bars[0]));
            Assert.AreEqual("2013-10-07T16:00:00", TimeLocal(bars[bars.Count - 1]));
            Assert.AreEqual("2013-10-07T20:00:00Z", TimeUtc(bars[bars.Count - 1]));
            Assert.AreEqual(144.764431638m, bars[0].Value<decimal>("open"));
            Assert.AreEqual(144.773077904m, bars[0].Value<decimal>("close"));
            Assert.AreEqual(144.755785372m, bars[bars.Count - 1].Value<decimal>("close"));

            var markers = (JArray)document["markers"];
            var fills = JArray.Parse(File.ReadAllText(orderEventsPath))
                .Where(row => row.Value<string>("status") == "filled")
                .ToList();
            Assert.AreEqual(2, markers.Count);
            Assert.AreEqual(2, fills.Count);
            Assert.AreEqual("Buy", markers[0].Value<string>("side"));
            Assert.AreEqual("Sell", markers[1].Value<string>("side"));
            Assert.AreEqual("studio-chart-entry", markers[0].Value<string>("tag"));
            Assert.AreEqual("studio-chart-exit", markers[1].Value<string>("tag"));

            Assert.AreEqual(1, document["indicators"].Count());
            Assert.AreEqual("SMA(20)", document["indicators"][0].Value<string>("parameters"));
            var values = (JArray)document["indicators"][0]["series"][0]["values"];
            // The algorithm's warm-up bars feed the native SMA without being emitted;
            // readiness at update 20 therefore aligns with the 16th emitted bar.
            Assert.AreEqual(375, values.Count);
            Assert.AreEqual(TimeLocal(bars[15]), TimeLocal(values[0]));
            var expected = bars.Take(20).Average(row => row.Value<decimal>("close"));
            Assert.AreEqual((double)expected, values[4].Value<double>("value"), 1e-8);
        }

        private static JObject RunRegression(
            Dictionary<string, string> overrides,
            out string orderEventsPath)
        {
            Config.Reset();
            orderEventsPath = Path.Combine(TestContext.CurrentContext.TestDirectory, RegressionName + "-order-events.json");
            if (File.Exists(orderEventsPath))
            {
                File.Delete(orderEventsPath);
            }

            // LocalObjectStore.DefaultObjectStore is cached the first time any test in this
            // process touches it, so use the engine's default per-run storage directory.
            var storageRoot = Path.Combine(TestContext.CurrentContext.TestDirectory, "storage");
            var artifactPath = Path.Combine(storageRoot, "wl-studio-chart", "SPY.json");
            if (File.Exists(artifactPath))
            {
                File.Delete(artifactPath);
            }

            var parameters = new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = "true",
                [WLStrategyBase.StudioChartsSymbolsKey] = "SPY",
                [WLStrategyBase.StudioChartsStartKey] = "2013-10-07",
                [WLStrategyBase.StudioChartsEndKey] = "2013-10-07"
            };
            foreach (var pair in overrides)
            {
                parameters[pair.Key] = pair.Value;
            }

            var results = AlgorithmRunner.RunLocalBacktest(
                RegressionName,
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed,
                returnLogs: true,
                customConfigurations: new Dictionary<string, string>
                {
                    ["parameters"] = JsonConvert.SerializeObject(parameters)
                });
            Assert.AreEqual(AlgorithmStatus.Completed, results.AlgorithmManager.State, Log(results));

            Assert.IsTrue(File.Exists(artifactPath), "the object-store artifact must be persisted at run end: " + Log(results));
            return JObject.Parse(File.ReadAllText(artifactPath));
        }

        private static string Log(AlgorithmRunnerResults results) => string.Join(Environment.NewLine, results.Logs);

        private static string Text(CountingObjectStore store, string key) =>
            System.Text.Encoding.UTF8.GetString(store.ReadBytes(key));

        // Newtonsoft materializes ISO date strings as DateTime tokens; format them back
        // explicitly so the assertions compare the wire timestamps, not the local culture.
        private static string TimeLocal(JToken token) => token["timeLocal"].Value<DateTime>()
            .ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

        private static string TimeUtc(JToken token) => token["timeUtc"].Value<DateTime>().ToUniversalTime()
            .ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);

        private static ChartProbe NewProbe(Dictionary<string, string> parameters)
        {
            var algorithm = new ChartProbe();
            algorithm.Initialize();
            algorithm.SetParameters(parameters);
            return algorithm;
        }

        private sealed class ChartProbe : WLStrategyBase
        {
            public void Complete() => OnEndOfAlgorithm();

            public void FeedBar(DateTime localTime, decimal open, decimal high, decimal low, decimal close, decimal volume)
            {
                var symbol = QuantConnect.Symbol.Create("SPY", SecurityType.Equity, Market.USA);
                var bar = new TradeBar(localTime, symbol, open, high, low, close, volume, TimeSpan.FromMinutes(1));
                var utcTime = localTime.ConvertToUtc(TimeZones.NewYork);
                var slice = new Slice(localTime, new BaseData[] { bar }, utcTime);
                SetDateTime(utcTime);
                SetCurrentSlice(slice);
                OnData(slice);
            }

            public override void Initialize()
            {
                SetStartDate(2013, 10, 7);
                SetEndDate(2013, 10, 7);
                SetCash(100000m);
                // Hand-built probes have no engine-provided transaction handler.
                Transactions.SetOrderProcessor(new FakeOrderProcessor());
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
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
                add { }
                remove { }
            }

            public void Initialize(int userId, int projectId, string userToken, Controls controls, AlgorithmMode algorithmMode)
            {
            }

            public bool ContainsKey(string path) => _items.ContainsKey(path);

            public byte[] ReadBytes(string path) => _items[path];

            public bool SaveBytes(string path, byte[] contents)
            {
                Saves++;
                _items[path] = contents;
                return true;
            }

            public bool Delete(string path) => _items.Remove(path);

            public string GetFilePath(string path) => path;

            public void Clear() => _items.Clear();

            public IEnumerator<KeyValuePair<string, byte[]>> GetEnumerator() => _items.GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            public void Dispose()
            {
            }
        }
    }
}
