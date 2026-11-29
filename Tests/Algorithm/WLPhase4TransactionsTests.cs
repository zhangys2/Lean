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
            // BacktestingBrokerage publishes Canceled synchronously from ticket.Cancel, while
            // CancelWLIntent still holds the pre-cancel snapshot. Reproduce that call order.
            algorithm.EmitCanceledEventOnTicketCancel();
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
            var signalEnd = new DateTime(2013, 10, 7, 9, 32, 0);
            algorithm.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                Tag: "deferred", DeferredSliceId: signalEnd.AddMinutes(1).Ticks));
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 31, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Queued, algorithm.Intent(1).Status);

            // The first dispatch is on 09:32's bar; the deferral targets the following slice.
            algorithm.Opening(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.IsNull(algorithm.TicketFor("deferred"), "the deferred order must skip this dispatch");
            algorithm.OnBar(new DateTime(2013, 10, 7, 9, 32, 0), 100m);
            Assert.IsNull(algorithm.TicketFor("deferred"));

            algorithm.Opening(new DateTime(2013, 10, 7, 9, 33, 0), 100m);
            Assert.AreEqual(WLIntentStatus.Submitted, algorithm.Intent(1).Status);
            Assert.IsNotNull(algorithm.TicketFor("deferred"));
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

            public void EmitCanceledEventOnTicketCancel()
            {
                var processor = new CancelEventProcessor(_processor);
                processor.Canceled = ticket => OnOrderEvent(new OrderEvent(
                    ticket.OrderId, ticket.Symbol, UtcTime, OrderStatus.Canceled,
                    OrderDirection.Sell, 0m, 0m, OrderFee.Zero));
                Transactions.SetOrderProcessor(processor);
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
                QueueWLTrade(bars, intent);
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

        /// <summary>Delivers a brokerage-style Canceled event from inside ticket.Cancel.</summary>
        private sealed class CancelEventProcessor : IOrderProcessor
        {
            private readonly IOrderProcessor _inner;

            public Action<OrderTicket>? Canceled { get; set; }

            public CancelEventProcessor(IOrderProcessor inner)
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
                var ticket = _inner.Process(request);
                if (request.OrderRequestType == OrderRequestType.Cancel)
                {
                    Canceled?.Invoke(ticket);
                }

                return ticket;
            }
        }
    }
}