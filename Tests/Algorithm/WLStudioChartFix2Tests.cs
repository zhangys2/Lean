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
using QuantConnect.Algorithm.CSharp.WLStyle;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Packets;
using QuantConnect.Securities;
using QuantConnect.Tests.Common.Securities;
using QuantConnect.Tests.Engine.DataFeeds;

namespace QuantConnect.Tests.Algorithm
{
    /// <summary>
    /// P5-F fix-round-2 behavioural pins (N1–N6). Each test is expected RED on 21ed00ff0.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class WLStudioChartFix2Tests
    {
        private static readonly DateTime Day = new(2013, 10, 7);

        [Test]
        public void N1_RunByteBudgetChargesRejectionsAndWritesOneExhaustedMarker()
        {
            var parameters = Enabled("SPY,IBM,AAPL,MSFT");
            parameters[WLStrategyBase.StudioChartsMaxRunBytesKey] = "400";
            parameters[WLStrategyBase.StudioChartsMaxBytesKey] = "400";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 8; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            algorithm.Complete();

            var total = store.Keys.Sum(key => store.ReadBytes(key).LongLength);
            Assert.LessOrEqual(total, 400 + 256,
                "total UTF-8 bytes must stay within max-run-bytes plus the pre-reserved marker");
            Assert.IsTrue(store.ContainsKey("wl-studio-chart/budget-exhausted.json"),
                "once the run budget is exhausted a single budget-exhausted marker is written");
            Assert.AreEqual(1, store.Keys.Count(key => key.EndsWith("budget-exhausted.json", StringComparison.Ordinal)));
            foreach (var key in store.Keys.Where(key => !key.EndsWith("budget-exhausted.json", StringComparison.Ordinal)))
            {
                var document = Json(store, key);
                Assert.AreEqual("rejected", document.Value<string>("status"));
                Assert.IsNotNull(document.Value<string>("symbolId"), "rejections keep the resolved SID");
            }
        }

        [Test]
        public void N2_ZeroIndicatorBudgetKeepsPriceSeriesIntact()
        {
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsIndicatorsKey] = "SMA";
            parameters[WLStrategyBase.StudioChartsMaxIndicatorsKey] = "0";
            parameters[WLStrategyBase.StudioChartsMaxPointsKey] = "10";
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
            var bars = (JArray)document["bars"];
            Assert.AreEqual(10, bars.Count, "price buckets consume the point budget first");
            Assert.AreEqual(10m, bars.Sum(bar => bar.Value<int>("sourceBars")));
            Assert.IsEmpty((JArray)document["indicators"]);
            var truncation = ((JArray)document["truncations"])
                .Single(row => row.Value<string>("budget") == "indicators");
            Assert.AreEqual(0, truncation.Value<int>("limit"));
            Assert.AreEqual(0, truncation.Value<int>("kept"));
            Assert.Greater(truncation.Value<int>("dropped"), 0);
        }

