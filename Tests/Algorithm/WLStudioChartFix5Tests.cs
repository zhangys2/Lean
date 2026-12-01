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
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using QuantConnect.Algorithm.WLStyle;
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
    /// P5-F fix-round-5 pins for the simplified price-first trim rule. RED on ed066e304.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class WLStudioChartFix5Tests
    {
        private static readonly DateTime Day = new(2013, 10, 7);

        [Test]
        public void Item1_SixBarsFiveFillsAtCapFourKeepsFourBars()
        {
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsMaxPointsKey] = "4";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 6; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            for (var fill = 0; fill < 5; fill++)
            {
                algorithm.SeedFill(
                    Day.AddMinutes(9 * 60 + 32 + fill), 1m, 100.5m + fill, "fill-" + fill);
            }
            algorithm.Complete();

            var document = Json(store);
            Assert.AreEqual("truncated", document.Value<string>("status"));
            Assert.AreEqual(4, ((JArray)document["bars"]).Count);
            Assert.AreEqual(0, ((JArray)document["markers"]).Count);
        }

        [Test]
        public void Item2_LongestPrefixKeepsNWhenNPlusOneDoesNotFit()
        {
            // 60 bars under a byte cap where half-cut lands on 15 but a longer prefix fits.
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsMaxBytesKey] = "4500";
            parameters[WLStrategyBase.StudioChartsMaxBarsKey] = "100";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 60; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100.123456789m + index);
            }
            algorithm.Complete();

            var document = Json(store);
            Assert.AreNotEqual("rejected", document.Value<string>("status"));
            var bars = (JArray)document["bars"];
            // Half-cut from 60 yields 30→15→…; the longest fitting prefix is strictly above 15.
            Assert.Greater(bars.Count, 15, "binary-search longest prefix, not half-cut");
            Assert.Less(bars.Count, 60);
            var raw = Encoding.UTF8.GetString(store.ReadBytes(store.Keys.Single()));
            Assert.LessOrEqual(Encoding.UTF8.GetByteCount(raw), 4500);
        }

        [Test]
        public void Item3_FinalBytesKeptEqualsWrittenSize()
        {
            // Tight cap: price-only fits a short prefix; restoring overlays must not reject it.
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsIndicatorsKey] = "SMA,EMA,BB";
            parameters[WLStrategyBase.StudioChartsMaxBytesKey] = "2400";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 40; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100.123456789m + index);
            }
            for (var fill = 0; fill < 8; fill++)
            {
                algorithm.SeedFill(Day.AddMinutes(9 * 60 + 35 + fill), 1m, 101m + fill, "m-" + fill);
            }
            algorithm.Complete();

            var raw = Encoding.UTF8.GetString(store.ReadBytes(store.Keys.Single()));
            var document = JObject.Parse(raw);
            Assert.AreNotEqual("rejected", document.Value<string>("status"),
                document["rejection"]?.ToString() ?? raw[..Math.Min(180, raw.Length)]);
            // Packed-prefix fallback must keep overlay drop records (not a pre-admission snapshot).
            Assert.AreEqual("truncated", document.Value<string>("status"));
            // ed066e304 half-cut / restore path keeps 3 bars here; longest prefix keeps more
            // and never rejects the price series that already fit.
            Assert.Greater(((JArray)document["bars"]).Count, 3);
            Assert.AreEqual(0, ((JArray)document["markers"]).Count);
            Assert.AreEqual(0, ((JArray)document["indicators"]).Count);
            var truncations = (JArray)document["truncations"];
            var markersRow = truncations.Single(row => row.Value<string>("budget") == "markers");
            Assert.Greater(markersRow.Value<int>("dropped"), 0);
            var indicatorsRow = truncations.Single(row => row.Value<string>("budget") == "indicators");
            Assert.Greater(indicatorsRow.Value<int>("dropped"), 0);
            var written = Encoding.UTF8.GetByteCount(raw);
            Assert.LessOrEqual(written, 2400);
            Assert.AreEqual(written, document["budget"].Value<int>("usedBytes"));
            var bytesRow = truncations.Single(row => row.Value<string>("budget") == "bytes");
            Assert.LessOrEqual(bytesRow.Value<int>("kept"), 2400);
            Assert.AreEqual(written, bytesRow.Value<int>("kept"));
        }

        [Test]
        public void Item4_IndicatorTimesMatchKeptBars()
        {
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsIndicatorsKey] = "SMA";
            // Half-cut on ed066e304 leaves slack and keeps SMA samples for dropped candles.
            // The longest-prefix rule either aligns samples to kept bars or drops the series.
            parameters[WLStrategyBase.StudioChartsMaxBytesKey] = "4500";
            parameters[WLStrategyBase.StudioChartsMaxBarsKey] = "100";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 60; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            algorithm.Complete();

            var document = Json(store);
            Assert.AreNotEqual("rejected", document.Value<string>("status"));
            var barTimes = new HashSet<string>(((JArray)document["bars"])
                .Select(bar => bar.Value<string>("timeUtc")));
            Assert.GreaterOrEqual(barTimes.Count, 1);
            Assert.Less(barTimes.Count, 60, "byte trim must drop some newest candles");
            var indCount = 0;
            foreach (var family in (JArray)document["indicators"])
            {
                foreach (var series in (JArray)family["series"])
                {
                    foreach (var value in (JArray)series["values"])
                    {
                        indCount++;
                        Assert.IsTrue(barTimes.Contains(value.Value<string>("timeUtc")),
                            "indicator sample without a kept candle: " + value);
                    }
                }
            }
            if (indCount == 0)
            {
                Assert.Pass("whole indicator series dropped after price prefix; no orphans");
            }
        }

        private static Dictionary<string, string> Enabled(string symbols)
        {
            return new Dictionary<string, string>
            {
                [WLStrategyBase.StudioChartsEnabledKey] = "true",
                [WLStrategyBase.StudioChartsSymbolsKey] = symbols
            };
        }

        private static ChartProbe NewProbe(Dictionary<string, string> parameters)
        {
            var algorithm = new ChartProbe();
            algorithm.Initialize();
            algorithm.SetParameters(new Dictionary<string, string>(parameters));
            return algorithm;
        }

        private static JObject Json(CountingObjectStore store) =>
            JObject.Parse(Encoding.UTF8.GetString(store.ReadBytes(
                store.Keys.Single(key => !key.EndsWith("budget-exhausted.json", StringComparison.Ordinal)))));

        private sealed class ChartProbe : WLStrategyBase
        {
            private FakeOrderProcessor _processor;

            public void FinishSetup() => InitializeWLStudioCharts();
            public void Complete() => OnEndOfAlgorithm();

            public void Feed(DateTime local, decimal price) =>
                Feed(local, price, price + 1m, price - 1m, price, 10m);

            public void Feed(
                DateTime local, decimal open, decimal high, decimal low, decimal close, decimal volume)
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

        private class CountingObjectStore : IObjectStore
        {
            private readonly Dictionary<string, byte[]> _items = new(StringComparer.Ordinal);
            public int Saves { get; protected set; }
            public long MaxSize => long.MaxValue;
            public int MaxFiles => int.MaxValue;
            public ICollection<string> Keys => _items.Keys;
            public event EventHandler<ObjectStoreErrorRaisedEventArgs> ErrorRaised { add { } remove { } }
            public void Initialize(int userId, int projectId, string userToken, Controls controls, AlgorithmMode algorithmMode) { }
            public bool ContainsKey(string path) => _items.ContainsKey(path);
            public byte[] ReadBytes(string path) => _items[path];
            public virtual bool SaveBytes(string path, byte[] contents)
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
            public void Dispose() { }
        }
    }
}
