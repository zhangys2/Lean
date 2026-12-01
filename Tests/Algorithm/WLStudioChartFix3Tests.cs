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
using Newtonsoft.Json;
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
    /// P5-F fix-round-3 behavioural pins (items 1–5 and cheap Lows). Each test is RED on 530c20c7a.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class WLStudioChartFix3Tests
    {
        private static readonly DateTime Day = new(2013, 10, 7);

        [Test]
        public void Item1_IndicatorCapIsSharedAcrossFamilies()
        {
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsIndicatorsKey] = "SMA,EMA,BB";
            parameters[WLStrategyBase.StudioChartsMaxIndicatorsKey] = "50";
            parameters[WLStrategyBase.StudioChartsMaxPointsKey] = "100000";
            parameters[WLStrategyBase.StudioChartsMaxBarsKey] = "2000";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 80; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            algorithm.Complete();

            var document = Json(store);
            Assert.AreEqual("truncated", document.Value<string>("status"));
            var families = (JArray)document["indicators"];
            Assert.GreaterOrEqual(families.Count, 1);
            var totalValues = families.Sum(family =>
                ((JArray)family["series"]).Sum(series => ((JArray)series["values"]).Count));
            Assert.LessOrEqual(totalValues, 50, "max-indicators is a per-symbol total across families");
            var truncation = ((JArray)document["truncations"])
                .Single(row => row.Value<string>("budget") == "indicators");
            Assert.AreEqual(50, truncation.Value<int>("limit"));
            Assert.Greater(truncation.Value<int>("dropped"), 0);

            // Composite components stay time-aligned when present.
            var bb = families.FirstOrDefault(family => family.Value<string>("name") == "BB");
            if (bb != null)
            {
                var series = (JArray)bb["series"];
                var counts = series.Select(row => ((JArray)row["values"]).Count).Distinct().ToList();
                Assert.AreEqual(1, counts.Count, "BB components must share the same timestamps");
            }
        }

        [Test]
        public void Item2_HourlySeriesUsesNativeSpanAndGrowsWhenOverMaxBars()
        {
            // Fit path (count <= max-bars): span must be the observed hour, not one minute.
            // Consecutive hours on one day so the observed delta is one hour (not a day gap).
            var fit = Enabled("SPY", "2013-10-07", "2013-10-07");
            fit[WLStrategyBase.StudioChartsMaxBarsKey] = "2000";
            var fitProbe = NewProbe(fit);
            fitProbe.SetStartDate(Day);
            fitProbe.SetEndDate(Day.AddDays(1));
            var fitStore = new CountingObjectStore();
            fitProbe.SetObjectStore(fitStore);
            fitProbe.FinishSetup();
            // TradeBar EndTime = Time + Period; feed starts so ends land on the hour.
            for (var hour = 10; hour <= 12; hour++)
            {
                fitProbe.Feed(
                    Day.AddHours(hour) - TimeSpan.FromHours(1), 100m + hour, TimeSpan.FromHours(1));
            }
            fitProbe.SeedFill(Day.AddHours(10).AddMinutes(40), 1m, 100.5m, "mid-hour");
            fitProbe.Complete();
            var fitDoc = Json(fitStore);
            Assert.AreEqual(TimeSpan.TicksPerHour, fitDoc["range"].Value<long>("bucketSpanTicks"));
            Assert.AreNotEqual(TimeSpan.TicksPerMinute, fitDoc["range"].Value<long>("bucketSpanTicks"));
            var fitMarker = ((JArray)fitDoc["markers"]).Single();
            // Fit path floors only when downsampling; a mid-bucket fill nearest-matches.
            Assert.AreEqual("nearest", fitMarker.Value<string>("attachment"));
            // Bars end 10:00/11:00/12:00; 10:40 is nearer 11:00 (20m) than 10:00 (40m).
            Assert.AreEqual(
                ((JArray)fitDoc["bars"])[1].Value<string>("timeLocal"),
                fitMarker.Value<string>("bucketLocal"));

            // Over max-bars: grow from the native hour until occupancy fits.
            var parameters = Enabled("SPY", "2013-10-07", "2013-10-08");
            parameters[WLStrategyBase.StudioChartsMaxBarsKey] = "3";
            var algorithm = NewProbe(parameters);
            algorithm.SetStartDate(Day);
            algorithm.SetEndDate(Day.AddDays(2));
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var hour = 0; hour < 10; hour++)
            {
                algorithm.Feed(
                    Day.AddHours(10 + hour) - TimeSpan.FromHours(1),
                    100m + hour,
                    TimeSpan.FromHours(1));
            }
            algorithm.Complete();
            var document = Json(store);
            Assert.LessOrEqual(((JArray)document["bars"]).Count, 3);
            Assert.GreaterOrEqual(document["range"].Value<long>("bucketSpanTicks"), TimeSpan.TicksPerHour);
        }

        [Test]
        public void Item3_ByteBudgetKeepsPriceRowsInsteadOfEmptyRejection()
        {
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsIndicatorsKey] = "SMA,EMA,BB";
            // Holds the envelope plus several price rows after overlays are trimmed; too small
            // for the full indicator overlay on 30 bars.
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

            var key = store.Keys.Single();
            var raw = Encoding.UTF8.GetString(store.ReadBytes(key));
            var document = JObject.Parse(raw);
            Assert.AreNotEqual("rejected", document.Value<string>("status"),
                document["rejection"]?.ToString() ?? raw[..Math.Min(200, raw.Length)]);
            var bars = (JArray)document["bars"];
            Assert.GreaterOrEqual(bars.Count, 2, "byte trim must keep price rows");
            Assert.LessOrEqual(Encoding.UTF8.GetByteCount(raw), 3500);
            Assert.AreEqual(Encoding.UTF8.GetByteCount(raw), document["budget"].Value<int>("usedBytes"));
        }

        [Test]
        public void Item4_TruncationStatusWhenAnyBudgetDrops()
        {
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsMaxPointsKey] = "4";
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
            Assert.IsNotEmpty((JArray)document["truncations"]);
            Assert.IsTrue(((JArray)document["truncations"])
                .Any(row => row.Value<string>("budget") == "points"));
        }

        [Test]
        public void Item5_SaveFailureRecordsUnavailableAndCompletes()
        {
            var parameters = Enabled("SPY");
            var algorithm = NewProbe(parameters);
            var store = new ThrowingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            algorithm.Feed(Day.AddHours(9.5), 100m);
            Assert.DoesNotThrow(() => algorithm.Complete());
            Assert.GreaterOrEqual(store.Saves, 1);
            var document = JObject.Parse(Encoding.UTF8.GetString(store.ReadBytes(store.Keys.Last())));
            Assert.AreEqual("unavailable", document.Value<string>("status"));
            Assert.AreEqual("save-failed", document["unavailable"]?.Value<string>("reason"));
        }

        [Test]
        public void Low6_RejectionPayloadIsFixedSize()
        {
            var parameters = Enabled("SPY");
            parameters[WLStrategyBase.StudioChartsMaxBytesKey] = "256";
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            for (var index = 0; index < 20; index++)
            {
                algorithm.Feed(Day.AddMinutes(9 * 60 + 31 + index), 100m + index);
            }
            algorithm.Complete();

            var key = store.Keys.Single();
            var bytes = store.ReadBytes(key);
            Assert.AreEqual(512, bytes.Length);
            var document = JObject.Parse(Encoding.UTF8.GetString(bytes));
            Assert.AreEqual("rejected", document.Value<string>("status"));
        }

        [Test]
        public void Low9_BarPricesUseTradeBarDecimals()
        {
            var parameters = Enabled("SPY");
            var algorithm = NewProbe(parameters);
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            algorithm.FinishSetup();
            // Not binary-exact: the double series changes this value; TradeBar decimals keep it.
            var price = 0.1m + 0.2m / 3m;
            var viaDouble = (decimal)(double)price;
            Assert.AreNotEqual(price, viaDouble, "fixture must lose precision through double");
            algorithm.Feed(Day.AddHours(9).AddMinutes(31), price, price + 0.01m, price - 0.01m, price, 1000m);
            algorithm.Complete();

            var raw = Encoding.UTF8.GetString(store.ReadBytes(store.Keys.Single()));
            var text = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // Canonical decimal strings on the wire (importer convention).
            Assert.That(raw, Does.Contain("\"open\":\"" + text + "\""));
            var document = JObject.Parse(raw);
            var bar = ((JArray)document["bars"]).Single();
            Assert.AreEqual(JTokenType.String, bar["open"].Type);
            Assert.AreEqual(price, bar.Value<decimal>("open"));
            Assert.AreEqual(price, bar.Value<decimal>("close"));
            Assert.AreNotEqual(viaDouble, bar.Value<decimal>("open"));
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

            public void Feed(DateTime local, decimal price, TimeSpan period) =>
                Feed(local, price, price + 1m, price - 1m, price, 10m, period);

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

        private sealed class ThrowingObjectStore : CountingObjectStore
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