        [Test]
        public void N3_MarkersAttachToExistingOrNearestBuckets()
        {
            // Fill before the first bar → nearest published bucket, original timestamp kept.
            var before = RunMarkerCase(
                fillLocal: Day.AddHours(9).AddMinutes(30),
                barLocals: new[] { Day.AddHours(9).AddMinutes(31), Day.AddHours(9).AddMinutes(32) },
                maxBars: 10);
            Assert.AreEqual("nearest", before.Marker.Value<string>("attachment"));
            Assert.AreEqual("2013-10-07T09:30:00-04:00", before.Marker.Value<string>("timeLocal"));
            Assert.AreEqual(before.Bars[0].Value<string>("timeLocal"),
                before.Marker.Value<string>("bucketLocal"));

            // Gap fill between bars → nearest.
            var gap = RunMarkerCase(
                fillLocal: Day.AddHours(10),
                barLocals: new[] { Day.AddHours(9).AddMinutes(31), Day.AddHours(11) },
                maxBars: 10);
            Assert.AreEqual("nearest", gap.Marker.Value<string>("attachment"));
            Assert.IsTrue(((JArray)gap.Document["bars"]).Any(bar =>
                bar.Value<string>("timeLocal") == gap.Marker.Value<string>("bucketLocal")));

            // Bars on three separate days with max-bars=1 drop later day buckets; a fill on a
            // dropped day attaches to the nearest surviving published bucket.
            var dropped = RunMarkerCase(
                fillLocal: Day.AddDays(2).AddHours(12),
                barLocals: new[]
                {
                    Day.AddHours(9).AddMinutes(31),
                    Day.AddDays(1).AddHours(9).AddMinutes(31),
                    Day.AddDays(2).AddHours(9).AddMinutes(31)
                },
                maxBars: 1,
                start: "2013-10-07",
                end: "2013-10-09",
                runEnd: Day.AddDays(2));
            Assert.AreEqual(1, ((JArray)dropped.Document["bars"]).Count);
            Assert.AreEqual("nearest", dropped.Marker.Value<string>("attachment"));
            Assert.AreEqual(((JArray)dropped.Document["bars"])[0].Value<string>("timeLocal"),
                dropped.Marker.Value<string>("bucketLocal"));

            // Markers with no price history → bucket null + reason, never year-1.
            var parameters = Enabled("SPY");
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            algorithm.SeedFill(Day.AddHours(10), 1m, 100m, "orphan-fill");
            // No Feed calls → no price series.
            algorithm.Complete();
            var orphan = Json(store);
            Assert.IsEmpty((JArray)orphan["bars"]);
            var marker = ((JArray)orphan["markers"]).Single();
            Assert.AreEqual(JTokenType.Null, marker["bucketLocal"].Type);
            Assert.AreEqual("no-price-data", marker.Value<string>("attachmentReason"));
            Assert.IsFalse((marker.Value<string>("bucketLocal") ?? string.Empty)
                .StartsWith("0001-", StringComparison.Ordinal));
        }

