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
    /// P5-F fix-round-4 behavioural pins (gating Mediums 1–3 + decimal strings).
    /// Each test is RED on 0494590a7.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class WLStudioChartFix4Tests
    {
        private static readonly DateTime Day = new(2013, 10, 7);

        [Test]
        public void Item1_BytesTruncationKeptEqualsWrittenSize()
        {
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsIndicatorsKey] = "SMA,EMA,BB";
            parameters[WLStrategyBase.StudioChartsMaxBytesKey] = "3500";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 30; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100.123456789m + index);
            }
            algorithm.Complete();

            var raw = Encoding.UTF8.GetString(store.ReadBytes(store.Keys.Single()));
            var document = JObject.Parse(raw);
            Assert.AreNotEqual("rejected", document.Value<string>("status"));
            var written = Encoding.UTF8.GetByteCount(raw);
            Assert.AreEqual(written, document["budget"].Value<int>("usedBytes"));
            var bytesRow = ((JArray)document["truncations"])
                .Single(row => row.Value<string>("budget") == "bytes");
            Assert.LessOrEqual(bytesRow.Value<int>("kept"), 3500);
            Assert.AreEqual(written, bytesRow.Value<int>("kept"));
            Assert.AreEqual(document["budget"].Value<int>("usedBytes"), bytesRow.Value<int>("kept"));
        }

        [Test]
        public void Item2_FillsPastMaxPointsKeepPriceSeries()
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
            Assert.AreNotEqual("rejected", document.Value<string>("status"));
            Assert.AreEqual("truncated", document.Value<string>("status"));
            var bars = (JArray)document["bars"];
            var markers = (JArray)document["markers"];
            // Price first: 6 bars and 5 fills at max-points 4 => 4 bars and 0 markers.
            Assert.AreEqual(4, bars.Count, "price rows take the point budget before markers");
            Assert.AreEqual(0, markers.Count, "fills past the leftover point room are dropped");
            Assert.IsTrue(((JArray)document["truncations"])
                .Any(row => row.Value<string>("budget") == "markers"
                    || row.Value<string>("budget") == "points"));
        }

        [Test]
        public void Item3_OverlaysOverBudgetStillKeepFittingPrice()
        {
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsIndicatorsKey] = "SMA,EMA,BB";
            // Envelope + a few bars fit; markers+indicators on 40 bars do not.
            parameters[WLStrategyBase.StudioChartsMaxBytesKey] = "2800";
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
                algorithm.SeedFill(
                    Day.AddMinutes(9 * 60 + 35 + fill), 1m, 101m + fill, "m-" + fill);
            }
            algorithm.Complete();

            var raw = Encoding.UTF8.GetString(store.ReadBytes(store.Keys.Single()));
            var document = JObject.Parse(raw);
            Assert.AreNotEqual("rejected", document.Value<string>("status"),
                document["rejection"]?.ToString() ?? raw[..Math.Min(180, raw.Length)]);
            var bars = (JArray)document["bars"];
            Assert.GreaterOrEqual(bars.Count, 2, "price series alone must be measured and kept");
            var written = Encoding.UTF8.GetByteCount(raw);
            Assert.LessOrEqual(written, 2800);
            // Overlays were trimmed for bytes: the saved artifact's bytes.kept must be the
            // measured size (old trim published the previous over-limit pass as kept).
            var bytesRow = ((JArray)document["truncations"])
                .Single(row => row.Value<string>("budget") == "bytes");
            Assert.LessOrEqual(bytesRow.Value<int>("kept"), 2800);
            Assert.AreEqual(written, bytesRow.Value<int>("kept"));
        }

        [Test]
        public void DecimalPricesAreCanonicalStrings()
        {
            var parameters = Enabled("SPY");
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            var price = 0.1m + 0.2m / 3m;
            var text = price.ToString(CultureInfo.InvariantCulture);
            algorithm.Feed(Day.AddHours(9).AddMinutes(31), price, price + 0.01m, price - 0.01m, price, 1000m);
            algorithm.Complete();

            var raw = Encoding.UTF8.GetString(store.ReadBytes(store.Keys.Single()));
            Assert.That(raw, Does.Contain("\"open\":\"" + text + "\""));
            Assert.That(raw, Does.Contain("\"close\":\"" + text + "\""));
            Assert.That(raw, Does.Contain("\"volume\":\"1000\""));
            var bar = ((JArray)JObject.Parse(raw)["bars"]).Single();
            Assert.AreEqual(JTokenType.String, bar["open"].Type);
            Assert.AreEqual(price, bar.Value<decimal>("open"));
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
                Feed(local, price, price + 1m, price - 1m, price, 10m, TimeSpan.FromMinutes(1));

            public void Feed(
                DateTime local, decimal open, decimal high, decimal low, decimal close, decimal volume) =>
                Feed(local, open, high, low, close, volume, TimeSpan.FromMinutes(1));

            public void Feed(
                DateTime local, decimal open, decimal high, decimal low, decimal close, decimal volume,
                TimeSpan period)
            {
                var symbol = QuantConnect.Symbol.Create("SPY", SecurityType.Equity, Market.USA);
                var bar = new TradeBar(local, symbol, open, high, low, close, volume, period);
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
