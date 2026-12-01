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
    /// F-FOLLOWUP1 pins for PR #26 follow-up. Each test is RED on master bec9b2b78.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class WLStudioChartFollowup1Tests
    {
        private static readonly DateTime Day = new(2013, 10, 7);

        [Test]
        public void ItemA_RemeasureAfterClearingMarkersKeepsIndicators()
        {
            // Short decimals so the full 25-bar price + SMA fit with slack; fat marker tags push
            // past the cap. Remeasure after clearing markers must keep SMA (master clears every
            // series without remeasuring, then may re-cut bars).
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsIndicatorsKey] = "SMA";
            // Cap must admit full price + SMA, but not that document plus fat marker tags.
            parameters[WLStrategyBase.StudioChartsMaxBytesKey] = "6500";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            // SMA(20) needs >=20 bars before any values exist; keep the series under max-bars.
            for (var index = 0; index < 25; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            for (var fill = 0; fill < 15; fill++)
            {
                algorithm.SeedFill(
                    Day.AddMinutes(9 * 60 + 31 + fill), 1m, 100m + fill,
                    new string('x', 80) + fill);
            }
            algorithm.Complete();

            var raw = Encoding.UTF8.GetString(store.ReadBytes(store.Keys.Single()));
            var document = JObject.Parse(raw);
            Assert.AreEqual("truncated", document.Value<string>("status"),
                document["rejection"]?.ToString() ?? raw[..Math.Min(160, raw.Length)]);
            Assert.LessOrEqual(Encoding.UTF8.GetByteCount(raw), 6500);
            Assert.AreEqual(0, ((JArray)document["markers"]).Count, "markers must be shed first");
            Assert.Greater(((JArray)document["indicators"]).Count, 0,
                "remeasure after clearing markers must keep indicators that still fit");
            Assert.AreEqual(25, ((JArray)document["bars"]).Count,
                "price bar count must stay at the first successful prefix (no re-cut)");
            Assert.AreEqual(25, document["budget"]?.Value<int>("barCount"),
                "budget.barCount must match the kept price prefix");
            var markersRow = ((JArray)document["truncations"])
                .Single(row => row.Value<string>("budget") == "markers");
            Assert.Greater(markersRow.Value<int>("dropped"), 0);
            Assert.IsFalse(((JArray)document["truncations"])
                .Any(row => row.Value<string>("budget") == "bars"),
                "must not re-cut the first successful price prefix");
        }

        [Test]
        public void ItemB_FailedSaveChargesOnlyUnavailableDocument()
        {
            // Two symbols: first save throws; second must still fit under a tight run-byte budget
            // that cannot hold the unsaved first artifact plus the second chart.
            var parameters = Enabled("SPY,QQQ");
            parameters[WLStrategyBase.StudioChartsMaxRunBytesKey] = "2500";
            parameters[WLStrategyBase.StudioChartsMaxBytesKey] = "2000";
            var algorithm = NewProbe(parameters);
            algorithm.SetStartDate(Day);
            algorithm.SetEndDate(Day);
            var store = new FirstThrowThenCountStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            // Enough bars that a complete artifact is well above 256 bytes.
            for (var index = 0; index < 8; index++)
            {
                algorithm.Feed("SPY", Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
                algorithm.Feed("QQQ", Day.AddMinutes(9 * 60 + 31 + index), 50m + index);
            }
            Assert.DoesNotThrow(() => algorithm.Complete());

            Assert.GreaterOrEqual(store.Saves, 2);
            var keys = store.Keys.Where(k => !k.EndsWith("budget-exhausted.json", StringComparison.Ordinal)).ToList();
            Assert.GreaterOrEqual(keys.Count, 1);
            // First landed body is unavailable (0 points); second chart must still have been admitted.
            var bodies = keys.Select(k => JObject.Parse(Encoding.UTF8.GetString(store.ReadBytes(k)))).ToList();
            Assert.IsTrue(bodies.Any(d => d.Value<string>("status") == "unavailable"));
            Assert.IsTrue(bodies.Any(d =>
                d.Value<string>("status") == "complete" || d.Value<string>("status") == "truncated"
                || d.Value<string>("status") == "missing"),
                "second symbol must not be starved by an unsaved first charge");
        }

        [Test]
        public void ItemC_FitPathExactMatchOnPublishedBarEnd()
        {
            // Two precise-end daily closes (16:00). Observed span is one day, whose midnight
            // floor misses 16:00; the fit path must still exact-match a fill on that bar end.
            var parameters = Enabled("SPY", "2013-10-07", "2013-10-08");
            parameters[WLStrategyBase.StudioChartsMaxBarsKey] = "10";
            var algorithm = NewProbe(parameters);
            algorithm.SetStartDate(Day);
            algorithm.SetEndDate(Day.AddDays(2));
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            var day0Close = Day.AddHours(16);
            var day1Close = Day.AddDays(1).AddHours(16);
            algorithm.Feed(day0Close - TimeSpan.FromHours(16), 100m, TimeSpan.FromHours(16));
            algorithm.Feed(day1Close - TimeSpan.FromHours(16), 101m, TimeSpan.FromHours(16));
            algorithm.SeedFill(day1Close, 1m, 101.5m, "at-close");
            algorithm.Complete();

            var document = Json(store);
            Assert.AreEqual(TimeSpan.TicksPerDay, document["range"].Value<long>("bucketSpanTicks"),
                "two session closes a day apart must observe a one-day span");
            var marker = ((JArray)document["markers"]).Single();
            Assert.AreEqual("exact", marker.Value<string>("attachment"),
                "fit-path fill on a published bar end must exact-match without midnight flooring");
            Assert.AreEqual(
                ((JArray)document["bars"]).Last().Value<string>("timeLocal"),
                marker.Value<string>("bucketLocal"));
        }

        [Test]
        public void ItemC_ByteTrimDoesNotEmitBarsTruncation()
        {
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsMaxBytesKey] = "2500";
            parameters[WLStrategyBase.StudioChartsMaxBarsKey] = "100";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 40; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100.123456789m + index);
            }
            algorithm.Complete();

            var document = Json(store);
            Assert.AreNotEqual("rejected", document.Value<string>("status"));
            Assert.Less(((JArray)document["bars"]).Count, 40, "byte prefix must drop newest bars");
            Assert.IsFalse(((JArray)document["truncations"])
                .Any(row => row.Value<string>("budget") == "bars"),
                "byte-trim must not emit a bars truncation");
            Assert.IsTrue(((JArray)document["truncations"])
                .Any(row => row.Value<string>("budget") == "bytes"));
        }

        private static Dictionary<string, string> Enabled(string symbols, string start = null, string end = null)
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

        private static JObject Json(CountingObjectStore store) =>
            JObject.Parse(Encoding.UTF8.GetString(store.ReadBytes(
                store.Keys.Single(key => !key.EndsWith("budget-exhausted.json", StringComparison.Ordinal)))));

        private sealed class ChartProbe : WLStrategyBase
        {
            private FakeOrderProcessor _processor;

            public void FinishSetup() => InitializeWLStudioCharts();
            public void Complete() => OnEndOfAlgorithm();

            public void Feed(DateTime local, decimal price) =>
                Feed("SPY", local, price, TimeSpan.FromMinutes(1));

            public void Feed(DateTime local, decimal price, TimeSpan period) =>
                Feed("SPY", local, price, period);

            public void Feed(string ticker, DateTime local, decimal price) =>
                Feed(ticker, local, price, TimeSpan.FromMinutes(1));

            public void Feed(string ticker, DateTime local, decimal price, TimeSpan period)
            {
                var symbol = QuantConnect.Symbol.Create(ticker, SecurityType.Equity, Market.USA);
                var bar = new TradeBar(local, symbol, price, price + 1m, price - 1m, price, 10m, period);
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
                AddEquity("QQQ", Resolution.Minute);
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

        /// <summary>First SaveBytes throws; later saves succeed (for unavailable + second symbol).</summary>
        private sealed class FirstThrowThenCountStore : CountingObjectStore
        {
            private int _attempts;

            public override bool SaveBytes(string path, byte[] contents)
            {
                _attempts++;
                if (_attempts == 1)
                {
                    throw new InvalidOperationException("simulated store failure");
                }
                return base.SaveBytes(path, contents);
            }
        }
    }
}
