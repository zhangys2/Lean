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
using NUnit.Framework;
using QuantConnect;
using QuantConnect.Algorithm.CSharp.WLStyle;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Securities;
using QuantConnect.Tests.Common.Securities;
using QuantConnect.Tests.Engine.DataFeeds;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
    public class WLPhase4TransactionsTests
    {
        [Test]
        public void HandCheck_SignalCloseSizesSixShares_AndRejectsAtHigherOpen()
        {
            var equity = 300m;
            var closeBasis = 50m;
            var openMark = 60m;
            var closeContext = LongContext(equity, closeBasis);
            var quantity = WLPositionSizing.Calculate(
                new WLSizeRule(WLSizeMode.FixedValue, equity), in closeContext);
            Assert.AreEqual(6m, quantity);
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(MarginFactor: 1m));
            Assert.IsTrue(admission.Evaluate(Entry(1, quantity, equity, closeBasis)).Admitted);
            var blocked = admission.Evaluate(Entry(2, quantity, equity, openMark));
            Assert.IsFalse(blocked.Admitted);
            Assert.AreEqual(WLAdmissionReason.BuyingPower, blocked.Reason);
        }

        [Test]
        public void HandCheck_NextOpenBasisSizesFiveShares_AtThreeHundred()
        {
            var equity = 300m;
            var openBasis = 60m;
            var openContext = new WLSizeContext(WLTradeSide.Long, equity, null, openBasis);
            var quantity = WLPositionSizing.Calculate(
                new WLSizeRule(WLSizeMode.FixedValue, equity),
                in openContext);
            Assert.AreEqual(5m, quantity);
            var admission = new WLPortfolioAdmission(new WLPortfolioRules());
            Assert.IsTrue(admission.Evaluate(Entry(1, quantity, equity, openBasis)).Admitted);
        }

        [Test]
        public void QueueRequiresOptIn()
        {
            var algorithm = new TransactionProbe();
            algorithm.InitializeAlgorithm();
            algorithm.ArmQueueOnExecute();
            Assert.Throws<InvalidOperationException>(() => algorithm.RunOnce());
        }

        [Test]
        public void RejectsMooWithNextOpenBasis()
        {
            var algorithm = new TransactionProbe();
            algorithm.InitializeAlgorithm();
            algorithm.EnableTransactions();
            Assert.Throws<ArgumentException>(() => algorithm.QueueMooNextOpen());
        }

        [Test]
        public void PartialFillKeepsTheUnfilledRemainderReserved()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry,
                TransactionType.Buy,
                OrderType.Limit,
                10m,
                LimitPrice: 1m,
                Tag: "working"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            var working = algorithm.Intent(1);
            Assert.AreEqual(WLIntentStatus.Submitted, working.Status);
            var ticket = algorithm.Transactions.GetOrderTicket(working.OrderId.Value);
            var order = Order.CreateOrder(ticket.SubmitRequest);
            var fill = new OrderEvent(
                order.Id,
                order.Symbol,
                algorithm.UtcTime,
                OrderStatus.PartiallyFilled,
                OrderDirection.Buy,
                100m,
                4m,
                OrderFee.Zero);
            Assert.IsTrue(((IBacktestFillAdmission)algorithm).AdmitFill(order, fill));
            algorithm.OnOrderEvent(fill);
            Assert.AreEqual(WLIntentStatus.Partial, algorithm.Intent(1).Status);

            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry,
                TransactionType.Buy,
                OrderType.Market,
                5m,
                Tag: "blocked"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            var blocked = algorithm.Intent(2);
            Assert.AreEqual(WLIntentStatus.Nsf, blocked.Status);
            Assert.AreEqual(WLAdmissionReason.BuyingPower, blocked.AdmissionReason);
        }

        [Test]
        public void PreSubmitRejectionReleasesTheEntryReservation()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry,
                TransactionType.Buy,
                OrderType.Market,
                9m,
                Tag: "too-large-at-dispatch"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.SetCash(800m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            var rejected = algorithm.Intent(1);
            Assert.AreEqual(WLIntentStatus.Nsf, rejected.Status);
            Assert.AreEqual(WLAdmissionReason.BuyingPower, rejected.AdmissionReason);
            Assert.IsNull(rejected.OrderId);

            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry,
                TransactionType.Buy,
                OrderType.Market,
                1m,
                Tag: "fits-after-release"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Queued, algorithm.Intent(2).Status);
        }

        [Test]
        public void TransactionsRegressionCompletesWithPinnedOrders()
        {
            var run = AlgorithmRunner.RunLocalBacktest(
                nameof(WLPhase4TransactionsRegressionAlgorithm),
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed);
            var expected = ((WLPhase4TransactionsRegressionAlgorithm)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm)
                .ExpectedStatistics["OrderListHash"];
            Assert.AreEqual(expected, run.Results.FinalStatistics["OrderListHash"]);
        }

        private static WLSizeContext LongContext(decimal equity, decimal basis)
        {
            return new WLSizeContext(WLTradeSide.Long, equity, null, basis);
        }

        private static WLAdmissionContext Entry(long id, decimal quantity, decimal equity, decimal mark)
        {
            return new WLAdmissionContext(
                Symbol.Create("SPY", SecurityType.Equity, Market.USA),
                id,
                WLAdmissionGate.Entry,
                PositionType.Long,
                quantity,
                quantity * mark,
                0m,
                equity,
                0m,
                Array.Empty<Symbol>(),
                1,
                WLAdmissionPhase.Execution);
        }

        [Test]
        public void GapVetoRejectsTheDispatchClosePlusFee()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(146.35m);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                BasisPrice: WLBasisPrice.SignalClose, Tag: "gap"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 10, 11, 0), 145.309146396m);
            algorithm.Opening(new DateTime(2013, 10, 7, 10, 12, 0), 145.404255322m);

            var intent = algorithm.Intent(1);
            Assert.AreEqual(WLIntentStatus.Submitted, intent.Status);
            var order = Order.CreateOrder(algorithm.Transactions.GetOrderTicket(intent.OrderId.Value).SubmitRequest);
            var rejected = new OrderEvent(
                order.Id, order.Symbol, algorithm.UtcTime, OrderStatus.PartiallyFilled, OrderDirection.Buy,
                145.404255322m, 1m, new OrderFee(new CashAmount(1m, "USD")));
            Assert.IsFalse(((IBacktestFillAdmission)algorithm).AdmitFill(order, rejected));
            Assert.AreEqual(WLAdmissionReason.BuyingPower, algorithm.Intent(1).AdmissionReason);
        }

        [Test]
        public void RejectedRemainderAfterAPartialStaysPartial()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 10m, LimitPrice: 100m, Tag: "partial"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            var order = Order.CreateOrder(algorithm.Transactions.GetOrderTicket(algorithm.Intent(1).OrderId.Value).SubmitRequest);
            var partial = new OrderEvent(
                order.Id, order.Symbol, algorithm.UtcTime, OrderStatus.PartiallyFilled, OrderDirection.Buy,
                100m, 4m, OrderFee.Zero);
            Assert.IsTrue(((IBacktestFillAdmission)algorithm).AdmitFill(order, partial));
            algorithm.OnOrderEvent(partial);
            Assert.AreEqual(WLIntentStatus.Partial, algorithm.Intent(1).Status);

            var vetoed = new OrderEvent(
                order.Id, order.Symbol, algorithm.UtcTime, OrderStatus.PartiallyFilled, OrderDirection.Buy,
                200m, 6m, OrderFee.Zero);
            Assert.IsFalse(((IBacktestFillAdmission)algorithm).AdmitFill(order, vetoed));
            Assert.AreEqual(WLIntentStatus.Partial, algorithm.Intent(1).Status);
            Assert.AreEqual(WLAdmissionReason.BuyingPower, algorithm.Intent(1).AdmissionReason);
        }

        [Test]
        public void FillForwardSignalIsSizedAndSubmittedOnTheNextRealBar()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m, Tag: "ff"));
            algorithm.OnFillForwardBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            Assert.AreEqual(0, algorithm.OrdersCount);

            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.AreEqual(1, algorithm.OrdersCount);
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
        }

        [TestCase(0, 4, WLIntentStatus.Submitted)]
        [TestCase(2, 4, WLIntentStatus.Expired)]
        public void EntryExpiryHorizonUsesAllRealBars(int expiryBars, int barsAfter, WLIntentStatus expected)
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 1m, LimitPrice: 50m, Tag: "expiry"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            for (var bar = 0; bar < barsAfter; bar++)
            {
                algorithm.OnBar(new DateTime(2013, 10, 7, 9, 32 + bar, 0), 100m);
            }

            Assert.AreEqual(expected, algorithm.Intent(1).Status);
        }

        [Test]
        public void NextOpenRegressionFillsOnTheDispatchBarAtItsOpen()
        {
            var run = AlgorithmRunner.RunLocalBacktest(
                nameof(WLPhase4TransactionsNextOpenRegressionAlgorithm),
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed);
            var expected = ((WLPhase4TransactionsNextOpenRegressionAlgorithm)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm)
                .ExpectedStatistics["OrderListHash"];
            Assert.AreEqual(expected, run.Results.FinalStatistics["OrderListHash"]);
        }

        [TestCase(nameof(WLPhase4TransactionsGapRegressionAlgorithm))]
        [TestCase(nameof(WLPhase4TransactionsCrossedRegressionAlgorithm))]
        public void UpdatedFixturesCompleteWithTheirPinnedOrders(string algorithmName)
        {
            var run = AlgorithmRunner.RunLocalBacktest(
                algorithmName,
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed);
            var expected = ((IRegressionAlgorithmDefinition)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm)
                .ExpectedStatistics["OrderListHash"];
            Assert.AreEqual(expected, run.Results.FinalStatistics["OrderListHash"]);
        }

        private sealed class TransactionProbe : WLStrategyBase
        {
            private bool _queued;
            private bool _armQueue;

            public Symbol Symbol { get; private set; }

            public void ArmQueueOnExecute()
            {
                _armQueue = true;
            }

            public void InitializeAlgorithm()
            {
                SetStartDate(2013, 10, 7);
                SetEndDate(2013, 10, 7);
                SubscriptionManager.SetDataManager(new DataManagerStub(this));
                SetCash(100000);
                SetLiveMode(false);
                SetFinishedWarmingUp();
                Symbol = AddEquity("SPY", Resolution.Minute).Symbol;
                var processor = new FakeOrderProcessor { TransactionManager = Transactions };
                Transactions.SetOrderProcessor(processor);
            }

            public void EnableTransactions()
            {
                EnableWLTransactions(new WLTransactionOptions(new WLPortfolioRules()));
            }

            public void RunOnce()
            {
                var time = new DateTime(2013, 10, 7, 9, 31, 0);
                var bar = new TradeBar(time, Symbol, 100, 100, 100, 100, 1000, TimeSpan.FromMinutes(1));
                var utc = time.ConvertToUtc(TimeZones.NewYork);
                SetDateTime(utc);
                var slice = new Slice(time, new BaseData[] { bar }, utc);
                SetCurrentSlice(slice);
                Securities[Symbol].SetMarketPrice(bar);
                OnData(slice);
            }

            public void QueueMooNextOpen()
            {
                _queued = false;
                ArmQueueOnExecute();
                RunOnce();
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
                if (_queued || !_armQueue)
                {
                    return;
                }

                _queued = true;
                QueueWLTrade(bars, new WLTradeIntent(
                    WLIntentSide.Entry,
                    TransactionType.Buy,
                    OrderType.MarketOnOpen,
                    1m,
                    BasisPrice: WLBasisPrice.NextRealOpen,
                    Tag: "moo"));
            }
        }

        /// <summary>Drives signal, dispatch, and fill admission without the brokerage scan.</summary>
        private sealed class ReservationProbe : WLStrategyBase
        {
            private WLTradeIntent? _next;
            private bool _queued;

            public Symbol Symbol { get; private set; }

            public void InitializeAlgorithm(decimal cash, int expiryBars = 1)
            {
                SetStartDate(2013, 10, 7);
                SetEndDate(2013, 10, 7);
                SubscriptionManager.SetDataManager(new DataManagerStub(this));
                SetCash(cash);
                SetLiveMode(false);
                SetFinishedWarmingUp();
                Symbol = AddEquity("SPY", Resolution.Minute).Symbol;
                Securities[Symbol].SetFeeModel(new ConstantFeeModel(0));
                Transactions.SetOrderProcessor(new FakeOrderProcessor { TransactionManager = Transactions });
                EnableWLTransactions(new WLTransactionOptions(
                    new WLPortfolioRules(StartingCapital: cash, MarginFactor: 1m),
                    EntryExpiryBars: expiryBars));
            }

            public void SetNextIntent(WLTradeIntent intent)
            {
                _next = intent;
                _queued = false;
            }

            public WLIntentState Intent(long id)
            {
                return GetWLIntent(new WLIntentId(id));
            }

            public void OnBar(DateTime time, decimal price)
            {
                OnData(MakeSlice(time, price));
            }

            public void OnFillForwardBar(DateTime time, decimal price)
            {
                OnData(MakeSlice(time, price, fillForward: true));
            }

            public int OrdersCount => Transactions.GetOrderTickets().Count();

            public void Opening(DateTime time, decimal price)
            {
                AfterOpeningScan(MakeSlice(time, price));
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
                if (_queued || _next is not WLTradeIntent intent)
                {
                    return;
                }

                _queued = true;
                QueueWLTrade(bars, intent);
            }

            private Slice MakeSlice(DateTime time, decimal price, bool fillForward = false)
            {
                var realBar = new TradeBar(time, Symbol, price, price, price, price, 1000, TimeSpan.FromMinutes(1));
                var bar = fillForward ? (TradeBar)realBar.Clone(true) : realBar;
                var utc = time.ConvertToUtc(TimeZones.NewYork);
                SetDateTime(utc);
                var slice = new Slice(time, new BaseData[] { bar }, utc);
                SetCurrentSlice(slice);
                Securities[Symbol].SetMarketPrice(bar);
                return slice;
            }
        }
    }
}