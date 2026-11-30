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
using QuantConnect.Algorithm;
using QuantConnect.Algorithm.CSharp.WLStyle;
using QuantConnect.Brokerages.Backtesting;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Lean.Engine.Results;
using QuantConnect.Lean.Engine.TransactionHandlers;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.Fills;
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
            // This probe drives fills by hand, so the ticket is never closed and an expiry
            // would cancel the remainder; expiry is not what this test measures.
            algorithm.InitializeAlgorithm(1000m, 0);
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

        [Test]
        public void ExpiryOneBarCancelsBeforeTheSecondEligibleScan()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, 1);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 1m, LimitPrice: 50m, Tag: "expiry-1"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);

            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status, "the dispatch bar is not an eligible bar");

            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Expired, algorithm.Intent(1).Status, "the first eligible real bar must cancel");

            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 34, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Expired, algorithm.Intent(1).Status, "no second eligible fill scan");
        }

        [Test]
        public void ExpiryTwoBarsWaitsForTheSecondRealBarAndIgnoresFillForward()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, 2);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 1m, LimitPrice: 50m, Tag: "expiry-2"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            algorithm.OnFillForwardBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 34, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status,
                "one real bar after submission and a fill-forward gap are not a second bar");

            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 35, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Expired, algorithm.Intent(1).Status);
        }

        [Test]
        public void ExpiryZeroKeepsTheOrderWorking()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, 0);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 1m, LimitPrice: 50m, Tag: "expiry-0"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            for (var minute = 32; minute <= 37; minute++)
            {
                algorithm.OnBar(new DateTime(2013, 10, 7, 9, minute, 0), 100m);
            }

            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
        }

        [Test]
        public void UntouchedOrderCanFillOnItsLastEligibleBar()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, 1);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 1m, LimitPrice: 100m, Tag: "fills-last"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            var ticket = algorithm.TicketFor("fills-last");
            Assert.IsNotNull(ticket);
            var order = Order.CreateOrder(ticket.SubmitRequest);
            var fill = new OrderEvent(order.Id, order.Symbol, algorithm.UtcTime, OrderStatus.Filled,
                OrderDirection.Buy, 100m, 1m, OrderFee.Zero);
            Assert.IsTrue(((IBacktestFillAdmission)algorithm).AdmitFill(order, fill));
            algorithm.OnOrderEvent(fill);
            // The hand-driven fill never reaches the brokerage, so close the ticket the same
            // way the engine would before the next pre-user expiry pass.
            order.Status = OrderStatus.Filled;
            algorithm.Processor.AddOrder(order);
            ticket.SetOrder(order);
            Assert.AreEqual(WLIntentStatus.Filled, algorithm.Intent(1).Status);

            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 34, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Filled, algorithm.Intent(1).Status);
        }

        [Test]
        public void DueDispatchPrefersTheHigherWeightWhenCapacityIsScarce()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(100m);
            var spy = algorithm.Symbol;
            var ibm = algorithm.AddSymbol("IBM");
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    BasisPrice: WLBasisPrice.NextRealOpen, Weight: 1m, Tag: "low-weight")),
                (ibm, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    BasisPrice: WLBasisPrice.NextRealOpen, Weight: 10m, Tag: "high-weight")));
            algorithm.OnBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 31, 0), 100m),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 31, 0), 100m));
            algorithm.OpeningBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 100m),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 32, 0), 100m));

            Assert.AreEqual(WLIntentStatus.Nsf, algorithm.Intent(1).Status, "the earlier low-weight entry took the cash");
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(2).Status);
            Assert.IsNull(algorithm.TicketFor("low-weight"));
            Assert.IsNotNull(algorithm.TicketFor("high-weight"));
        }

        [Test]
        public void DueDispatchSubmitsExitsBeforeEntries()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 1m);
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 1m, Weight: 0m, Tag: "exit")),
                (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    BasisPrice: WLBasisPrice.NextRealOpen, Weight: 100m, Tag: "entry")));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            var exit = algorithm.TicketFor("exit");
            var entry = algorithm.TicketFor("entry");
            Assert.IsNotNull(exit);
            Assert.IsNotNull(entry);
            Assert.IsTrue(exit.OrderId < entry.OrderId, "the lower-weight exit must be submitted first");
        }

        [Test]
        public void DueDispatchBreaksEqualWeightsByOrdinalSymbolId()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, rules: new WLPortfolioRules(MarginFactor: 1m, MaxOpenPositions: 1));
            var spy = algorithm.Symbol;
            var ibm = algorithm.AddSymbol("IBM");
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    BasisPrice: WLBasisPrice.NextRealOpen, Tag: "spy")),
                (ibm, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    BasisPrice: WLBasisPrice.NextRealOpen, Tag: "ibm")));
            algorithm.OnBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 31, 0), 100m),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 31, 0), 100m));
            algorithm.OpeningBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 100m),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 32, 0), 100m));

            var winner = string.Compare(spy.ID.ToString(), ibm.ID.ToString(), StringComparison.Ordinal) <= 0 ? "spy" : "ibm";
            var loser = winner == "spy" ? "ibm" : "spy";
            Assert.IsNotNull(algorithm.TicketFor(winner));
            Assert.IsNull(algorithm.TicketFor(loser));
        }

        [Test]
        public void DueDispatchBreaksCompleteTiesByEmissionOrder()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(100m);
            var spy = algorithm.Symbol;
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    BasisPrice: WLBasisPrice.NextRealOpen, Tag: "first")),
                (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    BasisPrice: WLBasisPrice.NextRealOpen, Tag: "second")));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
            Assert.AreEqual(WLIntentStatus.Nsf, algorithm.Intent(2).Status);
        }

        [Test]
        public void FillForwardSignalSizesSignalCloseAtTheRealClose()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(300m);
            var spy = algorithm.Symbol;
            algorithm.SetSignals((spy, new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market,
                SizeRule: new WLSizeRule(WLSizeMode.FixedValue, 300m), Tag: "ff-close")));
            algorithm.OnFillForwardBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            Assert.AreEqual(0, algorithm.OrdersCount, "a stale bar must not submit anything");

            var dispatch = ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 50m, 60m, 50m, 60m);
            algorithm.OpeningBars(dispatch);
            var ticket = algorithm.TicketFor("ff-close");
            Assert.IsNotNull(ticket);
            Assert.AreEqual(5m, ticket.Quantity, "300 / 60 close, not 300 / 50 open or 300 / 100 stale close");
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
        }

        [Test]
        public void FillForwardSignalSizesNextRealOpenAtTheRealOpen()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(300m);
            var spy = algorithm.Symbol;
            algorithm.SetSignals((spy, new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market,
                SizeRule: new WLSizeRule(WLSizeMode.FixedValue, 300m),
                BasisPrice: WLBasisPrice.NextRealOpen, Tag: "ff-open")));
            algorithm.OnFillForwardBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);

            var dispatch = ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 50m, 60m, 50m, 60m);
            algorithm.OpeningBars(dispatch);
            var ticket = algorithm.TicketFor("ff-open");
            Assert.IsNotNull(ticket);
            Assert.AreEqual(6m, ticket.Quantity, "300 / 50 open, not the real close or the stale close");
            var marker = ticket.SubmitRequest.OrderProperties as WLOrderProperties;
            Assert.IsNotNull(marker);
            Assert.IsTrue(marker.NextOpenFill);
            Assert.AreEqual(dispatch.Time, marker.SubmittedLocalTime, "next-open must stay eligible on the dispatch bar");
            Assert.IsTrue(marker.SubmittedLocalTime < dispatch.EndTime);
        }

        [Test]
        public void FillForwardPromotionAppliesTheSignalCapInPriorityOrder()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, rules: new WLPortfolioRules(
                StartingCapital: 1000m, MarginFactor: 1m, MaxSignalsPerBar: 1));
            var spy = algorithm.Symbol;
            var ibm = algorithm.AddSymbol("IBM");
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 1m, Tag: "ff-low")),
                (ibm, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 10m, Tag: "ff-high")));
            algorithm.OnFillForwardBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 31, 0), 100m, fillForward: true),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 31, 0), 100m, fillForward: true));
            Assert.AreEqual(0, algorithm.OrdersCount);

            algorithm.OpeningBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 100m),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 32, 0), 100m));
            Assert.AreEqual(WLIntentStatus.Invalid, algorithm.Intent(1).Status);
            Assert.AreEqual(WLAdmissionReason.MaxSignals, algorithm.Intent(1).AdmissionReason);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(2).Status);
            Assert.IsNull(algorithm.TicketFor("ff-low"));
            Assert.IsNotNull(algorithm.TicketFor("ff-high"));
        }

        [Test]
        public void PromotedZeroSizeEntryIsTerminalAndCannotResurrect()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m);
            var spy = algorithm.Symbol;
            algorithm.SetSignals((spy, new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market,
                SizeRule: new WLSizeRule(WLSizeMode.FixedValue, 50m), Tag: "ff-zero")));
            algorithm.OnFillForwardBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            Assert.AreEqual(0, algorithm.OrdersCount);

            algorithm.OpeningBars(ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 100m));
            Assert.AreEqual(WLIntentStatus.Invalid, algorithm.Intent(1).Status);
            Assert.AreEqual(WLAdmissionReason.Invalid, algorithm.Intent(1).AdmissionReason);

            // A later dip or volume spike must not turn the stale signal into a fill.
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 33, 0), 50m);
            algorithm.OpeningBars(ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 34, 0), 50m));
            Assert.AreEqual(0, algorithm.OrdersCount);
        }

        [Test]
        public void MaxEntriesPerBarUsesTheDispatchBarForMixedAgeIntents()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, rules: new WLPortfolioRules(
                StartingCapital: 1000m, MarginFactor: 1m, MaxEntriesPerBar: 1));
            var spy = algorithm.Symbol;
            var ibm = algorithm.AddSymbol("IBM");
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 10m, Tag: "prior-signal")),
                (ibm, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 1m, Tag: "promoted-ff")));
            algorithm.OnBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 31, 0), 100m),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 31, 0), 100m, fillForward: true));
            algorithm.OpeningBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 100m),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 32, 0), 100m));

            Assert.AreEqual(1, algorithm.OrdersCount);
            Assert.IsNotNull(algorithm.TicketFor("prior-signal"));
            Assert.IsNull(algorithm.TicketFor("promoted-ff"));
            Assert.AreEqual(WLAdmissionReason.MaxEntries, algorithm.Intent(2).AdmissionReason);
        }

        [Test]
        public void MaxEntriesPerBarCountsDifferentSliceIdsInOneSortedDispatch()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, rules: new WLPortfolioRules(
                StartingCapital: 1000m, MarginFactor: 1m, MaxEntriesPerBar: 1));
            var spy = algorithm.Symbol;
            var ibm = algorithm.AddSymbol("IBM");
            var aapl = algorithm.AddSymbol("AAPL");
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 30m, Tag: "signal-a")),
                (ibm, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 20m, Tag: "promoted-b")),
                (aapl, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 10m, Tag: "signal-c")));
            algorithm.OnBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 31, 0), 100m),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 31, 0), 100m, fillForward: true),
                ReservationProbe.Bar(aapl, new DateTime(2013, 10, 7, 9, 31, 0), 100m));
            algorithm.OpeningBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 100m),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 32, 0), 100m),
                ReservationProbe.Bar(aapl, new DateTime(2013, 10, 7, 9, 32, 0), 100m));

            Assert.AreEqual(1, algorithm.OrdersCount);
            Assert.IsNotNull(algorithm.TicketFor("signal-a"));
            Assert.AreEqual(WLAdmissionReason.MaxEntries, algorithm.Intent(2).AdmissionReason);
            Assert.AreEqual(WLAdmissionReason.MaxEntries, algorithm.Intent(3).AdmissionReason);
        }

        [Test]
        public void PromotionLeavesTheSignalSlotForTheLowerWeightEntryThatFits()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(100m, rules: new WLPortfolioRules(
                StartingCapital: 100m, MarginFactor: 1m, MaxSignalsPerBar: 1));
            var spy = algorithm.Symbol;
            var ibm = algorithm.AddSymbol("IBM");
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 10m,
                    Weight: 10m, Tag: "too-big")),
                (ibm, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 1m, Tag: "fits")));
            algorithm.OnFillForwardBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 31, 0), 100m, fillForward: true),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 31, 0), 100m, fillForward: true));
            algorithm.OpeningBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 100m),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 32, 0), 100m));

            Assert.AreEqual(WLIntentStatus.Nsf, algorithm.Intent(1).Status);
            Assert.AreEqual(WLAdmissionReason.BuyingPower, algorithm.Intent(1).AdmissionReason);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(2).Status);
            Assert.AreEqual(1, algorithm.OrdersCount);
            Assert.IsNull(algorithm.TicketFor("too-big"));
            Assert.IsNotNull(algorithm.TicketFor("fits"));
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
        [Test]
        public void FilledPriorMarketEntryKeepsTheExecutionBarEntryCapBeforeSameSliceMoo()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0, rules: new WLPortfolioRules(
                StartingCapital: 1000m, MarginFactor: 1m, MaxEntriesPerBar: 1));
            var spy = algorithm.Symbol;
            var ibm = algorithm.AddSymbol("IBM");
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m, Tag: "prior-market"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);

            // Opening scan: this slice's market entry fills before OnData submits its MOO.
            var executionSlice = new DateTime(2013, 10, 7, 9, 32, 0);
            var filled = algorithm.TicketFor("prior-market");
            Assert.IsNotNull(filled);
            var order = Order.CreateOrder(filled.SubmitRequest);
            var fill = new OrderEvent(order.Id, order.Symbol, algorithm.UtcTime, OrderStatus.Filled,
                OrderDirection.Buy, 100m, 1m, OrderFee.Zero);
            Assert.IsTrue(((IBacktestFillAdmission)algorithm).AdmitFill(order, fill));
            algorithm.OnOrderEvent(fill);
            Assert.AreEqual(WLIntentStatus.Filled, algorithm.Intent(1).Status);

            algorithm.SetSignals((ibm, new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.MarketOnOpen, 1m, Tag: "later-moo")));
            algorithm.OnBars(
                ReservationProbe.Bar(spy, executionSlice, 100m),
                ReservationProbe.Bar(ibm, executionSlice, 100m));

            Assert.IsNull(algorithm.TicketFor("later-moo"), "the same-slice MOO must not reuse the entry slot");
            Assert.AreEqual(WLAdmissionReason.MaxEntries, algorithm.Intent(2).AdmissionReason);
            Assert.AreEqual(1, algorithm.OrdersCount);
        }

        [Test]
        public void InvalidTicketInOneDispatchDoesNotRewindTheEntryCap()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0, rules: new WLPortfolioRules(
                StartingCapital: 1000m, MarginFactor: 1m, MaxEntriesPerBar: 3));
            var spy = algorithm.Symbol;
            var ibm = algorithm.AddSymbol("IBM");
            var aapl = algorithm.AddSymbol("AAPL");
            var msft = algorithm.AddSymbol("MSFT");
            algorithm.Processor.RejectsOrder = requests => requests.Any(request => request.Tag == "invalid-middle");
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 40m, Tag: "entry-first")),
                (ibm, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 30m, Tag: "invalid-middle")),
                (aapl, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 20m, Tag: "entry-third")),
                (msft, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 10m, Tag: "entry-last")));
            var signalBars = new[] { spy, ibm, aapl, msft }
                .Select(symbol => ReservationProbe.Bar(symbol, new DateTime(2013, 10, 7, 9, 31, 0), 100m)).ToArray();
            var executionBars = new[] { spy, ibm, aapl, msft }
                .Select(symbol => ReservationProbe.Bar(symbol, new DateTime(2013, 10, 7, 9, 32, 0), 100m)).ToArray();
            algorithm.OnBars(signalBars);
            algorithm.OpeningBars(executionBars);

            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
            Assert.AreEqual(WLIntentStatus.BrokerVeto, algorithm.Intent(2).Status);
            Assert.AreEqual(WLAdmissionReason.BrokerVeto, algorithm.Intent(2).AdmissionReason);
            Assert.IsNotNull(algorithm.TicketFor("entry-third"));
            Assert.AreEqual(WLAdmissionReason.MaxEntries, algorithm.Intent(4).AdmissionReason,
                "the Invalid ticket must not rewind the dispatch-bar cap");
            Assert.IsNull(algorithm.TicketFor("entry-last"));
        }

        [Test]
        public void QueuedEntryCancelReleasesTheBuyingPowerReservation()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 9m,
                Tag: "canceled-queued-entry"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Queued, algorithm.Intent(1).Status);

            Assert.IsTrue(algorithm.Cancel(new WLIntentId(1)));
            Assert.AreEqual(WLIntentStatus.Canceled, algorithm.Intent(1).Status);

            // A queued signal-close entry is reserved at freeze. Without the release the
            // next entry is rejected for buying power even though no order is working.
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 9m,
                Tag: "fits-after-cancel"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Queued, algorithm.Intent(2).Status);
        }

        [Test]
        public void QueuedExitCancelReleasesTheQuantityReservation()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 10m);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 50m, Tag: "canceled-queued-exit"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Queued, algorithm.Intent(1).Status);
            Assert.IsTrue(algorithm.Cancel(new WLIntentId(1)));

            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 50m, Tag: "sized-after-cancel"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Queued, algorithm.Intent(2).Status,
                "the canceled exit must not keep the full holding reserved");

            algorithm.Opening(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            var ticket = algorithm.TicketFor("sized-after-cancel");
            Assert.IsNotNull(ticket);
            Assert.AreEqual(-10m, ticket!.Quantity);
        }

        [Test]
        public void WorkingExitCancelReleasesOnlyItsOwnReservation()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);
            // Forced inline delivery: CancelWLIntent still holds its pre-cancel snapshot when
            // the event arrives (the real engine's ordering is covered by the expiry test).
            algorithm.EmitCanceledEventInlineOnTicketCancel();
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 10m,
                    Weight: 10m, Tag: "cancel-this-exit")),
                (spy, new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 10m,
                    Weight: 1m, Tag: "sibling-exit")));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(2).Status);

            Assert.IsTrue(algorithm.Cancel(new WLIntentId(1)));

            // 20 shares are held, one of the two 10-share exits is still reserved. The new
            // exit must be clipped to the true 10-share remainder, not to a double-decremented 20.
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 20m,
                Tag: "third-exit"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Queued, algorithm.Intent(3).Status);

            algorithm.Opening(new DateTime(2013, 10, 7, 9, 34, 0), 100m);
            var ticket = algorithm.TicketFor("third-exit");
            Assert.IsNotNull(ticket);
            Assert.AreEqual(-10m, ticket!.Quantity,
                "one cancel must not subtract the sibling exit's reserved quantity");
        }

        [Test]
        public void InvalidExitTicketReleasesOnlyItsOwnReservation()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);
            algorithm.Processor.RejectsOrder = requests => requests.Any(request => request.Tag == "rejected-exit");
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 10m,
                    Weight: 10m, Tag: "rejected-exit")),
                (spy, new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 10m,
                    Weight: 1m, Tag: "sibling-exit")));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.AreEqual(WLIntentStatus.BrokerVeto, algorithm.Intent(1).Status);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(2).Status);

            // The brokerage's Invalid event arrives after the Invalid ticket branch already
            // released the reservation; both must count as one release for the intent.
            var rejected = algorithm.TicketFor("rejected-exit");
            Assert.IsNotNull(rejected);
            algorithm.OnOrderEvent(new OrderEvent(
                rejected!.OrderId, spy, algorithm.UtcTime, OrderStatus.Invalid,
                OrderDirection.Sell, 0m, 0m, OrderFee.Zero));

            // 20 shares are held and the sibling still reserves 10, so the new exit can
            // only be sized to 10 unless the Invalid intent was released twice.
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 20m,
                Tag: "third-exit"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Queued, algorithm.Intent(3).Status);

            algorithm.Opening(new DateTime(2013, 10, 7, 9, 34, 0), 100m);
            var ticket = algorithm.TicketFor("third-exit");
            Assert.IsNotNull(ticket);
            Assert.AreEqual(-10m, ticket!.Quantity,
                "an Invalid ticket must not subtract the sibling exit's reserved quantity");
        }

        [Test]
        public void BrokerVetoOnPromotedEntryLeavesTheSignalSlotForThePeer()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, rules: new WLPortfolioRules(
                StartingCapital: 1000m, MarginFactor: 1m, MaxSignalsPerBar: 1));
            var spy = algorithm.Symbol;
            var ibm = algorithm.AddSymbol("IBM");
            algorithm.Processor.RejectsOrder = requests => requests.Any(request => request.Tag == "vetoed-high");
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 10m, Tag: "vetoed-high")),
                (ibm, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                    Weight: 1m, Tag: "fits-low")));
            algorithm.OnFillForwardBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 31, 0), 100m, fillForward: true),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 31, 0), 100m, fillForward: true));
            algorithm.OpeningBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 100m),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 32, 0), 100m));

            Assert.AreEqual(WLIntentStatus.BrokerVeto, algorithm.Intent(1).Status);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(2).Status,
                "a rejected promoted entry must not consume the bar's signal slot");
            var vetoed = algorithm.TicketFor("vetoed-high");
            Assert.IsNotNull(vetoed);
            Assert.AreEqual(OrderStatus.Invalid, vetoed!.Status);
            Assert.IsNotNull(algorithm.TicketFor("fits-low"));
        }

        [Test]
        public void DeferredSliceIdSkipsOneDispatchAndSubmitsOnTheLaterBar()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            // The clock is the dispatch slice id (the bar's EndTime). The 09:32 bar's
            // dispatch is 09:33; targeting 09:34 skips it and allows the 09:33 bar's dispatch.
            var target = new DateTime(2013, 10, 7, 9, 34, 0).Ticks;
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                Tag: "deferred", DeferredSliceId: target));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Queued, algorithm.Intent(1).Status);

            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.IsNull(algorithm.TicketFor("deferred"), "the deferred order must skip this dispatch");
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.IsNull(algorithm.TicketFor("deferred"));

            algorithm.Opening(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
            Assert.IsNotNull(algorithm.TicketFor("deferred"));
        }

        [Test]
        public void ExpiredExitReleasesQuantityOnTheLaterCancelAcknowledgment()
        {
            // Real engine run: expiry publishes CancelPending immediately and drains the
            // Canceled event only after the algorithm's OnData for that slice.
            AlgorithmRunner.RunLocalBacktest(
                typeof(FU2ExitExpiryAlgorithm).FullName,
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed,
                algorithmLocation: "QuantConnect.Tests.dll");
            var algorithm = (FU2ExitExpiryAlgorithm)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;

            Assert.AreEqual(WLIntentStatus.Expired, algorithm.FirstExit.Status);
            Assert.IsTrue(algorithm.ReplacementSubmitted,
                "the expired exit must return its quantity before the replacement is sized");
            Assert.AreEqual(-10m, algorithm.ReplacementTicket.Quantity);
        }

        [Test]
        public void PartialExitConsumesBookedQuantityOnceAndDuplicateTerminalIsNoOp()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 50m, Tag: "partial-exit"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            var ticket = algorithm.TicketFor("partial-exit");
            Assert.IsNotNull(ticket);
            var order = Order.CreateOrder(ticket!.SubmitRequest);
            ticket.SetOrder(order);
            var partial = new OrderEvent(
                order.Id, spy, algorithm.UtcTime, OrderStatus.PartiallyFilled,
                OrderDirection.Sell, 100m, 4m, OrderFee.Zero);
            // The engine updates the ticket before calling OnOrderEvent.
            ticket.AddOrderEvent(partial);
            algorithm.OnOrderEvent(partial);
            algorithm.Portfolio[spy].SetHoldings(100m, 16m);

            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 50m, Tag: "after-partial"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Queued, algorithm.Intent(2).Status,
                "a 4-of-10 partial leaves 10 shares available, not 6");
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 34, 0), 100m);
            Assert.AreEqual(-10m, algorithm.TicketFor("after-partial")!.Quantity);

            // A replayed callback for the same booked fill consumes nothing; the ticket is
            // not touched again, so its cumulative QuantityFilled is unchanged.
            algorithm.OnOrderEvent(partial);
            Assert.IsTrue(algorithm.Cancel(new WLIntentId(1)));
            var canceled = new OrderEvent(
                order.Id, spy, algorithm.UtcTime, OrderStatus.Canceled,
                OrderDirection.Sell, 0m, 0m, OrderFee.Zero);
            algorithm.OnOrderEvent(canceled);
            algorithm.OnOrderEvent(canceled);

            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 50m, Tag: "after-cancel"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 35, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 36, 0), 100m);
            Assert.AreEqual(-6m, algorithm.TicketFor("after-cancel")!.Quantity,
                "duplicate terminal deliveries must not consume the sibling exit's 10 shares");
        }

        [Test]
        public void CancelDuringDispatchSkipsStaleNextOpenExitAndItsUnreservedId()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);
            algorithm.EmitEventOnSubmit(ticket =>
            {
                // BrokerageTransactionHandler can publish Invalid before the submit returns,
                // and a strategy callback can cancel a later queued exit inline here.
                algorithm.OnOrderEvent(new OrderEvent(
                    ticket.OrderId, ticket.Symbol, algorithm.UtcTime, OrderStatus.Invalid,
                    OrderDirection.Sell, 0m, 0m, OrderFee.Zero));
                algorithm.Cancel(new WLIntentId(2));
            });
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 10m,
                    BasisPrice: WLBasisPrice.NextRealOpen, Weight: 10m, Tag: "first-next-open")),
                (spy, new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 10m,
                    BasisPrice: WLBasisPrice.NextRealOpen, Weight: 1m, Tag: "cancel-during-dispatch")));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            Assert.IsNull(algorithm.TicketFor("cancel-during-dispatch"),
                "a cancel during dispatch must not submit its stale queued snapshot");
            Assert.AreEqual(WLIntentStatus.Canceled, algorithm.Intent(2).Status);

            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 20m,
                Tag: "replacement"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 34, 0), 100m);
            Assert.AreEqual(-10m, algorithm.TicketFor("replacement")!.Quantity,
                "the canceled zero-reserve id must not hold a stale reservation");
        }

        [Test]
        public void FillForwardDeferralSurvivesPromotionAndSkipsTheGapAtTheTarget()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            var target = new DateTime(2013, 10, 7, 9, 34, 0).Ticks;
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                Tag: "ff-deferred", DeferredSliceId: target));
            algorithm.OnFillForwardBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            Assert.AreEqual(0, algorithm.OrdersCount);

            // First real bar dispatches at slice 09:33, before the requested 09:34.
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.IsNull(algorithm.TicketFor("ff-deferred"));
            // No real data at the target id: the fill-forward bar adds no eligible dispatch.
            algorithm.OnFillForwardBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            Assert.IsNull(algorithm.TicketFor("ff-deferred"));

            algorithm.Opening(new DateTime(2013, 10, 7, 9, 34, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
            Assert.IsNotNull(algorithm.TicketFor("ff-deferred"));
        }

        [TestCase(OrderType.MarketOnOpen)]
        [TestCase(OrderType.MarketOnClose)]
        public void DeferredSessionOrderIsRejectedExplicitly(OrderType sessionType)
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, sessionType, 1m,
                BasisPrice: WLBasisPrice.SignalClose, Tag: "session-deferred", DeferredSliceId: 123));
            var error = Assert.Throws<ArgumentException>(() => algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m));
            Assert.IsNotNull(error);
            StringAssert.Contains("DeferredSliceId is not supported", error!.Message);
        }

        [Test]
        public void ScanBypassKeepsMarkedProtectiveOrdersAndTheDeadTriggerTailStaysRemoved()
        {
            var utc = new DateTime(2013, 10, 7, 14, 35, 0, DateTimeKind.Utc);
            var local = utc.ConvertFromUtc(TimeZones.NewYork);
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            algorithm.SetDateTime(utc);
            var spy = algorithm.Symbol;
            algorithm.Securities[spy].SetMarketPrice(
                new TradeBar(local.AddMinutes(-1), spy, 100m, 100m, 100m, 100m, 1000, TimeSpan.FromMinutes(1)));
            algorithm.Portfolio[spy].SetHoldings(100m, 10m);

            // The removed IsWorking tail could only fire with no new data after the trigger,
            // even when the parent completed at this time step. That fill must stay off.
            var trigger = utc.AddMinutes(-2);
            algorithm.Securities[spy].SetMarketPrice(
                new TradeBar(trigger.ConvertFromUtc(TimeZones.NewYork).AddMinutes(-1), spy, 100m, 100m, 100m, 100m, 1000, TimeSpan.FromMinutes(1)));
            var processor = new FakeOrderProcessor { TransactionManager = algorithm.Transactions };
            algorithm.Transactions.SetOrderProcessor(processor);
            var parentRequest = new SubmitOrderRequest(
                OrderType.Market, SecurityType.Equity, spy, 10m, 0m, 0m, 0m, 0m, false, utc, "parent", new OrderProperties());
            algorithm.Transactions.SetOrderId(parentRequest);
            var parentTicket = processor.Process(parentRequest);
            var parent = Order.CreateOrder(parentRequest);
            parent.Status = OrderStatus.Filled;
            parent.LastFillTime = utc;
            processor.AddOrder(parent);
            parentTicket.SetOrder(parent);
            parentTicket.AddOrderEvent(new OrderEvent(
                parent.Id, spy, utc, OrderStatus.Filled, OrderDirection.Buy, 100m, 10m, OrderFee.Zero));

            var child = new StopMarketOrder(spy, -10m, 90m, trigger)
            {
                Id = parent.Id + 1,
                Status = OrderStatus.Submitted,
                Properties = new WLOrderProperties(99, trigger, utc, false, protectiveChild: true, parentOrderId: parent.Id),
                Contingency = new OrderContingency(1, 1, new[]
                {
                    new ContingencyLink(1, ContingencyType.OneTriggersOther, ContingencyRole.Child, true, trigger)
                })
            };
            var provider = new AlgorithmSecurityProvider(algorithm);
            Assert.IsFalse(BacktestingBrokerage.IsWorking(child, utc, provider, algorithm),
                "no new data since the trigger means no same-slice fill, even when the parent just filled");

            // The earlier scan bypass is broader and must be preserved for marked children
            // with a parent id but no native Child link.
            algorithm.Securities[spy].SetFillModel(new FullFillModel());
            using var brokerage = new BacktestingBrokerage(algorithm);
            var fills = new List<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) => fills.AddRange(events.Where(e => e.Status.IsFill()));
            var markedRequest = new SubmitOrderRequest(
                OrderType.Limit, SecurityType.Equity, spy, 1m, 0m, 0m, 101m, 0m, false, utc, "marked",
                new WLOrderProperties(42, utc, utc, false, protectiveChild: true, parentOrderId: 99));
            algorithm.Transactions.SetOrderId(markedRequest);
            var markedTicket = processor.Process(markedRequest);
            var marked = Order.CreateOrder(markedRequest);
            processor.AddOrder(marked);
            markedTicket.SetOrder(marked);
            Assert.IsTrue(brokerage.PlaceOrder(marked));
            // A fresh bar after the order time is required by the fill model's stale-data guard.
            algorithm.Securities[spy].SetMarketPrice(
                new TradeBar(local, spy, 100m, 100m, 100m, 100m, 1000, TimeSpan.FromMinutes(1)));
            brokerage.Scan();
            Assert.AreEqual(1, fills.Count, "a marked protective child keeps its same-UTC scan eligibility");
        }

        [Test]
        public void WorkingExitCancelKeepsItsReserveUntilLeanConfirms()
        {
            // Real engine run. Lean answers ticket.Cancel with CancelPending inside OnData and
            // drains the request, publishing Canceled, only after OnData returns
            // (BrokerageTransactionHandler.CancelOrder, AlgorithmManager's post-OnData
            // ProcessSynchronousEvents). The replacement is frozen at the end of that OnData.
            AlgorithmRunner.RunLocalBacktest(
                typeof(FU2WorkingCancelAlgorithm).FullName,
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed,
                algorithmLocation: "QuantConnect.Tests.dll");
            var algorithm = (FU2WorkingCancelAlgorithm)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;

            Assert.AreEqual(WLIntentStatus.Invalid, algorithm.SameCallbackReplacement.Status,
                "20 held, both 10-share exits still reserved: the same-callback replacement clips to zero");
            Assert.IsNull(algorithm.TicketFor("same-callback-replacement"));
            Assert.IsTrue(algorithm.CancelAccepted);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.FirstAfterCancel.Status,
                "the working exit is not canceled until Lean confirms it");
            Assert.IsTrue(algorithm.FirstAfterCancel.CancelPending);

            Assert.AreEqual(WLIntentStatus.Canceled, algorithm.FirstAfterAck.Status);
            Assert.IsFalse(algorithm.FirstAfterAck.CancelPending);
            // After the acknowledgment only the canceled 10 came back; the sibling's expiry
            // is still awaiting its own acknowledgment.
            Assert.AreEqual(-10m, algorithm.TicketFor("after-ack-replacement")!.Quantity);
            Assert.AreEqual(WLIntentStatus.Expired, algorithm.Second.Status);
            Assert.AreEqual(-10m, algorithm.TicketFor("final-replacement")!.Quantity);
            Assert.LessOrEqual(algorithm.MaxOpenSellQuantity, 20m, "working exits never exceed the holding");
        }

        [Test]
        public void PendingStrategyCancelIsNotRelabeledByTheLaterExpiry()
        {
            // Hand-driven: the acknowledgment is held back across the exit's expiry bar, as a
            // live brokerage can. Lean's backtest drains it right after the canceling OnData.
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 50m, Tag: "canceled-before-expiry"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            var ticket = algorithm.TicketFor("canceled-before-expiry")!;
            algorithm.BookFill(ticket, 0m, OrderStatus.Submitted);
            Assert.IsTrue(algorithm.Cancel(new WLIntentId(1)));

            // The 09:33 bar is the exit's expiry bar.
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
            Assert.IsTrue(algorithm.Intent(1).CancelPending);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 34, 0)),
                "the pending cancel still reserves its 10 shares");

            algorithm.AcknowledgeCancel(ticket);
            Assert.AreEqual(WLIntentStatus.Canceled, algorithm.Intent(1).Status,
                "the strategy's cancel, not the expiry, is the disposition");
            Assert.AreEqual(20m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 36, 0)));
        }

        [Test]
        public void FillThatBeatsTheCancelAcknowledgmentIsConsumedAndAFailedCancelStaysLive()
        {
            // Lean's backtest drains a cancel before the next fill scan, so a fill beating the
            // acknowledgment, and a failed brokerage cancel (which reverts the order without an
            // event, BrokerageTransactionHandler.HandleCancelOrderRequest), are driven by hand.
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 30m);
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 10m,
                    Weight: 10m, Tag: "first")),
                (spy, new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 10m,
                    Weight: 1m, Tag: "second")));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            var first = algorithm.TicketFor("first")!;
            var second = algorithm.TicketFor("second")!;
            algorithm.BookFill(first, 0m, OrderStatus.Submitted);
            algorithm.BookFill(second, 0m, OrderStatus.Submitted);

            Assert.IsTrue(algorithm.Cancel(new WLIntentId(1)));
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 33, 0)),
                "30 held, 20 reserved: the pending cancel frees nothing yet");
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
            Assert.IsTrue(algorithm.Intent(1).CancelPending);

            // A 4-share fill beats the acknowledgment: it consumes four of the pending row.
            algorithm.BookFill(first, -4m);
            algorithm.Portfolio[spy].SetHoldings(100m, 26m);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 35, 0)),
                "26 held, 6 + 10 reserved");

            algorithm.AcknowledgeCancel(first);
            Assert.AreEqual(WLIntentStatus.Canceled, algorithm.Intent(1).Status);
            Assert.IsFalse(algorithm.Intent(1).CancelPending);
            Assert.AreEqual(16m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 37, 0)));

            // The brokerage refuses the second cancel: the order is still working.
            Assert.IsTrue(algorithm.Cancel(new WLIntentId(2)));
            second.CancelRequest.SetResponse(OrderResponse.Error(second.CancelRequest,
                OrderResponseErrorCode.BrokerageFailedToCancelOrder, "refused"));
            Assert.IsFalse(algorithm.Intent(2).CancelPending);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(2).Status);
            Assert.AreEqual(16m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 39, 0)),
                "a failed cancel keeps the row live");
            algorithm.BookFill(second, -3m);
            algorithm.Portfolio[spy].SetHoldings(100m, 23m);
            Assert.AreEqual(16m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 41, 0)),
                "23 held, 7 still reserved by the live order");
        }

        [Test]
        public void SizingCallbackThatCancelsTheSameExitLeavesNoReserveAndNoTicket()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var margin = new CallbackMarginModel();
            var es = algorithm.AddFutureSymbol(margin);
            algorithm.Portfolio[es].SetHoldings(100m, 20m);
            algorithm.SetSignals((es, new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Market,
                SizeRule: new WLSizeRule(WLSizeMode.Quantity, 10m), BasisPrice: WLBasisPrice.NextRealOpen,
                Tag: "canceled-in-margin")));
            algorithm.OnBars(ReservationProbe.Bar(es, new DateTime(2013, 10, 7, 9, 31, 0), 100m));
            Assert.AreEqual(WLIntentStatus.Queued, algorithm.Intent(1).Status);

            // The next-open resize asks the futures margin model for one contract before it
            // commits a reserve; the user model cancels the very intent being sized.
            var canceled = false;
            margin.OnPerContract = () => canceled = algorithm.Cancel(new WLIntentId(1));
            algorithm.OpeningBars(ReservationProbe.Bar(es, new DateTime(2013, 10, 7, 9, 32, 0), 100m));
            Assert.IsTrue(canceled, "the margin callback ran during sizing");

            algorithm.SetSignals((es, new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 20m,
                Tag: "replacement")));
            algorithm.OnBars(ReservationProbe.Bar(es, new DateTime(2013, 10, 7, 9, 33, 0), 100m));
            algorithm.OpeningBars(ReservationProbe.Bar(es, new DateTime(2013, 10, 7, 9, 34, 0), 100m));
            Assert.AreEqual(-20m, algorithm.TicketFor("replacement")!.Quantity,
                "the canceled intent must not leave a reserve behind");
            Assert.IsNull(algorithm.TicketFor("canceled-in-margin"));
            Assert.AreEqual(WLIntentStatus.Canceled, algorithm.Intent(1).Status);
        }

        [TestCase(OrderStatus.Canceled, WLIntentStatus.Expired)]
        [TestCase(OrderStatus.Filled, WLIntentStatus.Filled)]
        public void PartialAfterFailedExpiryCancelConsumesAndKeepsTheExpiredDisposition(
            OrderStatus terminal, WLIntentStatus expected)
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 50m, Tag: "expiring-exit"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            var ticket = algorithm.TicketFor("expiring-exit")!;
            algorithm.BookFill(ticket, 0m, OrderStatus.Submitted);
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Expired, algorithm.Intent(1).Status);

            // The brokerage refuses the expiry cancel; the order keeps working and fills.
            ticket.CancelRequest.SetResponse(OrderResponse.Error(ticket.CancelRequest,
                OrderResponseErrorCode.BrokerageFailedToCancelOrder, "refused"));
            algorithm.BookFill(ticket, -4m);
            algorithm.Portfolio[spy].SetHoldings(100m, 16m);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 34, 0)),
                "16 held, the expired-but-working exit holds 6");
            algorithm.BookFill(ticket, -3m);
            algorithm.Portfolio[spy].SetHoldings(100m, 13m);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 36, 0)),
                "13 held, 3 still reserved");

            if (terminal == OrderStatus.Canceled)
            {
                // A retried cancel succeeds this time.
                Assert.IsTrue(algorithm.Cancel(new WLIntentId(1)));
                algorithm.AcknowledgeCancel(ticket);
            }
            else
            {
                algorithm.BookFill(ticket, -3m, OrderStatus.Filled);
                algorithm.Portfolio[spy].SetHoldings(100m, 10m);
            }

            Assert.AreEqual(expected, algorithm.Intent(1).Status);
            Assert.AreEqual(algorithm.Portfolio[spy].Quantity, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 38, 0)),
                "the terminal event releases the remainder");
        }

        [Test]
        public void ReplayedAndOutOfOrderPartialsConsumeOnceAgainstCumulativeFill()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 10m, Tag: "replayed"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            var ticket = algorithm.TicketFor("replayed")!;
            algorithm.BookFill(ticket, 0m, OrderStatus.Submitted);

            // A callback whose fill the ticket has not booked frees nothing: FillQuantity is an
            // increment, not a cumulative total, and holdings have not moved.
            var first = new OrderEvent(ticket.OrderId, spy, algorithm.UtcTime, OrderStatus.PartiallyFilled,
                OrderDirection.Sell, 100m, -4m, OrderFee.Zero);
            algorithm.OnOrderEvent(first);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 33, 0)),
                "an unbooked fill must not release reserved shares");

            // Booked once by the engine, then the callback is replayed without changing the ticket.
            ticket.AddOrderEvent(first);
            algorithm.OnOrderEvent(first);
            algorithm.Portfolio[spy].SetHoldings(100m, 16m);
            Assert.AreEqual(-4m, ticket.QuantityFilled);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 35, 0)), "16 held, 6 reserved");
            algorithm.OnOrderEvent(first);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 37, 0)),
                "a replayed callback consumes nothing");

            // A distinct second partial, then the first event again, out of order.
            algorithm.BookFill(ticket, -3m);
            algorithm.Portfolio[spy].SetHoldings(100m, 13m);
            Assert.AreEqual(-7m, ticket.QuantityFilled);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 39, 0)), "13 held, 3 reserved");
            algorithm.OnOrderEvent(first);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 41, 0)),
                "an out-of-order replay consumes nothing");
        }

        [Test]
        public void SameIntentCancelDuringSubmissionHonorsTheTicketAndKeepsItsReserve()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);

            WLIntentState? duringSubmit = null;
            algorithm.EmitEventOnSubmit(ticket =>
            {
                if (ticket.SubmitRequest?.Tag != "cancel-during-submit")
                {
                    return;
                }

                // The ticket-to-intent mapping is installed only after SubmitOrderRequest
                // returns. A same-intent cancel from here must bind provisionally, not take
                // the queued path that drops reservations without a ticket to cancel.
                Assert.IsTrue(algorithm.Cancel(new WLIntentId(1)));
                duringSubmit = algorithm.Intent(1);
            });
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 1000m, Tag: "cancel-during-submit"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            Assert.IsNotNull(duringSubmit);
            Assert.AreNotEqual(WLIntentStatus.Queued, duringSubmit!.Status,
                "the submit is in flight; the cancel is bound provisionally, not as a queued cancel");
            Assert.AreNotEqual(WLIntentStatus.Canceled, duringSubmit.Status,
                "the intent is not terminal until Lean acknowledges the cancel");
            Assert.IsFalse(duringSubmit.CancelPending,
                "a deferred request is not Lean's pending cancel: there is no ticket to acknowledge it yet");

            var ticket = algorithm.TicketFor("cancel-during-submit")!;
            Assert.IsNotNull(ticket.CancelRequest,
                "the cancel recorded during submission must be honored against the returned ticket");
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status,
                "the intent is not Canceled until Lean acknowledges the cancellation");
            Assert.IsTrue(algorithm.Intent(1).CancelPending);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 33, 0)),
                "20 held, 10 still reserved by the cancel-pending working order");

            algorithm.AcknowledgeCancel(ticket);
            Assert.AreEqual(WLIntentStatus.Canceled, algorithm.Intent(1).Status);
            Assert.IsFalse(algorithm.Intent(1).CancelPending);
            Assert.AreEqual(20m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 35, 0)));
        }

        [Test]
        public void InlineCanceledDuringSubmissionSeesTheProvisionalBinding()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);

            WLIntentStatus? seen = null;
            algorithm.EmitEventOnSubmit(ticket =>
            {
                if (ticket.SubmitRequest?.Tag != "inline-canceled")
                {
                    return;
                }

                seen = algorithm.Intent(1).Status;
                // Lean books the order before publishing the callback, so the fallback
                // attribution through WLOrderProperties can find this still-unmapped id.
                var order = Order.CreateOrder(ticket.SubmitRequest);
                order.Status = OrderStatus.Canceled;
                algorithm.Processor.AddOrder(order);
                ticket.SetOrder(order);
                algorithm.OnOrderEvent(new OrderEvent(
                    ticket.OrderId, spy, algorithm.UtcTime, OrderStatus.Canceled,
                    OrderDirection.Sell, 0m, 0m, OrderFee.Zero));
            });
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 1000m, Tag: "inline-canceled"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            Assert.AreNotEqual(WLIntentStatus.Queued, seen,
                "the event arrives before the ticket-to-intent mapping exists; a provisional binding is installed");
            Assert.AreEqual(WLIntentStatus.Canceled, algorithm.Intent(1).Status);
            Assert.AreEqual(20m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 33, 0)),
                "the inline terminal event releases the reservation once");
        }

        [Test]
        public void InlinePartialFillDuringSubmissionConsumesOnceAgainstTheProvisionalBinding()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);

            WLIntentStatus? seen = null;
            algorithm.EmitEventOnSubmit(ticket =>
            {
                if (ticket.SubmitRequest?.Tag != "inline-partial")
                {
                    return;
                }

                seen = algorithm.Intent(1).Status;
                var order = Order.CreateOrder(ticket.SubmitRequest);
                order.Status = OrderStatus.PartiallyFilled;
                algorithm.Processor.AddOrder(order);
                ticket.SetOrder(order);
                var fill = new OrderEvent(ticket.OrderId, spy, algorithm.UtcTime,
                    OrderStatus.PartiallyFilled, OrderDirection.Sell, 100m, -4m, OrderFee.Zero);
                ticket.AddOrderEvent(fill);
                algorithm.OnOrderEvent(fill);
                algorithm.Portfolio[spy].SetHoldings(100m, 16m);
            });
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 1000m, Tag: "inline-partial"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            Assert.AreNotEqual(WLIntentStatus.Queued, seen,
                "the fill arrives before the ticket-to-intent mapping exists; a provisional binding is installed");
            Assert.AreEqual(WLIntentStatus.Partial, algorithm.Intent(1).Status);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 33, 0)),
                "16 held, the partial consumed 4 of the 10-share row");
        }

        [Test]
        public void InlineFillDuringSubmissionResolvesTheProvisionalBinding()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);

            WLIntentStatus? seen = null;
            algorithm.EmitEventOnSubmit(ticket =>
            {
                if (ticket.SubmitRequest?.Tag != "inline-filled")
                {
                    return;
                }

                seen = algorithm.Intent(1).Status;
                var order = Order.CreateOrder(ticket.SubmitRequest);
                order.Status = OrderStatus.Filled;
                algorithm.Processor.AddOrder(order);
                ticket.SetOrder(order);
                var fill = new OrderEvent(ticket.OrderId, spy, algorithm.UtcTime,
                    OrderStatus.Filled, OrderDirection.Sell, 100m, -10m, OrderFee.Zero);
                ticket.AddOrderEvent(fill);
                algorithm.OnOrderEvent(fill);
                algorithm.Portfolio[spy].SetHoldings(100m, 10m);
            });
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 1000m, Tag: "inline-filled"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            Assert.AreNotEqual(WLIntentStatus.Queued, seen,
                "the fill arrives before the ticket-to-intent mapping exists; a provisional binding is installed");
            Assert.AreEqual(WLIntentStatus.Filled, algorithm.Intent(1).Status);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 33, 0)),
                "the inline fill released the whole row");
        }

        [Test]
        public void ExpiredEntryPartialThenCanceledReleasesAllBuyingPower()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 1);
            var spy = algorithm.Symbol;
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 10m,
                LimitPrice: 100m, Tag: "expiring-entry"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
            var ticket = algorithm.TicketFor("expiring-entry")!;

            // The first eligible real bar requests the expiry cancel and releases the
            // admission reservation.
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Expired, algorithm.Intent(1).Status);

            // A late partial fill is re-admitted by the fill gate, then reaches OnOrderEvent.
            var order = Order.CreateOrder(ticket.SubmitRequest);
            order.Status = OrderStatus.PartiallyFilled;
            ticket.SetOrder(order);
            var partial = new OrderEvent(order.Id, spy, algorithm.UtcTime,
                OrderStatus.PartiallyFilled, OrderDirection.Buy, 100m, 4m, OrderFee.Zero);
            Assert.IsTrue(((IBacktestFillAdmission)algorithm).AdmitFill(order, partial));
            ticket.AddOrderEvent(partial);
            algorithm.OnOrderEvent(partial);
            Assert.AreEqual(WLIntentStatus.Partial, algorithm.Intent(1).Status);

            // Lean finally acknowledges the expiry cancel.
            algorithm.AcknowledgeCancel(ticket);
            Assert.AreEqual(WLIntentStatus.Expired, algorithm.Intent(1).Status,
                "the late partial must not erase the expiry disposition");

            // All buying power is back: a seven-share entry fits in the 1000 cash account.
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 7m,
                Tag: "after-expired-entry"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 35, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 36, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(2).Status,
                "a late fill on an expired entry must not leave a stale buying-power reservation");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void DeferredCancelSurvivesAnInlinePartialInEitherOrdering(bool cancelBeforePartial)
        {
            // Real-handler order of operations: the order is booked as Submitted before the
            // brokerage callbacks, so a New-ticket cancel refusal cannot hide the sequence.
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);
            var tag = cancelBeforePartial ? "cancel-then-partial" : "partial-then-cancel";

            WLIntentState? duringSubmit = null;
            algorithm.EmitEventOnSubmit(ticket =>
            {
                if (ticket.SubmitRequest?.Tag != tag)
                {
                    return;
                }

                if (cancelBeforePartial)
                {
                    Assert.IsTrue(algorithm.Cancel(new WLIntentId(1)));
                    duringSubmit = algorithm.Intent(1);
                }

                var order = Order.CreateOrder(ticket.SubmitRequest);
                order.Status = OrderStatus.PartiallyFilled;
                algorithm.Processor.AddOrder(order);
                ticket.SetOrder(order);
                var fill = new OrderEvent(ticket.OrderId, spy, algorithm.UtcTime,
                    OrderStatus.PartiallyFilled, OrderDirection.Sell, 100m, -4m, OrderFee.Zero);
                ticket.AddOrderEvent(fill);
                algorithm.Portfolio[spy].SetHoldings(100m, 16m);
                algorithm.OnOrderEvent(fill);
                Assert.AreEqual(WLIntentStatus.Partial, algorithm.Intent(1).Status);

                if (!cancelBeforePartial)
                {
                    Assert.IsTrue(algorithm.Cancel(new WLIntentId(1)));
                    Assert.IsNull(ticket.CancelRequest,
                        "the submit call is still in flight: this cancel is deferred, not sent to Lean");
                }
            }, modelEngineSubmission: true);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 1000m, Tag: tag));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            if (cancelBeforePartial)
            {
                Assert.IsFalse(duringSubmit!.CancelPending,
                    "inside SubmitOrderRequest the request is deferred, not a Lean pending cancel");
            }

            var ticket = algorithm.TicketFor(tag)!;
            Assert.AreEqual(WLIntentStatus.Partial, algorithm.Intent(1).Status,
                "the inline partial's state must survive the drain");
            Assert.IsNotNull(ticket.CancelRequest, "the deferred cancel is sent after the ticket is bound");
            Assert.IsTrue(algorithm.Intent(1).CancelPending);
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 33, 0)),
                "16 held, the six-share remainder stays reserved until the ack");

            algorithm.AcknowledgeCancel(ticket);
            Assert.AreEqual(WLIntentStatus.Canceled, algorithm.Intent(1).Status);
            Assert.IsFalse(algorithm.Intent(1).CancelPending);
            Assert.AreEqual(16m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 35, 0)),
                "the acknowledgement releases the remainder");
        }

        [Test]
        public void RefusedDeferredCancelDoesNotDeferExpiryForever()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 1);
            var spy = algorithm.Symbol;

            algorithm.EmitEventOnSubmit(ticket =>
            {
                if (ticket.SubmitRequest?.Tag != "refused-deferred")
                {
                    return;
                }

                Assert.IsTrue(algorithm.Cancel(new WLIntentId(1)));
                var order = Order.CreateOrder(ticket.SubmitRequest);
                order.Status = OrderStatus.PartiallyFilled;
                algorithm.Processor.AddOrder(order);
                ticket.SetOrder(order);
                var fill = new OrderEvent(ticket.OrderId, spy, algorithm.UtcTime,
                    OrderStatus.PartiallyFilled, OrderDirection.Buy, 100m, 4m, OrderFee.Zero);
                ticket.AddOrderEvent(fill);
                algorithm.Portfolio[spy].SetHoldings(100m, 4m);
                algorithm.OnOrderEvent(fill);
            }, modelEngineSubmission: true);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 10m,
                LimitPrice: 100m, Tag: "refused-deferred"));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

            var ticket = algorithm.TicketFor("refused-deferred")!;
            Assert.IsNotNull(ticket.CancelRequest, "the deferred request was really sent to Lean");
            ticket.CancelRequest.SetResponse(OrderResponse.Error(ticket.CancelRequest,
                OrderResponseErrorCode.BrokerageFailedToCancelOrder, "refused"));
            Assert.IsFalse(algorithm.Intent(1).CancelPending,
                "a refused request is not pending, even though the order is still working");
            Assert.AreEqual(WLIntentStatus.Partial, algorithm.Intent(1).Status);

            // No acknowledgment will arrive. Expiry must proceed instead of deferring on a
            // cancel request that never existed in the old code path.
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Expired, algorithm.Intent(1).Status);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SubmitExceptionReconcilesOnEitherSideOfRegistration(bool beforeRegistration)
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);
            var tag = beforeRegistration ? "throw-before" : "throw-after";
            if (beforeRegistration)
            {
                algorithm.EmitBeforeSubmit(request =>
                {
                    if (request.Tag == tag)
                    {
                        throw new InvalidOperationException("shortable provider failed");
                    }
                });
            }
            else
            {
                algorithm.EmitEventOnSubmit(ticket =>
                {
                    if (ticket.SubmitRequest?.Tag == tag)
                    {
                        throw new InvalidOperationException("brokerage failed after registration");
                    }
                });
            }

            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                LimitPrice: 1000m, Tag: tag));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            Assert.Throws<InvalidOperationException>(() =>
                algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m));

            if (beforeRegistration)
            {
                Assert.AreEqual(WLIntentStatus.Invalid, algorithm.Intent(1).Status);
                Assert.IsNull(algorithm.Intent(1).OrderId);
                Assert.AreEqual(0, algorithm.OrdersCount, "no ticket was registered");
                Assert.AreEqual(20m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 33, 0)),
                    "no reserve survives a submit that never registered an order");
                return;
            }

            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status,
                "a discoverable ticket is bound, not stranded in Submitting");
            Assert.IsNotNull(algorithm.Intent(1).OrderId);
            Assert.AreEqual(1, algorithm.OrdersCount, "the uncertain submit is never retried");
            Assert.AreEqual(10m, algorithm.ExitCapacity(new DateTime(2013, 10, 7, 9, 33, 0)),
                "20 held, the bound ticket still reserves ten");

            var ticket = algorithm.TicketFor(tag)!;
            algorithm.AcknowledgeCancel(ticket);
            Assert.AreEqual(WLIntentStatus.Canceled, algorithm.Intent(1).Status,
                "the bound ticket's terminal event still releases the row");
        }

        [Test]
        public void RealHandlerSubmittedCallbackCancelIsDrainedAfterTheInlinePartial()
        {
            // The cancel comes from the real BacktestingBrokerage Submitted event inside
            // BrokerageTransactionHandler's submit, not from the fake processor's delegate.
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0);
            var spy = algorithm.Symbol;
            algorithm.Portfolio[spy].SetHoldings(100m, 20m);

            using var brokerage = new BacktestingBrokerage(algorithm);
            var handler = new BacktestingTransactionHandler();
            handler.Initialize(algorithm, brokerage, new BacktestingResultHandler());
            algorithm.Transactions.SetOrderProcessor(handler);

            OrderTicket? parent = null;
            WLIntentState? duringSubmit = null;
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var submitted in events.Where(e => e.Status == OrderStatus.Submitted))
                {
                    parent = handler.GetOrderTicket(submitted.OrderId);
                    // The real handler has published the order, but SubmitOrderRequest has
                    // not returned: this cancel can only be deferred.
                    Assert.IsTrue(algorithm.Cancel(new WLIntentId(1)));
                    duringSubmit = algorithm.Intent(1);
                    var order = Order.CreateOrder(parent.SubmitRequest);
                    order.Status = OrderStatus.PartiallyFilled;
                    parent.SetOrder(order);
                    var fill = new OrderEvent(parent.OrderId, spy, algorithm.UtcTime,
                        OrderStatus.PartiallyFilled, OrderDirection.Sell, 100m, -4m, OrderFee.Zero);
                    parent.AddOrderEvent(fill);
                    algorithm.Portfolio[spy].SetHoldings(100m, 16m);
                    algorithm.OnOrderEvent(fill);
                }
            };

            try
            {
                algorithm.SetNextIntent(new WLTradeIntent(
                    WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                    LimitPrice: 1000m, Tag: "engine-deferred"));
                algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
                algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);

                Assert.IsNotNull(parent);
                Assert.IsFalse(duringSubmit!.CancelPending);
                Assert.AreEqual(WLIntentStatus.Partial, algorithm.Intent(1).Status);
                Assert.IsNotNull(parent.CancelRequest, "the deferred cancel is drained after the real submit returns");
                Assert.IsTrue(algorithm.Intent(1).CancelPending);
                algorithm.AcknowledgeCancel(parent);
                Assert.AreEqual(WLIntentStatus.Canceled, algorithm.Intent(1).Status);
            }
            finally
            {
                handler.Exit();
            }
        }

        /// <summary>A user margin model that runs a callback when sizing asks for one contract.</summary>
        private sealed class CallbackMarginModel : BuyingPowerModel
        {
            public Action? OnPerContract { get; set; }

            public override InitialMargin GetInitialMarginRequirement(InitialMarginParameters parameters)
            {
                if (parameters.Quantity == 1m && OnPerContract is Action callback)
                {
                    OnPerContract = null;
                    callback();
                }

                return new InitialMargin(1000m * Math.Abs(parameters.Quantity));
            }
        }

        /// <summary>
        /// Engine-backed working cancel: 20 long and two 10-share limit exits that cannot fill.
        /// The first is canceled from OnData and a replacement is queued in the same callback.
        /// </summary>
        public class FU2WorkingCancelAlgorithm : WLStrategyBase
        {
            // Backtesting processes even an asynchronous submission at once
            // (BacktestingTransactionHandler.WaitForOrderSubmission), so both exits are
            // Submitted, not New, when OnData cancels the first one.
            private bool _holdingsSet;

            public override void Initialize()
            {
                SetStartDate(2013, 10, 7);
                SetEndDate(2013, 10, 7);
                SetCash(100000);
                AddEquity("SPY", Resolution.Minute);
                EnableWLTransactions(new WLTransactionOptions(
                    new WLPortfolioRules(StartingCapital: 100000m, MarginFactor: 1m)));
            }

            public WLIntentState First => GetWLIntent(new WLIntentId(1));
            public WLIntentState Second => GetWLIntent(new WLIntentId(2));
            public bool CancelAccepted { get; private set; }
            public WLIntentState FirstAfterCancel { get; private set; }
            public WLIntentState FirstAfterAck { get; private set; }
            public WLIntentState SameCallbackReplacement => GetWLIntent(_sameCallback);
            public decimal MaxOpenSellQuantity { get; private set; }

            private WLIntentId _sameCallback;

            public OrderTicket? TicketFor(string tag)
            {
                return Transactions.GetOrderTickets().FirstOrDefault(ticket => ticket.SubmitRequest?.Tag == tag);
            }

            public override void OnOrderEvent(OrderEvent orderEvent)
            {
                base.OnOrderEvent(orderEvent);
                TrackOpenSells();
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
                if (!_holdingsSet)
                {
                    Portfolio[bars.Symbol].SetHoldings(100m, 20m);
                    _holdingsSet = true;
                }

                TrackOpenSells();
                switch (idx)
                {
                    case 1:
                        QueueWLTrade(bars, Exit("first-exit", 10m));
                        QueueWLTrade(bars, Exit("second-exit", 1m));
                        break;
                    case 2:
                        CancelAccepted = CancelWLIntent(new WLIntentId(1));
                        FirstAfterCancel = GetWLIntent(new WLIntentId(1));
                        _sameCallback = QueueWLTrade(bars, Exit("same-callback-replacement", 0m));
                        break;
                    case 3:
                        FirstAfterAck = GetWLIntent(new WLIntentId(1));
                        QueueWLTrade(bars, Exit("after-ack-replacement", 0m));
                        break;
                    case 4:
                        QueueWLTrade(bars, Exit("final-replacement", 0m, 20m));
                        break;
                }
            }

            private static WLTradeIntent Exit(string tag, decimal weight, decimal quantity = 10m)
            {
                return new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, quantity,
                    LimitPrice: 1000m, Weight: weight, Tag: tag);
            }

            private void TrackOpenSells()
            {
                var open = Transactions.GetOpenOrderTickets()
                    .Where(ticket => ticket.Quantity < 0m)
                    .Sum(ticket => -ticket.QuantityRemaining);
                MaxOpenSellQuantity = Math.Max(MaxOpenSellQuantity, open);
            }
        }

        private sealed class FullFillModel : FillModel
        {
            public override Fill Fill(FillModelParameters parameters)
            {
                var fill = new OrderEvent(
                    parameters.Order,
                    parameters.Security.LocalTime.ConvertToUtc(parameters.Security.Exchange.TimeZone),
                    OrderFee.Zero)
                {
                    Status = OrderStatus.Filled,
                    FillPrice = parameters.Security.Price,
                    FillQuantity = parameters.Order.Quantity
                };
                return new Fill(fill);
            }
        }

        private sealed class AlgorithmSecurityProvider : ISecurityProvider
        {
            private readonly QCAlgorithm _algorithm;

            public AlgorithmSecurityProvider(QCAlgorithm algorithm)
            {
                _algorithm = algorithm;
            }

            public Security GetSecurity(Symbol symbol)
            {
                _algorithm.Securities.TryGetValue(symbol, out var security);
                return security;
            }
        }

        /// <summary>Engine-backed path: expiry acknowledgment drains after the algorithm's OnData.</summary>
        public class FU2ExitExpiryAlgorithm : WLStrategyBase
        {
            private bool _holdingsSet;

            public override void Initialize()
            {
                SetStartDate(2013, 10, 7);
                SetEndDate(2013, 10, 7);
                SetCash(100000);
                AddEquity("SPY", Resolution.Minute);
                EnableWLTransactions(new WLTransactionOptions(
                    new WLPortfolioRules(StartingCapital: 100000m, MarginFactor: 1m)));
            }

            public WLIntentState FirstExit => GetWLIntent(new WLIntentId(1));
            public bool ReplacementSubmitted { get; private set; }

            public override void OnOrderEvent(OrderEvent orderEvent)
            {
                base.OnOrderEvent(orderEvent);
                var ticket = Transactions.GetOrderTicket(orderEvent.OrderId);
                if (ticket?.SubmitRequest?.Tag == "replacement-exit" && orderEvent.Status == OrderStatus.Submitted)
                {
                    ReplacementSubmitted = true;
                }
            }

            public OrderTicket ReplacementTicket => Transactions.GetOrderTickets()
                .First(ticket => ticket.SubmitRequest?.Tag == "replacement-exit");

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
                if (!_holdingsSet)
                {
                    Portfolio[bars.Symbol].SetHoldings(100m, 10m);
                    _holdingsSet = true;
                }

                if (idx == 1)
                {
                    QueueWLTrade(bars, new WLTradeIntent(
                        WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                        LimitPrice: 1000m, Tag: "first-exit"));
                }
                else if (idx == 4)
                {
                    QueueWLTrade(bars, new WLTradeIntent(
                        WLIntentSide.Exit, TransactionType.Sell, OrderType.Limit, 10m,
                        LimitPrice: 1000m, Tag: "replacement-exit"));
                }
            }
        }

        private sealed class ReservationProbe : WLStrategyBase
        {
            private WLTradeIntent? _next;
            private readonly List<(Symbol Symbol, WLTradeIntent Intent)> _signals = new();
            private bool _queued;
            private FakeOrderProcessor _processor;

            public Symbol Symbol { get; private set; }

            public void InitializeAlgorithm(decimal cash, int expiryBars = 1, WLPortfolioRules? rules = null)
            {
                SetStartDate(2013, 10, 7);
                SetEndDate(2013, 10, 7);
                SubscriptionManager.SetDataManager(new DataManagerStub(this));
                SetCash(cash);
                SetLiveMode(false);
                SetFinishedWarmingUp();
                Symbol = AddEquity("SPY", Resolution.Minute).Symbol;
                Securities[Symbol].SetFeeModel(new ConstantFeeModel(0));
                _processor = new FakeOrderProcessor { TransactionManager = Transactions };
                Transactions.SetOrderProcessor(_processor);
                EnableWLTransactions(new WLTransactionOptions(
                    rules ?? new WLPortfolioRules(StartingCapital: cash, MarginFactor: 1m),
                    EntryExpiryBars: expiryBars));
            }

            public Symbol AddSymbol(string ticker)
            {
                var symbol = AddEquity(ticker, Resolution.Minute).Symbol;
                Securities[symbol].SetFeeModel(new ConstantFeeModel(0));
                return symbol;
            }

            public void SetNextIntent(WLTradeIntent intent)
            {
                _next = intent;
                _queued = false;
            }

            public void SetSignals(params (Symbol Symbol, WLTradeIntent Intent)[] signals)
            {
                _next = null;
                _signals.Clear();
                _signals.AddRange(signals);
                _queued = false;
            }

            public WLIntentState Intent(long id)
            {
                return GetWLIntent(new WLIntentId(id));
            }

            public bool Cancel(WLIntentId id)
            {
                return CancelWLIntent(id);
            }

            public decimal AdmissionRemaining(long id)
            {
                return WlRemainingQuantity(new WLIntentId(id));
            }

            public decimal AdmissionReserved => WlReservedExposure;

            /// <summary>
            /// Forced inline Canceled delivery, not engine evidence: the real handler emits
            /// CancelPending on ticket.Cancel and drains Canceled after OnData. Other tests
            /// cover that order with a real engine run.
            /// </summary>
            public void EmitCanceledEventInlineOnTicketCancel()
            {
                var processor = new HookOrderProcessor(_processor);
                processor.Canceled = ticket => OnOrderEvent(new OrderEvent(
                    ticket.OrderId, ticket.Symbol, UtcTime, OrderStatus.Canceled,
                    OrderDirection.Sell, 0m, 0m, OrderFee.Zero));
                Transactions.SetOrderProcessor(processor);
            }

            /// <summary>
            /// Forced inline Canceled delivery on the deferred cancel, together with a submit
            /// callback: the promoted entry is already Canceled when the submit call returns.
            /// </summary>
            public void EmitSubmitAndCancelInline(Action<OrderTicket> submitted)
            {
                var processor = new HookOrderProcessor(_processor)
                {
                    Submitted = submitted,
                    Canceled = ticket => OnOrderEvent(new OrderEvent(
                        ticket.OrderId, ticket.Symbol, UtcTime, OrderStatus.Canceled,
                        OrderDirection.Sell, 0m, 0m, OrderFee.Zero))
                };
                Transactions.SetOrderProcessor(processor);
            }

            public void EmitEventOnSubmit(Action<OrderTicket> submitted, bool modelEngineSubmission = false)
            {
                var processor = new HookOrderProcessor(_processor)
                {
                    Submitted = submitted,
                    ModelEngineSubmission = modelEngineSubmission
                };
                Transactions.SetOrderProcessor(processor);
            }

            public void EmitBeforeSubmit(Action<SubmitOrderRequest> before)
            {
                Transactions.SetOrderProcessor(new HookOrderProcessor(_processor) { BeforeSubmit = before });
            }

            public void OnBar(DateTime time, decimal price)
            {
                OnData(MakeSlice(Bar(Symbol, time, price)));
            }

            public void OnFillForwardBar(DateTime time, decimal price)
            {
                OnData(MakeSlice(Bar(Symbol, time, price, fillForward: true)));
            }

            public void OnBars(params TradeBar[] bars)
            {
                OnData(MakeSlice(bars));
            }

            public void OnFillForwardBars(params TradeBar[] bars)
            {
                OnData(MakeSlice(bars.Select(bar => (TradeBar)bar.Clone(true)).ToArray()));
            }

            public void Opening(DateTime time, decimal price)
            {
                AfterOpeningScan(MakeSlice(Bar(Symbol, time, price)));
            }

            public void OpeningBars(params TradeBar[] bars)
            {
                AfterOpeningScan(MakeSlice(bars));
            }

            public int OrdersCount => Transactions.GetOrderTickets().Count();

            public FakeOrderProcessor Processor => _processor;

            public OrderTicket? TicketFor(string tag)
            {
                return Transactions.GetOrderTickets().FirstOrDefault(ticket => ticket.SubmitRequest?.Tag == tag);
            }

            public static TradeBar Bar(Symbol symbol, DateTime start, decimal price, bool fillForward = false)
            {
                return Bar(symbol, start, price, price, price, price, fillForward);
            }

            public static TradeBar Bar(Symbol symbol, DateTime start, decimal open, decimal high, decimal low, decimal close, bool fillForward = false)
            {
                var bar = new TradeBar(start, symbol, open, high, low, close, 1000, TimeSpan.FromMinutes(1));
                return fillForward ? (TradeBar)bar.Clone(true) : bar;
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void PostExecute(DateTime time, List<BarHistory> bars)
            {
                if (_queued || _signals.Count == 0)
                {
                    return;
                }

                _queued = true;
                foreach (var signal in _signals)
                {
                    QueueWLTrade(bars.First(history => history.Symbol == signal.Symbol), signal.Intent);
                }
            }

            protected override void Execute(BarHistory bars, int idx)
            {
                if (_queued || _next is not WLTradeIntent intent)
                {
                    return;
                }

                _queued = true;
                LastQueued = QueueWLTrade(bars, intent);
            }

            public WLIntentId? LastQueued { get; private set; }

            public Symbol AddFutureSymbol(BuyingPowerModel margin)
            {
                var future = AddFutureContract(
                    QuantConnect.Symbol.CreateFuture(Futures.Indices.SP500EMini, Market.CME, new DateTime(2013, 12, 20)),
                    Resolution.Minute);
                future.SetFeeModel(new ConstantFeeModel(0));
                future.SetBuyingPowerModel(margin);
                return future.Symbol;
            }

            /// <summary>
            /// Unreserved exit capacity for the probe symbol, measured behaviourally: a market exit
            /// asking for far more than any holding is clipped to what the ledger leaves free.
            /// The probe is then canceled and acknowledged, so it gives its row back.
            /// </summary>
            public decimal ExitCapacity(DateTime time, decimal price = 100m)
            {
                var tag = $"capacity-probe-{time:HHmm}";
                SetNextIntent(new WLTradeIntent(WLIntentSide.Exit, TransactionType.Sell, OrderType.Market, 1_000_000m, Tag: tag));
                OnBar(time, price);
                var id = LastQueued!.Value;
                if (Intent(id.Value).Status == WLIntentStatus.Invalid)
                {
                    // Clipped to zero: every held share is reserved.
                    return 0m;
                }

                Opening(time.AddMinutes(1), price);
                var ticket = TicketFor(tag)!;
                Assert.IsTrue(Cancel(id));
                AcknowledgeCancel(ticket);
                return -ticket.Quantity;
            }

            /// <summary>Lean's acknowledgment: the order closes as Canceled, then the callback runs.</summary>
            public void AcknowledgeCancel(OrderTicket ticket)
            {
                var order = QuantConnect.Orders.Order.CreateOrder(ticket.SubmitRequest);
                order.Status = OrderStatus.Canceled;
                ticket.SetOrder(order);
                var canceled = new OrderEvent(ticket.OrderId, ticket.Symbol, UtcTime, OrderStatus.Canceled,
                    ticket.Quantity < 0m ? OrderDirection.Sell : OrderDirection.Buy, 0m, 0m, OrderFee.Zero);
                ticket.AddOrderEvent(canceled);
                OnOrderEvent(canceled);
            }

            /// <summary>Books a fill on the ticket as the engine does, then delivers the callback.</summary>
            public OrderEvent BookFill(OrderTicket ticket, decimal fillQuantity, OrderStatus status = OrderStatus.PartiallyFilled)
            {
                if (ticket.Status == OrderStatus.New)
                {
                    var order = QuantConnect.Orders.Order.CreateOrder(ticket.SubmitRequest);
                    order.Status = OrderStatus.Submitted;
                    ticket.SetOrder(order);
                }

                var fill = new OrderEvent(ticket.OrderId, ticket.Symbol, UtcTime, status,
                    fillQuantity < 0m ? OrderDirection.Sell : OrderDirection.Buy, 100m, fillQuantity, OrderFee.Zero);
                ticket.AddOrderEvent(fill);
                OnOrderEvent(fill);
                return fill;
            }

            // Lean delivers a slice at the bars' EndTime; the algorithm clock is the bar end,
            // not its start. This matters to same-bar expiry and next-open guards.
            private Slice MakeSlice(params TradeBar[] bars)
            {
                var time = bars.Max(bar => bar.EndTime);
                var utc = time.ConvertToUtc(TimeZones.NewYork);
                SetDateTime(utc);
                var slice = new Slice(time, bars.Cast<BaseData>().ToArray(), utc);
                SetCurrentSlice(slice);
                foreach (var bar in bars)
                {
                    Securities[bar.Symbol].SetMarketPrice(bar);
                }

                return slice;
            }
        }

        /// <summary>Forces callback delivery from inside the fake order processor.</summary>
        private sealed class HookOrderProcessor : IOrderProcessor
        {
            private readonly IOrderProcessor _inner;

            public Action<OrderTicket>? Submitted { get; set; }
            public Action<OrderTicket>? Canceled { get; set; }
            public Action<SubmitOrderRequest>? BeforeSubmit { get; set; }
            // The real handler publishes the order and sets the ticket to Submitted before
            // brokerage callbacks, and refuses to cancel a still-New order. Mirror that order
            // of operations instead of letting the fake accept a cancel on a New ticket.
            public bool ModelEngineSubmission { get; set; }

            public HookOrderProcessor(IOrderProcessor inner)
            {
                _inner = inner;
            }

            public int OrdersCount => _inner.OrdersCount;

            public Order GetOrderById(int orderId) => _inner.GetOrderById(orderId);

            public List<Order> GetOrdersByBrokerageId(string brokerageId) => _inner.GetOrdersByBrokerageId(brokerageId);

            public IEnumerable<OrderTicket> GetOrderTickets(Func<OrderTicket, bool> filter = null) => _inner.GetOrderTickets(filter);

            public IEnumerable<OrderTicket> GetOpenOrderTickets(Func<OrderTicket, bool> filter = null) => _inner.GetOpenOrderTickets(filter);

            public OrderTicket GetOrderTicket(int orderId) => _inner.GetOrderTicket(orderId);

            public IEnumerable<Order> GetOrders(Func<Order, bool> filter = null) => _inner.GetOrders(filter);

            public List<Order> GetOpenOrders(Func<Order, bool> filter = null) => _inner.GetOpenOrders(filter);

            public ProjectedHoldings GetProjectedHoldings(Security security) => _inner.GetProjectedHoldings(security);

            public OrderTicket Process(OrderRequest request)
            {
                if (request.OrderRequestType == OrderRequestType.Submit)
                {
                    BeforeSubmit?.Invoke((SubmitOrderRequest)request);
                }

                var ticket = _inner.Process(request);
                if (request.OrderRequestType == OrderRequestType.Submit)
                {
                    if (ModelEngineSubmission && ticket.Status == OrderStatus.New)
                    {
                        var order = Order.CreateOrder(ticket.SubmitRequest);
                        order.Status = OrderStatus.Submitted;
                        (_inner as FakeOrderProcessor)?.AddOrder(order);
                        ticket.SetOrder(order);
                    }

                    Submitted?.Invoke(ticket);
                }
                else if (request.OrderRequestType == OrderRequestType.Cancel)
                {
                    if (ModelEngineSubmission && ticket.Status == OrderStatus.New
                        && ticket.CancelRequest != null)
                    {
                        ticket.CancelRequest.SetResponse(OrderResponse.Error(ticket.CancelRequest,
                            OrderResponseErrorCode.BrokerageFailedToCancelOrder, "New orders cannot be canceled."));
                    }

                    Canceled?.Invoke(ticket);
                }

                return ticket;
            }
        }

        [Test]
        public void Fix5_ReplayedEntryPartialLargerThanRemainderDoesNotFaultTheAlgorithm()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(2000m, expiryBars: 0);

            // Real host: BacktestingBrokerage/BacktestingTransactionHandler submit the entry, and
            // the fill plus its replay arrive through the same OrderTicket and algorithm callback
            // the handler uses.
            using var brokerage = new BacktestingBrokerage(algorithm);
            var handler = new BacktestingTransactionHandler();
            handler.Initialize(algorithm, brokerage, new BacktestingResultHandler());
            algorithm.Transactions.SetOrderProcessor(handler);
            try
            {
                algorithm.SetNextIntent(new WLTradeIntent(
                    WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 10m,
                    LimitPrice: 100m, Tag: "fix5-replayed-entry"));
                algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
                algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
                var ticket = algorithm.TicketFor("fix5-replayed-entry")!;
                algorithm.BookFill(ticket, 4m);
                Assert.AreEqual(WLIntentStatus.Partial, algorithm.Intent(1).Status);
                Assert.AreEqual(6m, algorithm.AdmissionRemaining(1), "a partial of 4 leaves 6 reserved");

                // A replayed or out-of-order event can carry more than the admission row still
                // holds. Delivered through the ticket, the cumulative fill (14) overshoots the
                // 10-share reservation: book the remainder, do not fault the algorithm.
                var replay = new OrderEvent(ticket.OrderId, algorithm.Symbol, algorithm.UtcTime,
                    OrderStatus.PartiallyFilled, OrderDirection.Buy, 100m, 10m, OrderFee.Zero);
                ticket.AddOrderEvent(replay);
                Assert.DoesNotThrow(() => algorithm.OnOrderEvent(replay));
                Assert.AreEqual(14m, ticket.QuantityFilled, "the ticket booked the overshoot");
                Assert.AreEqual(WLIntentStatus.Partial, algorithm.Intent(1).Status);
                Assert.AreEqual(0m, algorithm.AdmissionRemaining(1),
                    "the overshoot consumes the remainder instead of dropping the whole delta");
                Assert.AreEqual(0m, algorithm.AdmissionReserved, "the admission row is gone");
            }
            finally
            {
                handler.Exit();
            }
        }

        [Test]
        public void Fix5_PromotedEntryCanceledDuringSubmitLeavesTheSignalSlotFree()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0, rules: new WLPortfolioRules(
                StartingCapital: 1000m, MarginFactor: 1m, MaxSignalsPerBar: 1));
            var spy = algorithm.Symbol;
            var ibm = algorithm.AddSymbol("IBM");

            // The Submitted callback asks for a cancel while the submit is in flight; the
            // deferred request is drained after binding and acknowledged inline, so the promoted
            // entry is already Canceled when dispatch reads the submit result. Forced inline
            // delivery: the real handler's CancelPending/Canceled order is the Fix6 test.
            var cancelRequested = false;
            algorithm.EmitSubmitAndCancelInline(ticket =>
            {
                if (ticket.SubmitRequest?.Tag == "fix5-cancel-promoted")
                {
                    cancelRequested = algorithm.Cancel(new WLIntentId(1));
                }
            });
            algorithm.SetSignals(
                (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 1m,
                    LimitPrice: 50m, Weight: 10m, Tag: "fix5-cancel-promoted")),
                (ibm, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 1m,
                    LimitPrice: 50m, Weight: 1m, Tag: "fix5-keeps-slot")));
            algorithm.OnFillForwardBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 31, 0), 100m, fillForward: true),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 31, 0), 100m, fillForward: true));
            algorithm.OpeningBars(
                ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 100m),
                ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 32, 0), 100m));

            Assert.IsTrue(cancelRequested, "the deferred cancel was requested");
            Assert.AreEqual(WLIntentStatus.Canceled, algorithm.Intent(1).Status,
                "the deferred cancel is acknowledged before the submit call returns");
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(2).Status,
                "a promoted entry canceled during submit must not take the signal slot");
            Assert.IsNotNull(algorithm.TicketFor("fix5-keeps-slot"));
        }

        [Test]
        public void Fix6_PendingCancelDuringSubmitKeepsTheSignalSlot()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(1000m, expiryBars: 0, rules: new WLPortfolioRules(
                StartingCapital: 1000m, MarginFactor: 1m, MaxSignalsPerBar: 1));
            var spy = algorithm.Symbol;
            var ibm = algorithm.AddSymbol("IBM");

            // Real handler: the Submitted callback asks for a cancel while the submit is in
            // flight. The deferred request is drained after binding and only queued, so no pump
            // runs inside this dispatch and the ticket is still CancelPending when dispatch
            // moves on, exactly the transient state a backtest time step produces.
            using var brokerage = new BacktestingBrokerage(algorithm);
            var handler = new BacktestingTransactionHandler();
            handler.Initialize(algorithm, brokerage, new BacktestingResultHandler());
            algorithm.Transactions.SetOrderProcessor(handler);
            var cancelRequested = false;
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var submitted in events.Where(e => e.Status == OrderStatus.Submitted))
                {
                    var parent = handler.GetOrderTicket(submitted.OrderId);
                    if (parent?.SubmitRequest?.Tag != "fix6-pending-cancel")
                    {
                        continue;
                    }

                    cancelRequested = algorithm.Cancel(new WLIntentId(1));
                }
            };
            try
            {
                algorithm.SetSignals(
                    (spy, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 1m,
                        LimitPrice: 50m, Weight: 10m, Tag: "fix6-pending-cancel")),
                    (ibm, new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 1m,
                        LimitPrice: 50m, Weight: 1m, Tag: "fix6-keeps-slot")));
                algorithm.OnFillForwardBars(
                    ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 31, 0), 100m, fillForward: true),
                    ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 31, 0), 100m, fillForward: true));
                algorithm.OpeningBars(
                    ReservationProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 100m),
                    ReservationProbe.Bar(ibm, new DateTime(2013, 10, 7, 9, 32, 0), 100m));

                Assert.IsTrue(cancelRequested, "the deferred cancel was requested");
                // The second promoted entry must not be submitted in this dispatch. Pre-fix it is:
                // its own submission wait pumps the queued cancel, so the first ticket is already
                // Canceled by the time dispatch moves on and the slot looks free.
                Assert.IsNull(algorithm.TicketFor("fix6-keeps-slot"),
                    "a promoted entry whose cancel is only pending keeps the bar's only signal slot");
                Assert.AreEqual(WLIntentStatus.Invalid, algorithm.Intent(2).Status);
                Assert.AreEqual(WLAdmissionReason.MaxSignals, algorithm.Intent(2).AdmissionReason);
                Assert.AreEqual(OrderStatus.CancelPending, algorithm.TicketFor("fix6-pending-cancel")!.Status,
                    "the promoted order is still working: Lean has only accepted the cancel");
                Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
                Assert.IsTrue(algorithm.Intent(1).CancelPending);

                // The acknowledgment lands on the next pump; the slot decision is not revisited.
                handler.ProcessSynchronousEvents();
                Assert.AreEqual(WLIntentStatus.Canceled, algorithm.Intent(1).Status);
                Assert.IsNull(algorithm.TicketFor("fix6-keeps-slot"));
            }
            finally
            {
                handler.Exit();
            }
        }

        [Test]
        public void Fix7_ReplayedEntryPartialThatStillFitsIsBookedOnce()
        {
            var algorithm = new ReservationProbe();
            algorithm.InitializeAlgorithm(2000m, expiryBars: 0);
            var spy = algorithm.Symbol;

            // Real host: BacktestingBrokerage/BacktestingTransactionHandler submit the entry, and
            // the partial plus its replay arrive through the same OrderTicket and algorithm
            // callback the handler uses.
            using var brokerage = new BacktestingBrokerage(algorithm);
            var handler = new BacktestingTransactionHandler();
            handler.Initialize(algorithm, brokerage, new BacktestingResultHandler());
            algorithm.Transactions.SetOrderProcessor(handler);
            try
            {
                algorithm.SetNextIntent(new WLTradeIntent(
                    WLIntentSide.Entry, TransactionType.Buy, OrderType.Limit, 10m,
                    LimitPrice: 100m, Tag: "fix7-replayed-entry"));
                algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
                algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
                var ticket = algorithm.TicketFor("fix7-replayed-entry")!;
                Assert.AreEqual(10m, algorithm.AdmissionRemaining(1), "the whole entry is reserved");

                var partial = new OrderEvent(ticket.OrderId, ticket.Symbol, algorithm.UtcTime,
                    OrderStatus.PartiallyFilled, OrderDirection.Buy, 100m, 4m, OrderFee.Zero);
                ticket.AddOrderEvent(partial);
                algorithm.OnOrderEvent(partial);
                Assert.AreEqual(6m, algorithm.AdmissionRemaining(1), "a partial of 4 leaves 6 reserved");

                // The same increment delivered again still fits the remainder (4 <= 6). Booking the
                // ticket's cumulative total is what makes the replay a no-op.
                algorithm.OnOrderEvent(partial);
                Assert.AreEqual(4m, ticket.QuantityFilled, "the ticket is still filled 4");
                Assert.AreEqual(6m, algorithm.AdmissionRemaining(1),
                    "a replayed increment must not shrink the reservation a second time");
                Assert.AreEqual(600m, algorithm.AdmissionReserved, "the admission row did not shrink");

                var next = new OrderEvent(ticket.OrderId, ticket.Symbol, algorithm.UtcTime,
                    OrderStatus.PartiallyFilled, OrderDirection.Buy, 100m, 3m, OrderFee.Zero);
                ticket.AddOrderEvent(next);
                algorithm.OnOrderEvent(next);
                Assert.AreEqual(7m, ticket.QuantityFilled);
                Assert.AreEqual(3m, algorithm.AdmissionRemaining(1), "the further partial of 3 books once");
                Assert.AreEqual(300m, algorithm.AdmissionReserved, "one booking for the new increment");
            }
            finally
            {
                handler.Exit();
            }
        }
    }
}