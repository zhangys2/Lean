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
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using NodaTime;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Packets;
using QuantConnect.Statistics;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
    [SuppressMessage("Design", "CA1515", Justification = "NUnit test fixture discovery requires a public fixture.")]
    public class WLPhase4ScoreCardTests
    {
        [Test]
        public void CalculateProducesGoldenEquityDrawdownAndTradeMetrics()
        {
            var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var points = new[]
            {
                new WLScoreCardEquityPoint(start, 100m, false),
                new WLScoreCardEquityPoint(start.AddDays(30), 120m, true),
                new WLScoreCardEquityPoint(start.AddDays(60), 90m, true),
                new WLScoreCardEquityPoint(start.AddDays(90), 110m, false)
            };
            var trades = new[]
            {
                Trade(start, 12m),
                Trade(start.AddDays(1), -4m)
            };

            var report = WLScoreCard.Calculate(new WLScoreCardInput(100m, points, trades));

            Assert.AreEqual(10m, report.NetProfit);
            Assert.AreEqual(10m, report.NetProfitPercent);
            Assert.AreEqual(-30m, report.MaximumDrawdown);
            Assert.AreEqual(-25m, report.MaximumDrawdownPercent);
            Assert.AreEqual(25m, report.MaximumDrawdownMagnitude);
            Assert.AreEqual(1m / 3m, report.RecoveryFactor);
            Assert.AreEqual(3m, report.ProfitFactor);
            Assert.AreEqual(50m, report.WinRatePercent);
            Assert.AreEqual(2, report.TradeCount);
            Assert.AreEqual(1, report.WinningTradeCount);
            Assert.AreEqual(1, report.LosingTradeCount);
            Assert.AreEqual(0, report.BreakEvenTradeCount);
            Assert.AreEqual(4, report.EquityAndDrawdownCurve.Count);
            Assert.AreEqual(120m, report.EquityAndDrawdownCurve[1].Equity);
            Assert.AreEqual(-30m, report.EquityAndDrawdownCurve[2].Drawdown);
        }

        [Test]
        public void CalculateUsesPartialFirstMonthZeroRiskFreeAndSampleMonthlySharpe()
        {
            var points = new[]
            {
                new WLScoreCardEquityPoint(Utc(2024, 1, 20), 110m, true),
                new WLScoreCardEquityPoint(Utc(2024, 2, 29), 99m, false),
                new WLScoreCardEquityPoint(Utc(2024, 3, 31), 108.9m, true)
            };
            var input = new WLScoreCardInput(100m, points, Array.Empty<WLScoreCardTrade>());

            var report = WLScoreCard.Calculate(input);

            // Monthly returns are +10%, -10%, +10%; sample standard deviation is 0.11547.
            var expectedSharpe = 12d * (1d / 30d) / (Math.Sqrt(1d / 75d) * Math.Sqrt(12d));
            Assert.AreEqual(expectedSharpe, (double)report.SharpeRatio.Value, 1e-12);
            Assert.IsNull(WLScoreCard.Calculate(new WLScoreCardInput(100m,
                new[] { new WLScoreCardEquityPoint(Utc(2024, 1, 20), 100m, false) },
                Array.Empty<WLScoreCardTrade>())).SharpeRatio);
            Assert.AreEqual(0.01d, (double)WLScoreCard.AnnualYieldToMonthlyReturn(0.12682503013196977m), 1e-12d);
        }

        [Test]
        public void CalculateGroupsMonthlyReturnsByAlgorithmLocalCalendarMonth()
        {
            var points = new[]
            {
                new WLScoreCardEquityPoint(new DateTime(2024, 2, 1, 0, 30, 0, DateTimeKind.Utc), 110m, false),
                new WLScoreCardEquityPoint(new DateTime(2024, 2, 1, 2, 0, 0, DateTimeKind.Utc), 110m, false),
                new WLScoreCardEquityPoint(new DateTime(2024, 2, 1, 18, 0, 0, DateTimeKind.Utc), 120m, false)
            };
            var input = new WLScoreCardInput(
                100m,
                points,
                Array.Empty<WLScoreCardTrade>(),
                AlgorithmTimeZone: DateTimeZoneProviders.Tzdb["America/Los_Angeles"]);

            var report = WLScoreCard.Calculate(input);

            // In Los Angeles the first two UTC timestamps are January; February ends at 120.
            Assert.IsNotNull(report.SharpeRatio);
            var monthlyReturns = new[] { 0.1d, (120d / 110d) - 1d };
            var mean = monthlyReturns.Average();
            var sampleDeviation = Math.Sqrt(monthlyReturns.Sum(value => Math.Pow(value - mean, 2)));
            var expectedSharpe = 12d * mean / (Math.Sqrt(12d) * sampleDeviation);
            Assert.AreEqual(expectedSharpe, (double)report.SharpeRatio.Value, 1e-12);
        }

        [Test]
        public void CalculateLeavesUndefinedRatiosNullAndKeepsBreakEvenInWinRateDenominator()
        {
            var date = Utc(2024, 1, 1);
            var trades = new[] { Trade(date, 2m), Trade(date.AddDays(1), 0m) };
            var report = WLScoreCard.Calculate(new WLScoreCardInput(
                100m,
                new[] { new WLScoreCardEquityPoint(date, 102m, false) },
                trades,
                new WLScoreCardNsfSnapshot(3, new[]
                {
                    new WLScoreCardNsfPosition("SPY", date, "capacity", 1m)
                })));

            Assert.IsNull(report.AprPercent);
            Assert.IsNull(report.ProfitFactor);
            Assert.IsNull(report.RecoveryFactor);
            Assert.IsNull(report.SortinoRatio);
            Assert.AreEqual(50m, report.WinRatePercent);
            Assert.AreEqual(1, report.BreakEvenTradeCount);
            Assert.AreEqual(3, report.NsfCount);
            Assert.AreEqual(1, report.NsfPositions.Count);
        }

        [Test]
        public void CalculateBarsHeldDistinguishesOpenExitCloseExitAndSameBarTrades()
        {
            var bars = new[]
            {
                new WLScoreCardBar(new DateTime(2024, 1, 1, 9, 0, 0), new DateTime(2024, 1, 1, 10, 0, 0), false),
                new WLScoreCardBar(new DateTime(2024, 1, 1, 10, 0, 0), new DateTime(2024, 1, 1, 11, 0, 0), false),
                new WLScoreCardBar(new DateTime(2024, 1, 1, 11, 0, 0), new DateTime(2024, 1, 1, 12, 0, 0), false),
                new WLScoreCardBar(new DateTime(2024, 1, 1, 12, 0, 0), new DateTime(2024, 1, 1, 13, 0, 0), true)
            };
            var entry = new DateTime(2024, 1, 1, 9, 30, 0);
            var openExit = new DateTime(2024, 1, 1, 11, 0, 0);

            Assert.AreEqual(2, WLScoreCard.CalculateBarsHeld(bars, entry, openExit, exitAtOpen: true));
            Assert.AreEqual(3, WLScoreCard.CalculateBarsHeld(
                bars, entry, openExit, exitAtOpen: true, countMarketExitAsFullBar: true));
            Assert.AreEqual(2, WLScoreCard.CalculateBarsHeld(bars, entry, openExit, exitAtOpen: false));
            Assert.AreEqual(0, WLScoreCard.CalculateBarsHeld(
                bars,
                new DateTime(2024, 1, 1, 9, 5, 0),
                new DateTime(2024, 1, 1, 9, 55, 0),
                exitAtOpen: false));
        }

        [Test]
        public void CalculateBarsHeldUsesBarEndFillStampsForMarketAndStopExits()
        {
            var bars = new[]
            {
                new WLScoreCardBar(new DateTime(2024, 1, 1, 9, 30, 0), new DateTime(2024, 1, 1, 9, 31, 0), false),
                new WLScoreCardBar(new DateTime(2024, 1, 1, 9, 31, 0), new DateTime(2024, 1, 1, 9, 32, 0), false),
                new WLScoreCardBar(new DateTime(2024, 1, 1, 9, 32, 0), new DateTime(2024, 1, 1, 9, 33, 0), false),
                new WLScoreCardBar(new DateTime(2024, 1, 1, 9, 33, 0), new DateTime(2024, 1, 1, 9, 34, 0), true)
            };
            var entry = new DateTime(2024, 1, 1, 9, 31, 0);
            var oneBarExit = new DateTime(2024, 1, 1, 9, 32, 0);
            var threeBarExit = new DateTime(2024, 1, 1, 9, 33, 0);

            Assert.AreEqual(1, WLScoreCard.CalculateBarsHeld(bars, entry, oneBarExit,
                exitAtOpen: true, exitStampIsBarEnd: true));
            Assert.AreEqual(2, WLScoreCard.CalculateBarsHeld(bars, entry, oneBarExit,
                exitAtOpen: true, countMarketExitAsFullBar: true, exitStampIsBarEnd: true));
            Assert.AreEqual(2, WLScoreCard.CalculateBarsHeld(bars, entry, oneBarExit,
                exitAtOpen: false, exitStampIsBarEnd: true), "a stop exit keeps its stamped bar");

            Assert.AreEqual(2, WLScoreCard.CalculateBarsHeld(bars, entry, threeBarExit,
                exitAtOpen: true, exitStampIsBarEnd: true));
            Assert.AreEqual(3, WLScoreCard.CalculateBarsHeld(bars, entry, threeBarExit,
                exitAtOpen: true, countMarketExitAsFullBar: true, exitStampIsBarEnd: true));
            Assert.AreEqual(3, WLScoreCard.CalculateBarsHeld(bars, entry, threeBarExit,
                exitAtOpen: false, exitStampIsBarEnd: true));
        }

        [Test]
        public void CalculateUsesNullDrawdownForAnEmptyWindow()
        {
            var report = WLScoreCard.Calculate(new WLScoreCardInput(
                100m,
                Array.Empty<WLScoreCardEquityPoint>(),
                Array.Empty<WLScoreCardTrade>()));

            Assert.IsNull(report.MaximumDrawdown);
            Assert.IsNull(report.MaximumDrawdownPercent);
            Assert.IsNull(report.MaximumDrawdownMagnitude);
            Assert.IsNull(report.RecoveryFactor);
        }

        [Test]
        public void CalculateSharpeUsesRawReturnsForRiskDenominator()
        {
            var points = new[]
            {
                new WLScoreCardEquityPoint(Utc(2024, 1, 20), 110m, false),
                new WLScoreCardEquityPoint(Utc(2024, 2, 20), 110m, false),
                new WLScoreCardEquityPoint(Utc(2024, 3, 20), 99m, false)
            };
            var riskFree = new Dictionary<DateTime, decimal>
            {
                [Month(2024, 1)] = 0.08m,
                [Month(2024, 2)] = -0.02m,
                [Month(2024, 3)] = -0.12m
            };
            var report = WLScoreCard.Calculate(new WLScoreCardInput(100m, points,
                Array.Empty<WLScoreCardTrade>(), MonthlyRiskFreeReturns: riskFree));

            Assert.AreEqual(0.692820323027551d, (double)report.SharpeRatio.Value, 1e-12);
        }

        [Test]
        public void CalculateReturnsNullRatiosWhenAFlatWindowHasVariableRiskFreeRates()
        {
            var points = new[]
            {
                new WLScoreCardEquityPoint(Utc(2024, 1, 20), 100m, false),
                new WLScoreCardEquityPoint(Utc(2024, 2, 20), 100m, false),
                new WLScoreCardEquityPoint(Utc(2024, 3, 20), 100m, false)
            };
            var riskFree = new Dictionary<DateTime, decimal>
            {
                [Month(2024, 1)] = 0.01m,
                [Month(2024, 2)] = 0.02m,
                [Month(2024, 3)] = 0.03m
            };
            var report = WLScoreCard.Calculate(new WLScoreCardInput(100m, points,
                Array.Empty<WLScoreCardTrade>(), MonthlyRiskFreeReturns: riskFree));

            Assert.IsNull(report.SharpeRatio);
        }

        [Test]
        public void CalculateLeavesMonthlyGapsWhenPreviousMonthEquityIsZero()
        {
            var points = new[]
            {
                new WLScoreCardEquityPoint(Utc(2024, 1, 20), 100m, false),
                new WLScoreCardEquityPoint(Utc(2024, 2, 20), 0m, false),
                new WLScoreCardEquityPoint(Utc(2024, 3, 20), 20m, false),
                new WLScoreCardEquityPoint(Utc(2024, 4, 20), 15m, false)
            };
            var report = WLScoreCard.Calculate(new WLScoreCardInput(100m, points,
                Array.Empty<WLScoreCardTrade>()));

            Assert.IsNull(report.SharpeRatio);
            Assert.IsNull(report.SortinoRatio);
        }

        [Test]
        public void CalculateLeavesRatiosUndefinedAfterZeroStartAndRecapitalization()
        {
            var points = new[]
            {
                new WLScoreCardEquityPoint(Utc(2024, 1, 20), 0m, false),
                new WLScoreCardEquityPoint(Utc(2024, 2, 20), 100m, false),
                new WLScoreCardEquityPoint(Utc(2024, 3, 20), 90m, false)
            };
            var report = WLScoreCard.Calculate(new WLScoreCardInput(0m, points,
                Array.Empty<WLScoreCardTrade>()));

            Assert.AreEqual(0m, report.NetProfitPercent);
            Assert.IsNull(report.AprPercent);
            Assert.IsNull(report.SharpeRatio);
            Assert.IsNull(report.SortinoRatio);
        }

        [Test]
        public void CalculateAcceptsNegativeEquityMarksAndKeepsDefinedDollarDrawdown()
        {
            var entry = Utc(2024, 1, 16);
            var exit = Utc(2024, 2, 17);
            var points = new[]
            {
                new WLScoreCardEquityPoint(Utc(2024, 1, 20), 100m, false),
                new WLScoreCardEquityPoint(Utc(2024, 2, 20), 75m, false),
                new WLScoreCardEquityPoint(Utc(2024, 3, 20), -20m, false)
            };
            var trade = new WLScoreCardTrade("SPY", entry, exit, 1m, 100m, 80m, 0m, 100m, -20m, 1);
            var report = WLScoreCard.Calculate(new WLScoreCardInput(100m, points, new[] { trade }));

            Assert.AreEqual(-120m, report.NetProfit);
            Assert.AreEqual(-120m, report.MaximumDrawdown);
            Assert.AreEqual(-120m, report.MaximumDrawdownPercent);
            Assert.AreEqual(120m, report.MaximumDrawdownMagnitude);
            Assert.AreEqual(-1m, report.RecoveryFactor);
            Assert.IsNull(report.AprPercent);
        }

        [Test]
        public void CalculateKeepsUndefinedPercentAtTheWorstDollarDrawdown()
        {
            var date = Utc(2024, 1, 1);
            var report = WLScoreCard.Calculate(new WLScoreCardInput(0m, new[]
            {
                new WLScoreCardEquityPoint(date, 0m, false),
                new WLScoreCardEquityPoint(date.AddDays(1), -20m, false),
                new WLScoreCardEquityPoint(date.AddDays(2), 10m, false)
            }, Array.Empty<WLScoreCardTrade>()));

            Assert.AreEqual(-20m, report.MaximumDrawdown);
            Assert.IsNull(report.MaximumDrawdownPercent);
            Assert.IsNull(report.MaximumDrawdownMagnitude);
            Assert.AreEqual(0.5d, (double)report.RecoveryFactor.Value, 1e-12);
        }

        [Test]
        public void CalculateUsesSparseUnsortedMarksAndLocalMonthCloses()
        {
            var points = new[]
            {
                new WLScoreCardEquityPoint(new DateTime(2024, 4, 1, 16, 0, 0, DateTimeKind.Utc), 108m, false),
                new WLScoreCardEquityPoint(new DateTime(2024, 2, 29, 16, 0, 0, DateTimeKind.Utc), 99m, false),
                new WLScoreCardEquityPoint(new DateTime(2024, 2, 1, 16, 0, 0, DateTimeKind.Utc), 90m, true),
                new WLScoreCardEquityPoint(new DateTime(2024, 4, 1, 0, 0, 0, DateTimeKind.Utc), 121m, true),
                new WLScoreCardEquityPoint(new DateTime(2024, 2, 1, 0, 0, 0, DateTimeKind.Utc), 110m, false)
            };
            var riskFree = new Dictionary<DateTime, decimal> { [Month(2024, 1)] = 0.005m };
            var input = new WLScoreCardInput(100m, points, Array.Empty<WLScoreCardTrade>(),
                MonthlyMinimumAcceptableReturn: 0.02m,
                MonthlyRiskFreeReturns: riskFree,
                AlgorithmTimeZone: DateTimeZoneProviders.Tzdb["America/Los_Angeles"]);

            var report = WLScoreCard.Calculate(input);

            Assert.AreEqual(0.591032446086276d, (double)report.SharpeRatio.Value, 1e-12);
        }

        [Test]
        public void FuturesEntryMarginRemainsCapturedAcrossLaterMarginModelChanges()
        {
            decimal Margin(decimal quantity) => quantity * 500m;

            var entryMargin = ScoreCardSamplingProbe.UpdateMargin(0m, 0m, 2m, Margin);
            var unchanged = ScoreCardSamplingProbe.UpdateMargin(2m, entryMargin, 2m, _ => 1800m);
            var scaledIn = ScoreCardSamplingProbe.UpdateMargin(2m, unchanged, 3m, Margin);
            var scaledOut = ScoreCardSamplingProbe.UpdateMargin(3m, scaledIn, 1.5m, Margin);
            var reversed = ScoreCardSamplingProbe.UpdateMargin(1.5m, scaledOut, -1m, Margin);

            Assert.AreEqual(1000m, entryMargin);
            Assert.AreEqual(1000m, unchanged);
            Assert.AreEqual(1500m, scaledIn);
            Assert.AreEqual(750m, scaledOut);
            Assert.AreEqual(500m, reversed);
        }

        [Test]
        public void FutureEntryBasisIsAllocatedFromTheClosedTradeBeforeTheOpenSnapshotChanges()
        {
            var symbol = Symbol.Create("ES", SecurityType.Future, Market.CME);
            var partial = FutureAllocation(symbol, 3m, 1500m);
            Assert.AreEqual(500m, InvokeFutureBasis(Trade(symbol, TradeDirection.Long, 1m), symbol, partial));
            Assert.AreEqual(1000m, RemainingMargin(partial, symbol), "the remaining two lots keep their margin");

            var flatten = FutureAllocation(symbol, 2m, 1000m);
            Assert.AreEqual(500m, InvokeFutureBasis(Trade(symbol, TradeDirection.Long, 1m), symbol, flatten));
            Assert.AreEqual(500m, InvokeFutureBasis(Trade(symbol, TradeDirection.Long, 1m), symbol, flatten));
            Assert.AreEqual(0m, RemainingMargin(flatten, symbol));

            var reversal = FutureAllocation(symbol, 1m, 500m);
            Assert.AreEqual(500m, InvokeFutureBasis(Trade(symbol, TradeDirection.Long, 1m), symbol, reversal),
                "a reversal must use the closed long's margin, not the new short's");
            Assert.AreEqual(0m, InvokeFutureBasis(Trade(symbol, TradeDirection.Long, 1m), symbol, null),
                "a trade with no captured margin has an undefined (zero) basis, never notional");
        }

        [Test]
        public void ConvertTradeCarriesTheClosedTradeSide()
        {
            var algorithm = new ScoreCardSamplingProbe();
            algorithm.Initialize();
            var symbol = Symbol.Create("SPY", SecurityType.Equity, Market.USA);
            var snapshotType = SnapshotType();
            var allocationType = typeof(IReadOnlyDictionary<,>).MakeGenericType(typeof(Symbol), snapshotType);
            var convert = typeof(WLStrategyBase).GetMethod(
                "ConvertTrade",
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new[] { typeof(Trade), allocationType },
                null);
            Assert.IsNotNull(convert);

            var longRow = (WLScoreCardTrade)convert.Invoke(
                algorithm, new object[] { Trade(symbol, TradeDirection.Long, 1m), Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(Symbol), snapshotType)) });
            var shortRow = (WLScoreCardTrade)convert.Invoke(
                algorithm, new object[] { Trade(symbol, TradeDirection.Short, 1m), Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(Symbol), snapshotType)) });

            Assert.AreEqual(TradeDirection.Long.ToString(), longRow.Direction);
            Assert.AreEqual(TradeDirection.Short.ToString(), shortRow.Direction);
        }

        [Test]
        public void ScoreCardSamplingRecordsTheSliceUtcTimeAcrossLocalMonthBoundary()
        {
            var algorithm = new ScoreCardSamplingProbe();
            algorithm.Initialize();
            algorithm.SetFinishedWarmingUp();
            var symbol = Symbol.Create("SPY", SecurityType.Equity, Market.USA);
            var localTime = new DateTime(2024, 1, 31, 16, 30, 0);
            var utcTime = new DateTime(2024, 2, 1, 0, 30, 0, DateTimeKind.Utc);
            var bar = new TradeBar(localTime, symbol, 10m, 11m, 9m, 10m, 100m, TimeSpan.FromMinutes(1));
            var slice = new Slice(localTime, new BaseData[] { bar }, utcTime);
            algorithm.SetDateTime(utcTime);
            algorithm.SetCurrentSlice(slice);
            algorithm.OnData(slice);
            ((IBacktestSliceHooks)algorithm).AfterClosingScan(slice);
            algorithm.Complete();

            Assert.AreEqual(utcTime, algorithm.Report.EquityAndDrawdownCurve[0].TimeUtc);
        }

        [Test]
        public void ScoreCardPublishesSummaryOnceAtCompletionAndKeepsUndefinedNull()
        {
            var algorithm = new ScoreCardSamplingProbe();
            algorithm.Initialize();
            algorithm.SetFinishedWarmingUp();
            var statistics = new CapturingStatisticsService();
            algorithm.SetStatisticsService(statistics);

            algorithm.Feed(Utc(2024, 1, 20), 110m);
            algorithm.Feed(Utc(2024, 2, 20), 121m);
            algorithm.Feed(Utc(2024, 3, 20), 121m);
            algorithm.Feed(Utc(2024, 3, 21), 133.1m);
            Assert.IsEmpty(statistics.Summary, "no intermediate summary may go stale");

            algorithm.Complete();
            Assert.IsTrue(statistics.Summary.ContainsKey("WL_NetProfit"));
            Assert.IsFalse(statistics.Summary.ContainsKey("WL_SharpeRatio"),
                "an undefined final ratio has no key at all, not a stale number");
            var afterFirst = statistics.Writes;
            algorithm.Complete();
            Assert.AreEqual(afterFirst, statistics.Writes, "finalization must be idempotent");
        }

        [Test]
        public void ScoreCardWritesTheThreeArtifactsOnlyAtCompletion()
        {
            var algorithm = new ScoreCardSamplingProbe();
            algorithm.Initialize();
            algorithm.SetFinishedWarmingUp();
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);

            for (var day = 1; day <= 5; day++)
            {
                algorithm.Feed(Utc(2024, 1, day), 100m + day);
            }
            Assert.AreEqual(0, store.Saves, "per-slice sampling must not rewrite artifacts");
            Assert.IsNull(algorithm.Report);
            var closedTrades = (List<Trade>)typeof(QuantConnect.Statistics.TradeBuilder)
                .GetField("_closedTrades", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(algorithm.TradeBuilder);
            closedTrades.Add(new Trade
            {
                Id = "probe-short",
                Symbols = new List<Symbol> { Symbol.Create("SPY", SecurityType.Equity, Market.USA) },
                Direction = TradeDirection.Short,
                Quantity = 1m,
                EntryTime = Utc(2024, 1, 3),
                ExitTime = Utc(2024, 1, 4),
                EntryPrice = 100m,
                ExitPrice = 100m,
                ProfitLoss = -1m,
                TotalFees = 1m
            });

            Assert.AreEqual(1, algorithm.TradeBuilder.ClosedTrades.Count, "probe closed trade is present before completion");
            algorithm.Complete();
            Assert.AreEqual(1, algorithm.Report.TradeCount, "final report includes the probe closed trade");
            Assert.AreEqual(3, store.Saves);
            Assert.IsTrue(store.ContainsKey("wl-scorecard/equity-drawdown.json"));
            Assert.IsTrue(store.ContainsKey("wl-scorecard/closed-trades.json"));
            Assert.IsTrue(store.ContainsKey("wl-scorecard/nsf-positions.json"));
            var tradesJson = System.Text.Encoding.UTF8.GetString(store.ReadBytes("wl-scorecard/closed-trades.json"));
            StringAssert.Contains("\"Direction\"", tradesJson, "the exported trade rows carry the side");
            Assert.IsNotNull(algorithm.Report);
            Assert.AreEqual(5, algorithm.Report.EquityAndDrawdownCurve.Count, "per-slice sampling is preserved");

            var afterFirst = store.Saves;
            algorithm.Complete();
            Assert.AreEqual(afterFirst, store.Saves);
        }

        [Test]
        public void CalculateRejectsDuplicateEquityTimestampsAndInvalidTradeIntervals()
        {
            var date = Utc(2024, 1, 1);
            var points = new[]
            {
                new WLScoreCardEquityPoint(date, 100m, false),
                new WLScoreCardEquityPoint(date, 101m, false)
            };
            Assert.Throws<ArgumentException>(() => WLScoreCard.Calculate(
                new WLScoreCardInput(100m, points, Array.Empty<WLScoreCardTrade>())));
            Assert.Throws<ArgumentException>(() => WLScoreCard.Calculate(
                new WLScoreCardInput(100m, Array.Empty<WLScoreCardEquityPoint>(),
                    new[] { Trade(date, 1m) with { EntryTimeUtc = date.AddDays(3) } })));
        }

        private static Type SnapshotType()
        {
            return typeof(WLStrategyBase).Assembly.GetType(
                "QuantConnect.Algorithm.WLStyle.WLStrategyBase+WLFutureMarginSnapshot");
        }

        private static IDictionary FutureAllocation(Symbol symbol, decimal quantity, decimal margin)
        {
            var snapshotType = SnapshotType();
            var dictionary = (IDictionary)Activator.CreateInstance(
                typeof(Dictionary<,>).MakeGenericType(typeof(Symbol), snapshotType));
            dictionary[symbol] = snapshotType.GetConstructor(new[] { typeof(decimal), typeof(decimal) })
                .Invoke(new object[] { quantity, margin });
            return dictionary;
        }

        private static decimal InvokeFutureBasis(Trade trade, Symbol symbol, IDictionary allocation)
        {
            var method = typeof(WLStrategyBase).GetMethod(
                "TakeFutureEntryBasis", BindingFlags.Static | BindingFlags.NonPublic);
            return (decimal)method.Invoke(null, new[]
            {
                trade,
                symbol,
                allocation ?? Activator.CreateInstance(
                    typeof(Dictionary<,>).MakeGenericType(typeof(Symbol), SnapshotType()))
            });
        }

        private static decimal RemainingMargin(IDictionary allocation, Symbol symbol)
        {
            return (decimal)allocation[symbol].GetType().GetProperty("Margin").GetValue(allocation[symbol]);
        }

        private static Trade Trade(Symbol symbol, TradeDirection direction, decimal quantity)
        {
            return new Trade
            {
                Id = Guid.NewGuid().ToString("N"),
                Symbols = new List<Symbol> { symbol },
                Direction = direction,
                Quantity = quantity,
                EntryTime = Utc(2024, 1, 1),
                ExitTime = Utc(2024, 1, 2),
                EntryPrice = 10m,
                ExitPrice = 10m,
                ProfitLoss = 0m
            };
        }

        private sealed class ScoreCardSamplingProbe : WLStrategyBase
        {
            public WLBacktestReport Report => WLBacktestReport;

            public void Complete()
            {
                OnEndOfAlgorithm();
            }

            public static decimal UpdateMargin(
                decimal previousQuantity,
                decimal previousMargin,
                decimal quantity,
                Func<decimal, decimal> marginForQuantity)
            {
                return UpdateFutureEntryMargin(previousQuantity, previousMargin, quantity, marginForQuantity);
            }

            public void Feed(DateTime utcTime, decimal cash)
            {
                SetCash(cash);
                var localTime = Instant.FromDateTimeUtc(utcTime).InZone(TimeZone).LocalDateTime.ToDateTimeUnspecified();
                var symbol = QuantConnect.Symbol.Create("SPY", SecurityType.Equity, QuantConnect.Market.USA);
                var bar = new TradeBar(localTime, symbol, cash, cash, cash, cash, 100m, TimeSpan.FromMinutes(1));
                var slice = new Slice(localTime, new BaseData[] { bar }, utcTime);
                SetDateTime(utcTime);
                SetCurrentSlice(slice);
                OnData(slice);
                ((IBacktestSliceHooks)this).AfterClosingScan(slice);
            }

            public override void Initialize()
            {
                SetCash(100m);
                SetTimeZone("America/Los_Angeles");
                EnableWLScoreCard(new WLScoreCardOptions());
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
            }
        }

        private sealed class CapturingStatisticsService : IStatisticsService
        {
            public Dictionary<string, string> Summary { get; } = new(StringComparer.Ordinal);
            public int Writes { get; private set; }

            public StatisticsResults StatisticsResults() => new();

            public void SetSummaryStatistic(string name, string value)
            {
                Writes++;
                Summary[name] = value;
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

        private static WLScoreCardTrade Trade(DateTime entry, decimal profit)
        {
            return new WLScoreCardTrade("SPY", entry, entry.AddDays(2), 1m, 10m, 10m + profit,
                0m, 100m, profit, 2);
        }

        private static DateTime Month(int year, int month)
        {
            return new DateTime(year, month, 1);
        }

        private static DateTime Utc(int year, int month, int day)
        {
            return new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);
        }
    }
}