        [Test]
        public void N4_SidAliasesDedupAndMalformedRejectedAtInitialize()
        {
            var parameters = Enabled("SPY,SPY R735QTJ8XC9X");
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            algorithm.Feed(Day.AddHours(9.5), 100m);
            algorithm.Complete();
            Assert.AreEqual(1, store.Keys.Count, "canonical SID aliases emit one artifact");
            StringAssert.EndsWith("R735QTJ8XC9X.json", store.Keys.Single());

            var rejected = Enabled("SPY");
            rejected[WLStrategyBase.StudioChartsMaxBytesKey] = "600";
            var rejectProbe = NewProbe(rejected);
            var rejectStore = new CountingObjectStore();
            rejectProbe.SetObjectStore(rejectStore);
            rejectProbe.FinishSetup();
            for (var index = 0; index < 10; index++)
            {
                rejectProbe.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            rejectProbe.Complete();
            var document = Json(rejectStore);
            Assert.AreEqual("rejected", document.Value<string>("status"));
            Assert.AreEqual("SPY R735QTJ8XC9X", document.Value<string>("symbolId"));
            StringAssert.EndsWith("R735QTJ8XC9X.json", rejectStore.Keys.Single());

            Assert.That(
                () => NewProbe(Enabled("A/B")).FinishSetup(),
                Throws.Exception.With.Message.Contains("A/B"));
            Assert.That(
                () => NewProbe(Enabled("A_B")).FinishSetup(),
                Throws.Exception.With.Message.Contains("A_B"));
        }

        [Test]
        public void N5_ChartOffIgnoresUnrelatedWlChartsTextAndNullIsLocal()
        {
            Config.Set("parameters", "{\"note\":\"mention wl-charts in unrelated text\"}");
            try
            {
                var algorithm = NewProbe(new Dictionary<string, string>
                {
                    ["note"] = "wl-charts should not enable capture"
                });
                var store = new CountingObjectStore();
                algorithm.SetObjectStore(store);
                Assert.DoesNotThrow(() => algorithm.FinishSetup());
                algorithm.Feed(Day.AddHours(9.5), 100m);
                algorithm.Complete();
                Assert.AreEqual(0, store.Saves);
                Assert.IsFalse(algorithm.CaptureEnabled);
            }
            finally
            {
                Config.Reset();
            }

            var nullSwitch = NewProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = null,
                [WLStrategyBase.StudioChartsSymbolsKey] = "SPY"
            });
            Assert.That(() => nullSwitch.FinishSetup(), Throws.ArgumentException);
        }

        [Test]
        public void N6_SerializationIsEndOnlyIdempotentAndKeyedBySid()
        {
            var algorithm = NewProbe(Enabled("SPY,IBM"));
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var bar = 0; bar < 5; bar++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + bar), 100m + bar);
                Assert.AreEqual(0, store.Saves, "no growing artifact may be rewritten per bar");
            }
            algorithm.Complete();
            Assert.AreEqual(2, store.Saves);
            Assert.IsTrue(store.Keys.Any(key => key.EndsWith("R735QTJ8XC9X.json", StringComparison.Ordinal)));
            var ibmKey = store.Keys.Single(key => key.Contains("IBM", StringComparison.Ordinal));
            var ibm = Json(store, ibmKey);
            Assert.AreEqual("missing", ibm.Value<string>("status"));
            // Fix-round-2: every outcome including missing keeps the resolved SID.
            StringAssert.StartsWith("IBM ", ibm.Value<string>("symbolId"));
            var afterFirst = store.Saves;
            algorithm.Complete();
            Assert.AreEqual(afterFirst, store.Saves, "finalization must be idempotent");
        }

        [Test]
        public void N6_LocalRegressionKeepsRealFillsIndicatorsAndBucketAttachments()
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
            Assert.AreEqual("SPY R735QTJ8XC9X", document.Value<string>("symbolId"));
            Assert.AreEqual("Minute", document.Value<string>("resolution"));
            var bars = (JArray)document["bars"];
            Assert.AreEqual(390, bars.Count, "one regular US equity session");
            StringAssert.StartsWith("2013-10-07T09:31:00", bars[0].Value<string>("timeLocal"));
            Assert.AreEqual("2013-10-07T13:31:00Z", bars[0].Value<string>("timeUtc"));

            var markers = (JArray)document["markers"];
            var fills = JArray.Parse(File.ReadAllText(orderEventsPath))
                .Where(row => row.Value<string>("status") == "filled")
                .ToList();
            Assert.AreEqual(2, fills.Count, "the regression must have two real fills");
            Assert.AreEqual(fills.Count, markers.Count, "markers are real fills, never recomputed signals");
            Assert.AreEqual("Buy", markers[0].Value<string>("side"));
            Assert.AreEqual("Sell", markers[1].Value<string>("side"));
            Assert.AreEqual("studio-chart-entry", markers[0].Value<string>("tag"));
            Assert.AreEqual("studio-chart-exit", markers[1].Value<string>("tag"));
            foreach (var marker in markers)
            {
                var bucket = marker.Value<string>("bucketLocal");
                Assert.IsNotNull(bucket);
                Assert.IsTrue(bars.Any(bar => bar.Value<string>("timeLocal") == bucket),
                    "marker bucket must exist in the emitted price series");
                Assert.That(marker.Value<string>("attachment"), Is.EqualTo("exact").Or.EqualTo("nearest"));
            }

            Assert.AreEqual(1, document["indicators"].Count());
            Assert.AreEqual("SMA(20)", document["indicators"][0].Value<string>("parameters"));
            var values = (JArray)document["indicators"][0]["series"][0]["values"];
            Assert.Greater(values.Count, 0);
        }

        [Test]
        public void N6_MarkersSurvivePointBudgetAgainstRealFills()
        {
            var document = RunRegression(
                new Dictionary<string, string> { [WLStrategyBase.StudioChartsMaxPointsKey] = "10" },
                out var orderEventsPath);
            var markers = (JArray)document["markers"];
            var fills = JArray.Parse(File.ReadAllText(orderEventsPath))
                .Where(row => row.Value<string>("status") == "filled")
                .ToList();
            Assert.AreEqual(2, fills.Count);
            var bars = (JArray)document["bars"];
            Assert.GreaterOrEqual(bars.Count, 1);
            Assert.LessOrEqual(bars.Count + markers.Count, 10, "price rows take points first");
            Assert.LessOrEqual(markers.Count, Math.Min(fills.Count, 10 - bars.Count));
            foreach (var marker in markers)
            {
                Assert.That(marker.Value<string>("attachment"), Is.EqualTo("exact").Or.EqualTo("nearest"));
            }
        }

        private static (JObject Document, JToken Marker, JArray Bars) RunMarkerCase(
            DateTime fillLocal,
            DateTime[] barLocals,
            int maxBars,
            string start = null,
            string end = null,
            DateTime? runEnd = null)
        {
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsMaxBarsKey] = maxBars.ToString(CultureInfo.InvariantCulture);
            if (start != null) parameters[WLStrategyBase.StudioChartsStartKey] = start;
            if (end != null) parameters[WLStrategyBase.StudioChartsEndKey] = end;
            var algorithm = NewProbe(parameters);
            if (runEnd.HasValue)
            {
                algorithm.SetStartDate(Day);
                algorithm.SetEndDate(runEnd.Value);
            }
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            foreach (var local in barLocals)
            {
                algorithm.Feed(local, 100m);
            }
            algorithm.SeedFill(fillLocal, 1m, 101m, "marker-case");
            algorithm.Complete();
            var document = Json(store);
            var bars = (JArray)document["bars"];
            var marker = ((JArray)document["markers"]).Single();
            return (document, marker, bars);
        }

        private static JObject RunRegression(
            Dictionary<string, string> overrides,
            out string orderEventsPath)
        {
            Config.Reset();
            orderEventsPath = Path.Combine(
                TestContext.CurrentContext.TestDirectory,
                nameof(WLStudioChartRegressionAlgorithm) + "-order-events.json");
            if (File.Exists(orderEventsPath))
            {
                File.Delete(orderEventsPath);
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

            AlgorithmRunner.RunLocalBacktest(
                nameof(WLStudioChartRegressionAlgorithm),
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed,
                customConfigurations: new Dictionary<string, string>
                {
                    ["parameters"] = JsonConvert.SerializeObject(parameters)
                });

            var store = AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm.ObjectStore;
            var key = store.Keys.Single(item =>
                item.StartsWith("wl-studio-chart/", StringComparison.Ordinal)
                && item.EndsWith("R735QTJ8XC9X.json", StringComparison.Ordinal));
            using var reader = new JsonTextReader(
                new StringReader(Encoding.UTF8.GetString(store.ReadBytes(key))))
            {
                DateParseHandling = DateParseHandling.None
            };
            return JObject.Load(reader);
        }

        private static Dictionary<string, string> Enabled(string symbols) => new()
        {
            [WLStrategyBase.StudioChartsEnabledKey] = "true",
            [WLStrategyBase.StudioChartsSymbolsKey] = symbols
        };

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
            store,
            store.Keys.Single(key =>
                key.StartsWith("wl-studio-chart/", StringComparison.Ordinal)
                && !key.EndsWith("budget-exhausted.json", StringComparison.Ordinal)));

        private sealed class ChartProbe : WLStrategyBase
        {
            private FakeOrderProcessor _processor;

            public bool CaptureEnabled =>
                typeof(WLStrategyBase)
                    .GetField("_studioChartOptions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                    ?.GetValue(this) != null;

            public void FinishSetup() => InitializeWLStudioCharts();

            public void Complete() => OnEndOfAlgorithm();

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

            public void SeedFill(DateTime local, decimal quantity, decimal price, string tag)
            {
                var symbol = QuantConnect.Symbol.Create("SPY", SecurityType.Equity, Market.USA);
                var utc = local.ConvertToUtc(TimeZones.NewYork);
                var orderId = Transactions.GetIncrementOrderId();
                var submit = new SubmitOrderRequest(
                    OrderType.Market, SecurityType.Equity, symbol, quantity, 0m, 0m, utc, tag);
                submit.SetOrderId(orderId);
                var ticket = new OrderTicket(Transactions, submit);
                _processor.AddTicket(ticket);
                var order = QuantConnect.Orders.Order.CreateOrder(submit);
                order.Status = OrderStatus.Filled;
                _processor.AddOrder(order);
                ticket.SetOrder(order);
                var fill = new OrderEvent(
                    orderId, symbol, utc, OrderStatus.Filled,
                    quantity > 0m ? OrderDirection.Buy : OrderDirection.Sell,
                    price, quantity, OrderFee.Zero, tag)
                {
                    FillPriceCurrency = "USD"
                };
                ticket.AddOrderEvent(fill);
            }

            public override void Initialize()
            {
                SetStartDate(2013, 10, 7);
                SetEndDate(2013, 10, 7);
                SetCash(100000m);
                _processor = new FakeOrderProcessor { TransactionManager = Transactions };
                Transactions.SetOrderProcessor(_processor);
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
