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
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Brokerages;
using QuantConnect.Interfaces;
using QuantConnect.Tests.Engine.DataFeeds;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
    public class WLPhase4PortfolioTests
    {
        private static readonly Symbol Spy = Symbol.Create("SPY", SecurityType.Equity, Market.USA);
        private static readonly Symbol Aapl = Symbol.Create("AAPL", SecurityType.Equity, Market.USA);
        private static readonly IReadOnlyList<Symbol> NoHoldings = Array.Empty<Symbol>();

        [Test]
        public void HandCheck_ThousandEquityAndSixHundredCommitted()
        {
            var tight = new WLPortfolioAdmission(new WLPortfolioRules(MarginFactor: 1m));
            var rejected = tight.Evaluate(Entry(1, Spy, 500m, equity: 1000m, filled: 600m));
            Assert.IsFalse(rejected.Admitted);
            Assert.AreEqual(WLAdmissionReason.BuyingPower, rejected.Reason);
            Assert.IsTrue(rejected.IsNsf);
            Assert.AreEqual(1, tight.NsfCount);

            var wide = new WLPortfolioAdmission(new WLPortfolioRules(MarginFactor: 1.2m));
            var admitted = wide.Evaluate(Entry(1, Spy, 500m, equity: 1000m, filled: 600m));
            Assert.IsTrue(admitted.Admitted);
            Assert.AreEqual(WLAdmissionReason.Admitted, admitted.Reason);
            Assert.IsFalse(admitted.IsNsf);
            Assert.AreEqual(500m, wide.ReservedExposure);
        }

        [Test]
        public void FeeEstimateCanExhaustRemainingCapacity()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(MarginFactor: 1.2m));
            var rejected = admission.Evaluate(Entry(1, Spy, 500m, equity: 1000m, filled: 600m, fee: 101m));
            Assert.AreEqual(WLAdmissionReason.BuyingPower, rejected.Reason);
            Assert.AreEqual(0m, admission.ReservedExposure);
        }

        [Test]
        public void ExecutablePriceRejectionKeepsTheLiveReservationAndRecordsTheFullRemainder()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(RetainNsf: true));
            var signal = Entry(1, Spy, 300m, equity: 1000m, quantity: 5m, phase: WLAdmissionPhase.Signal);
            Assert.IsTrue(admission.Evaluate(signal).Admitted);

            var execution = Entry(1, Spy, 360m, equity: 300m, quantity: 5m) with { SliceId = 2 };
            var result = admission.Evaluate(execution);

            Assert.AreEqual(new WLAdmissionDecision(false, WLAdmissionReason.BuyingPower, true), result);
            Assert.AreEqual(300m, admission.ReservedExposure);
            Assert.AreEqual(1, admission.NsfCount);
            Assert.AreEqual(1L, admission.OpenNsf(Spy).Single().IntentId);
            Assert.AreEqual(5m, admission.OpenNsf(Spy).Single().Quantity);
            Assert.AreEqual(300m, admission.OpenNsf(Spy).Single().AccountCurrencyExposure);
        }

        [TestCase(30, WLAdmissionReason.Admitted, 450)]
        [TestCase(31, WLAdmissionReason.BuyingPower, 500)]
        public void RepricingCreditsOnlyTheCandidatesOwnReservation(
            int fee, WLAdmissionReason expected, int totalReserved)
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules());
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 300m, equity: 1000m)).Admitted);
            Assert.IsTrue(admission.Evaluate(Entry(2, Aapl, 200m, equity: 1000m)).Admitted);

            var result = admission.Evaluate(Entry(1, Spy, 220m, equity: 450m, fee: fee));

            Assert.AreEqual(expected, result.Reason);
            Assert.AreEqual(totalReserved, admission.ReservedExposure);
        }

        [Test]
        public void ExecutablePartialFillMustLeaveCapacityForItsUnfilledRemainder()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules());
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 1000m, equity: 1000m, quantity: 10m)).Admitted);
            var partial = Entry(1, Spy, 120m, equity: 1020m, quantity: 1m);
            Assert.IsTrue(admission.Evaluate(partial).Admitted);
            admission.NotePartialFill(1, 1m);
            Assert.AreEqual(900m, admission.ReservedExposure);

            var tooExpensive = Entry(1, Spy, 101m, equity: 1020m, filled: 120m, quantity: 1m);
            Assert.AreEqual(WLAdmissionReason.BuyingPower, admission.Evaluate(tooExpensive).Reason);
            Assert.AreEqual(900m, admission.ReservedExposure);
        }

        [Test]
        public void ReservationsConsumePartialFillsAndReleaseTheRemainder()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules());
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 1000m, equity: 1000m, quantity: 10m)).Admitted);

            var blocked = admission.Evaluate(Entry(2, Aapl, 1m, equity: 1000m));
            Assert.AreEqual(WLAdmissionReason.BuyingPower, blocked.Reason);

            admission.NotePartialFill(1, 4m);
            Assert.AreEqual(600m, admission.ReservedExposure);
            var stillBlocked = admission.Evaluate(Entry(2, Aapl, 1m, equity: 1000m, filled: 400m));
            Assert.IsTrue(stillBlocked.IsNsf);
            Assert.AreEqual(1, admission.NsfCount);

            admission.Release(1);
            Assert.AreEqual(0m, admission.ReservedExposure);
            Assert.IsTrue(admission.Evaluate(Entry(3, Aapl, 400m, equity: 1000m, filled: 400m)).Admitted);
        }

        [Test]
        public void CancelInvalidExpiryAndBrokerVetoAreNotNsf()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules());
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 100m, equity: 1000m)).Admitted);

            var canceled = admission.Evaluate(Entry(1, Spy, 100m, equity: 1000m, gate: WLAdmissionGate.Canceled));
            Assert.AreEqual(WLAdmissionReason.Canceled, canceled.Reason);
            Assert.IsFalse(canceled.IsNsf);
            Assert.AreEqual(0m, admission.ReservedExposure);

            var invalid = admission.Evaluate(Entry(2, Spy, 100m, equity: 1000m, gate: WLAdmissionGate.Invalid));
            var expired = admission.Evaluate(Entry(3, Spy, 100m, equity: 1000m, gate: WLAdmissionGate.Expired));
            var veto = admission.Evaluate(Entry(4, Spy, 5000m, equity: 1000m, nativeVeto: true));
            Assert.AreEqual(WLAdmissionReason.Invalid, invalid.Reason);
            Assert.AreEqual(WLAdmissionReason.Expired, expired.Reason);
            Assert.AreEqual(WLAdmissionReason.BrokerVeto, veto.Reason);
            Assert.IsFalse(veto.IsNsf);
            Assert.AreEqual(0, admission.NsfCount);
            Assert.IsEmpty(admission.OpenNsf(Spy));
        }

        [Test]
        public void MaxOpenCountsHoldingsAndPendingEntriesButNotSameDirectionAdds()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(MaxOpenPositions: 1));
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 100m, equity: 1000m)).Admitted);

            var secondSymbol = admission.Evaluate(Entry(2, Aapl, 100m, equity: 1000m));
            Assert.AreEqual(WLAdmissionReason.MaxOpen, secondSymbol.Reason);
            Assert.IsTrue(secondSymbol.IsNsf);
            Assert.AreEqual(1, admission.NsfCount);

            var add = admission.Evaluate(Entry(3, Spy, 50m, equity: 1000m, holdings: new[] { Spy }));
            Assert.IsTrue(add.Admitted);
            Assert.AreEqual(150m, admission.ReservedExposure);

            admission.Release(1);
            admission.Release(3);
            var afterFlat = admission.Evaluate(Entry(4, Aapl, 100m, equity: 1000m));
            Assert.IsTrue(afterFlat.Admitted);
        }

        [Test]
        public void SignalAndEntryThrottlesAreNotNsfAndExitsDoNotConsumeThem()
        {
            var signals = new WLPortfolioAdmission(new WLPortfolioRules(MaxSignalsPerBar: 1));
            Assert.IsTrue(signals.Evaluate(Entry(1, Spy, 10m, equity: 1000m, phase: WLAdmissionPhase.Signal)).Admitted);
            var throttled = signals.Evaluate(Entry(2, Aapl, 10m, equity: 1000m, phase: WLAdmissionPhase.Signal));
            Assert.AreEqual(WLAdmissionReason.MaxSignals, throttled.Reason);
            Assert.IsFalse(throttled.IsNsf);
            Assert.AreEqual(0, signals.NsfCount);
            Assert.AreEqual(0m, signals.ReservedExposure - 10m);

            var entries = new WLPortfolioAdmission(new WLPortfolioRules(MaxEntriesPerBar: 1));
            Assert.IsTrue(entries.Evaluate(Entry(1, Spy, 10m, equity: 1000m)).Admitted);
            var exit = entries.Evaluate(Entry(9, Spy, 10m, equity: 1000m, gate: WLAdmissionGate.Exit));
            Assert.IsTrue(exit.Admitted);
            var blocked = entries.Evaluate(Entry(2, Aapl, 10m, equity: 1000m));
            Assert.AreEqual(WLAdmissionReason.MaxEntries, blocked.Reason);
            Assert.IsFalse(blocked.IsNsf);
        }

        [Test]
        public void AnEmittedSignalRejectedForBuyingPowerStillConsumesTheSliceCap()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(MaxSignalsPerBar: 1));
            var first = Entry(1, Spy, 1200m, equity: 1000m, quantity: 5m, phase: WLAdmissionPhase.Signal);
            var second = Entry(2, Aapl, 100m, equity: 1000m, quantity: 5m, phase: WLAdmissionPhase.Signal);

            Assert.AreEqual(WLAdmissionReason.BuyingPower, admission.Evaluate(first).Reason);
            Assert.AreEqual(WLAdmissionReason.BuyingPower, admission.Evaluate(first).Reason);
            Assert.AreEqual(new WLAdmissionDecision(false, WLAdmissionReason.MaxSignals, false), admission.Evaluate(second));
            Assert.AreEqual(0m, admission.ReservedExposure);
            Assert.AreEqual(1, admission.NsfCount);
            Assert.IsTrue(admission.Evaluate(second with { SliceId = 2 }).Admitted);
        }

        [Test]
        public void NsfIsCountedOnceAndRetentionDoesNotChangeTheOpenListUnlessEnabled()
        {
            var forgotten = new WLPortfolioAdmission(new WLPortfolioRules(RetainNsf: false));
            forgotten.Evaluate(Entry(7, Spy, 500m, equity: 100m));
            forgotten.Evaluate(Entry(7, Spy, 500m, equity: 100m));
            Assert.AreEqual(1, forgotten.NsfCount);
            Assert.IsEmpty(forgotten.OpenNsf(Spy));
            Assert.IsFalse(forgotten.CloseNsf(7));

            var retained = new WLPortfolioAdmission(new WLPortfolioRules(RetainNsf: true, MaxOpenPositions: 1));
            retained.Evaluate(Entry(7, Spy, 500m, equity: 100m));
            Assert.AreEqual(1, retained.NsfCount);
            Assert.IsTrue(retained.HasRetainedNsf(Spy));
            Assert.AreEqual(WLAdmissionReason.BuyingPower, retained.OpenNsf(Spy)[0].Reason);
            Assert.IsTrue(retained.Evaluate(Entry(8, Aapl, 10m, equity: 1000m)).Admitted);
            Assert.IsTrue(retained.CloseNsf(7));
            Assert.IsFalse(retained.HasRetainedNsf(Spy));
            Assert.AreEqual(1, retained.NsfCount);
            Assert.IsEmpty(retained.OpenNsf(Spy));
        }

        [Test]
        public void RepeatedNsfIntentDoesNotOpenTwoHypotheticals()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(RetainNsf: true));
            admission.Evaluate(Entry(4, Spy, 50m, equity: 10m));
            admission.Evaluate(Entry(4, Spy, 50m, equity: 10m));
            Assert.AreEqual(1, admission.OpenNsf(Spy).Count);
            Assert.AreEqual(1, admission.NsfCount);
        }

        [Test]
        public void ValidateRejectsNegativeCapitalLowFactorAndNegativeCaps()
        {
            Assert.DoesNotThrow(() => new WLPortfolioRules(StartingCapital: 0m, MarginFactor: 1m).Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new WLPortfolioRules(StartingCapital: -1m).Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new WLPortfolioRules(MarginFactor: 0.5m).Validate());
            Assert.AreEqual("MaxOpenPositions", Assert.Throws<ArgumentOutOfRangeException>(
                () => new WLPortfolioRules(MaxOpenPositions: -1).Validate()).ParamName);
            Assert.AreEqual("MaxSignalsPerBar", Assert.Throws<ArgumentOutOfRangeException>(
                () => new WLPortfolioRules(MaxSignalsPerBar: -1).Validate()).ParamName);
            Assert.AreEqual("MaxEntriesPerBar", Assert.Throws<ArgumentOutOfRangeException>(
                () => new WLPortfolioRules(MaxEntriesPerBar: -1).Validate()).ParamName);
        }

        [Test]
        public void NextOpenMarkUsesAnEligibleOpenAndRejectsTheBarClose()
        {
            Assert.AreEqual(60m, WLPortfolioMarks.Select(50m, 60m, nextOpen: true));
            Assert.AreEqual(50m, WLPortfolioMarks.Select(50m, null, nextOpen: false));
            Assert.Throws<ArgumentException>(() => WLPortfolioMarks.Select(50m, null, nextOpen: true));
        }

        [Test]
        public void RestoredEntriesCountTowardMaxEntriesOnTheExecutionSlice()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(MaxEntriesPerBar: 1));
            admission.RestorePending(new[]
            {
                new WLPendingOrder(1, Spy, PositionType.Long, 1m, 100m),
                new WLPendingOrder(2, Aapl, PositionType.Long, 1m, 100m)
            });

            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 100m, equity: 10000m)).Admitted);
            var blocked = admission.Evaluate(Entry(2, Aapl, 100m, equity: 10000m));
            Assert.AreEqual(WLAdmissionReason.MaxEntries, blocked.Reason);
            Assert.IsFalse(blocked.IsNsf);
            // Both restored orders stay reserved: a throttle rejection cannot unbook a live order.
            Assert.AreEqual(200m, admission.ReservedExposure);
        }

        [Test]
        public void PendingLeanOrdersOccupyASlotUntilReleased()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(MaxOpenPositions: 1));
            admission.RestorePending(new[]
            {
                new WLPendingOrder(1, Spy, PositionType.Long, 1m, 100m)
            });
            var rejected = admission.Evaluate(Entry(2, Aapl, 10m, equity: 1000m));
            Assert.AreEqual(WLAdmissionReason.MaxOpen, rejected.Reason);
            admission.NotePartialFill(1, 1m);
            Assert.AreEqual(0m, admission.ReservedExposure);
            Assert.IsTrue(admission.Evaluate(Entry(2, Aapl, 10m, equity: 1000m)).Admitted);
        }

        [Test]
        public void ApplySetsCashOnceAndLeverageOnlyForMarginEquities()
        {
            var host = new AlgorithmStub();
            var equity = host.AddEquity("SPY");
            var forex = host.AddForex("EURUSD");
            var forexLeverage = forex.Leverage;

            var admission = new WLPortfolioAdmission(new WLPortfolioRules(StartingCapital: 25000m, MarginFactor: 4m));
            admission.Apply(host);
            Assert.AreEqual(25000m, host.Portfolio.Cash);
            Assert.AreEqual(4m, equity.Leverage);
            Assert.AreEqual(forexLeverage, forex.Leverage);

            host.SetCash(40000m);
            admission.Apply(host);
            Assert.AreEqual(40000m, host.Portfolio.Cash);
            Assert.AreEqual(4m, equity.Leverage);

            var cash = new AlgorithmStub();
            cash.SetBrokerageModel(BrokerageName.Default, AccountType.Cash);
            var unchanged = cash.Portfolio.Cash;
            var cashRules = new WLPortfolioAdmission(new WLPortfolioRules(StartingCapital: 1000m, MarginFactor: 1.2m));
            Assert.Throws<InvalidOperationException>(() => cashRules.Apply(cash));
            Assert.AreEqual(unchanged, cash.Portfolio.Cash);
        }

        [Test]
        public void FailedRepriceKeepsBothLiveReservationsAndBlocksTheNextIntent()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules());
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 600m, equity: 1000m)).Admitted);
            Assert.IsTrue(admission.Evaluate(Entry(2, Aapl, 300m, equity: 1000m)).Admitted);

            // Repricing intent 1 needs 800 with only 700 left after intent 2's live reserve.
            Assert.AreEqual(WLAdmissionReason.BuyingPower, admission.Evaluate(Entry(1, Spy, 800m, equity: 1000m)).Reason);
            Assert.AreEqual(900m, admission.ReservedExposure);

            // The sibling is still judged against both reservations, not a freed book.
            Assert.IsTrue(admission.Evaluate(Entry(2, Aapl, 300m, equity: 1000m)).Admitted);
            Assert.AreEqual(900m, admission.ReservedExposure);
            Assert.AreEqual(WLAdmissionReason.BuyingPower, admission.Evaluate(Entry(3, Spy, 500m, equity: 1000m)).Reason);
            Assert.AreEqual(900m, admission.ReservedExposure);
        }

        [Test]
        public void MaxEntriesRejectionKeepsReservationAndRestorePendingPreservesTheCount()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(MaxEntriesPerBar: 1));
            var pending = new[]
            {
                new WLPendingOrder(1, Spy, PositionType.Long, 1m, 102m, 2m),
                new WLPendingOrder(2, Aapl, PositionType.Long, 1m, 100m)
            };
            admission.RestorePending(pending, sliceId: 10);

            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 100m, equity: 10000m, fee: 2m) with { SliceId = 10 }).Admitted);
            Assert.AreEqual(WLAdmissionReason.MaxEntries,
                admission.Evaluate(Entry(2, Aapl, 10m, equity: 10000m) with { SliceId = 10 }).Reason);
            Assert.AreEqual(202m, admission.ReservedExposure);

            // A second sync in the same slice must not forget that intent 1 was admitted.
            admission.RestorePending(pending, sliceId: 10);
            Assert.AreEqual(2m, admission.PendingFee(1));
            Assert.AreEqual(WLAdmissionReason.MaxEntries,
                admission.Evaluate(Entry(2, Aapl, 10m, equity: 10000m) with { SliceId = 10 }).Reason);
            Assert.AreEqual(202m, admission.ReservedExposure);

            // A terminal cancel drops the live order; a new slice resets the entry count.
            admission.Release(2);
            Assert.AreEqual(102m, admission.ReservedExposure);
            admission.RestorePending(pending, sliceId: 11);
            Assert.IsTrue(admission.Evaluate(Entry(2, Aapl, 10m, equity: 10000m) with { SliceId = 11 }).Admitted);
        }

        [Test]
        public void RepricedSliceReserveIsVisibleToTheNextSymbol()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules());
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 1000m, equity: 2000m, quantity: 10m)).Admitted);
            Assert.IsTrue(admission.Evaluate(Entry(2, Aapl, 500m, equity: 2000m)).Admitted);

            // Slice costs 250, tail keeps 900; the stored reserve must be 1150, not the old 1000.
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 250m, equity: 2000m, quantity: 1m)).Admitted);
            Assert.AreEqual(1650m, admission.ReservedExposure);
            Assert.AreEqual(WLAdmissionReason.BuyingPower, admission.Evaluate(Entry(3, Aapl, 500m, equity: 2000m)).Reason);
            Assert.AreEqual(1650m, admission.ReservedExposure);

            // Filling the repriced slice removes it at cost, leaving the tail untouched.
            admission.NotePartialFill(1, 1m);
            Assert.AreEqual(1400m, admission.ReservedExposure);
        }

        [Test]
        public void RepricedFeeStaysWithTheUnfilledTail()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules());
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 1000m, equity: 2000m, quantity: 10m, fee: 10m)).Admitted);
            Assert.AreEqual(10m, admission.PendingFee(1));

            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 250m, equity: 2000m, quantity: 1m, fee: 2m)).Admitted);
            Assert.AreEqual(1161m, admission.ReservedExposure);
            Assert.AreEqual(11m, admission.PendingFee(1));

            admission.NotePartialFill(1, 1m);
            Assert.AreEqual(909m, admission.ReservedExposure);
            Assert.AreEqual(9m, admission.PendingFee(1));
        }

        [Test]
        public void RepeatedRepriceKeepsEachPriceLevelInTheReserve()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules());
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 1000m, equity: 1000m, quantity: 10m)).Admitted);

            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 100m, equity: 1000m, quantity: 2m)).Admitted);
            Assert.AreEqual(900m, admission.ReservedExposure);

            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 50m, equity: 1000m, quantity: 1m)).Admitted);
            Assert.AreEqual(900m, admission.ReservedExposure);

            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 100m, equity: 1000m, quantity: 2m)).Admitted);
            Assert.AreEqual(900m, admission.ReservedExposure);
            Assert.AreEqual(WLAdmissionReason.BuyingPower, admission.Evaluate(Entry(2, Aapl, 130m, equity: 1000m)).Reason);
        }

        [Test]
        public void OversizeCandidateReplacesTheReservationInsteadOfKeepingAStaleRemaining()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules());
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 500m, equity: 2000m, quantity: 2m, fee: 2m)).Admitted);

            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 1000m, equity: 2000m, quantity: 5m, fee: 5m)).Admitted);
            Assert.AreEqual(1005m, admission.ReservedExposure);
            admission.NotePartialFill(1, 2m);
            Assert.AreEqual(603m, admission.ReservedExposure);
            Assert.DoesNotThrow(() => admission.NotePartialFill(1, 3m));
            Assert.AreEqual(0m, admission.ReservedExposure);
        }

        [Test]
        public void SignalPhaseRepriceReadsTheNewExposureAndDoesNotConsumeAnotherSlot()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(MaxSignalsPerBar: 2));
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 100m, equity: 10000m, phase: WLAdmissionPhase.Signal)).Admitted);
            Assert.IsTrue(admission.Evaluate(Entry(2, Aapl, 100m, equity: 10000m, phase: WLAdmissionPhase.Signal)).Admitted);

            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 200m, equity: 10000m, phase: WLAdmissionPhase.Signal)).Admitted);
            Assert.AreEqual(300m, admission.ReservedExposure);
            Assert.AreEqual(WLAdmissionReason.MaxSignals,
                admission.Evaluate(Entry(3, Spy, 10m, equity: 10000m, phase: WLAdmissionPhase.Signal)).Reason);
        }

        [Test]
        public void ReservedSignalSurvivesASlotTakenByAnotherSignalOnTheNextSlice()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(MaxSignalsPerBar: 1));
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 100m, equity: 10000m, phase: WLAdmissionPhase.Signal)).Admitted);
            Assert.IsTrue(admission.Evaluate(Entry(3, Aapl, 100m, equity: 10000m, phase: WLAdmissionPhase.Signal)
                with { SliceId = 2 }).Admitted);

            var reprice = admission.Evaluate(Entry(1, Spy, 150m, equity: 10000m, phase: WLAdmissionPhase.Signal)
                with { SliceId = 2 });
            Assert.IsTrue(reprice.Admitted);
            Assert.AreEqual(WLAdmissionReason.Admitted, reprice.Reason);
            Assert.AreEqual(250m, admission.ReservedExposure);
        }

        [Test]
        public void RetainedNsfIsClearedWhenTheIntentIsFinallyAdmitted()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(RetainNsf: true));
            Assert.IsTrue(admission.Evaluate(Entry(4, Spy, 50m, equity: 10m)).IsNsf);
            Assert.IsTrue(admission.HasRetainedNsf(Spy));

            Assert.IsTrue(admission.Evaluate(Entry(4, Spy, 50m, equity: 100m)).Admitted);
            Assert.IsFalse(admission.HasRetainedNsf(Spy));
            Assert.IsEmpty(admission.OpenNsf(Spy));
            Assert.IsFalse(admission.CloseNsf(4));
            Assert.AreEqual(1, admission.NsfCount);
        }

        [Test]
        public void PortfolioRegressionAlgorithmKeepsThePinnedOrderHash()
        {
            var run = AlgorithmRunner.RunLocalBacktest(
                nameof(QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4PortfolioRegressionAlgorithm),
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed);

            Assert.AreEqual("44a8da83f019eb7b9e502bd23d547c6e", run.Results.FinalStatistics["OrderListHash"]);
            Assert.AreEqual("2", run.Results.FinalStatistics["Total Orders"]);
        }

        [Test]
        public void MultiShareRepeatedSyncKeepsTheTotalFee()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules());
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 1000m, equity: 2000m, quantity: 10m, fee: 10m)).Admitted);
            Assert.AreEqual(10m, admission.PendingFee(1));

            // FeedLeanOrders passes PendingFee straight through; it is dollars, not a per-share rate.
            for (var sync = 0; sync < 2; sync++)
            {
                var fee = admission.PendingFee(1);
                Assert.AreNotEqual(10m * fee, fee);
                admission.RestorePending(new[]
                {
                    new WLPendingOrder(1, Spy, PositionType.Long, 10m, 1000m + fee, fee)
                }, sliceId: 1);
                Assert.AreEqual(10m, admission.PendingFee(1));
                Assert.AreEqual(1010m, admission.ReservedExposure);
            }
        }

        [Test]
        public void RetainedNsfTracksAResizedRetryWithoutIncludingFees()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(RetainNsf: true));
            Assert.IsTrue(admission.Evaluate(Entry(4, Spy, 50m, equity: 10m, quantity: 5m)).IsNsf);
            Assert.AreEqual(5m, admission.OpenNsf(Spy).Single().Quantity);
            Assert.AreEqual(50m, admission.OpenNsf(Spy).Single().AccountCurrencyExposure);

            var retry = admission.Evaluate(Entry(4, Spy, 20m, equity: 10m, quantity: 2m));
            Assert.AreEqual(WLAdmissionReason.BuyingPower, retry.Reason);
            Assert.AreEqual(1, admission.NsfCount);
            Assert.AreEqual(1, admission.OpenNsf(Spy).Count);
            Assert.AreEqual(2m, admission.OpenNsf(Spy).Single().Quantity);
            Assert.AreEqual(20m, admission.OpenNsf(Spy).Single().AccountCurrencyExposure);

            var reserved = new WLPortfolioAdmission(new WLPortfolioRules(RetainNsf: true));
            Assert.IsTrue(reserved.Evaluate(Entry(5, Spy, 100m, equity: 1000m, quantity: 5m, fee: 5m)).Admitted);
            Assert.AreEqual(WLAdmissionReason.BuyingPower,
                reserved.Evaluate(Entry(5, Spy, 40m, equity: 50m, quantity: 2m, fee: 2m)).Reason);
            Assert.AreEqual(5m, reserved.OpenNsf(Spy).Single().Quantity);
            Assert.AreEqual(100m, reserved.OpenNsf(Spy).Single().AccountCurrencyExposure);
        }

        [Test]
        public void ZeroQuantityRecheckKeepsALiveReservationUntilTerminalRelease()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules());
            Assert.IsTrue(admission.Evaluate(Entry(1, Spy, 100m, equity: 1000m)).Admitted);

            var zero = admission.Evaluate(Entry(1, Spy, 0m, equity: 1000m, quantity: 0m));
            Assert.AreEqual(WLAdmissionReason.Invalid, zero.Reason);
            Assert.AreEqual(100m, admission.ReservedExposure);

            admission.Evaluate(Entry(1, Spy, 100m, equity: 1000m, gate: WLAdmissionGate.Canceled));
            Assert.AreEqual(0m, admission.ReservedExposure);
        }

        [Test]
        public void SignalNativeVetoDoesNotConsumeTheSignalCap()
        {
            var admission = new WLPortfolioAdmission(new WLPortfolioRules(MaxSignalsPerBar: 1));
            var veto = admission.Evaluate(Entry(1, Spy, 10m, equity: 1000m,
                phase: WLAdmissionPhase.Signal, nativeVeto: true));
            Assert.AreEqual(WLAdmissionReason.BrokerVeto, veto.Reason);
            Assert.IsFalse(veto.IsNsf);

            var next = admission.Evaluate(Entry(2, Aapl, 10m, equity: 1000m, phase: WLAdmissionPhase.Signal));
            Assert.IsTrue(next.Admitted);
            Assert.AreEqual(WLAdmissionReason.Admitted, next.Reason);
        }

        private static WLAdmissionContext Entry(
            long intentId,
            Symbol symbol,
            decimal exposure,
            decimal equity,
            decimal filled = 0m,
            decimal fee = 0m,
            decimal quantity = 1m,
            WLAdmissionGate gate = WLAdmissionGate.Entry,
            WLAdmissionPhase phase = WLAdmissionPhase.Execution,
            bool nativeVeto = false,
            IReadOnlyList<Symbol> holdings = null)
        {
            return new WLAdmissionContext(
                symbol,
                intentId,
                gate,
                PositionType.Long,
                quantity,
                exposure,
                fee,
                equity,
                filled,
                holdings ?? NoHoldings,
                SliceId: 1,
                phase,
                nativeVeto);
        }

    }
}
