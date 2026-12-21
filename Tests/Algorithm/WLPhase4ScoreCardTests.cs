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
using QuantConnect.Tests.Engine.DataFeeds;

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
        public void CalculateExcursionExcludesTheEntryBarAndCountsTheExitBar()
        {
            // Hourly bars. The entry bar's 15/7 range must never count: the position was flat for all
            // of it. The exit bar's 13/10.5 does count: it printed before the exit fill at 12:00.
            var bars = new[]
            {
                ExcursionBar(9, 10, 10m, 15m, 7m, 10m),
                ExcursionBar(10, 11, 10m, 12m, 8m, 11m),
                ExcursionBar(11, 12, 11m, 13m, 10.5m, 12m)
            };
            var entry = Hour(10);
            var exit = Hour(12);

            var longCase = WLScoreCard.CalculateExcursion(
                bars, entry, exit, entryPrice: 10m, exitPrice: 12m, longPosition: true);
            Assert.AreEqual(8m, longCase.AdversePrice, "adverse is the lowest count-able low");
            Assert.AreEqual(13m, longCase.FavourablePrice, "favourable is the highest count-able high");

            var shortCase = WLScoreCard.CalculateExcursion(
                bars, entry, exit, entryPrice: 10m, exitPrice: 12m, longPosition: false);
            Assert.AreEqual(13m, shortCase.AdversePrice, "a short is hurt by the highest high");
            Assert.AreEqual(8m, shortCase.FavourablePrice, "a short gains from the lowest low");
        }

        [Test]
        public void WithExcursionReportsAccountCurrencyAndEntryPricePercentages()
        {
            var longRow = ExcursionTrade(direction: "Long", quantity: 2m, entryPrice: 100m);
            var longCase = WLScoreCard.WithExcursion(
                longRow,
                new WLScoreCardExcursion(AdversePrice: 98m, FavourablePrice: 103m),
                contractMultiplier: 50m,
                conversionRate: 0.9m);

            // 2 contracts x 50 multiplier x 0.9 conversion = 90 account-currency units per point.
            Assert.AreEqual(-180m, longCase.Mae);
            Assert.AreEqual(270m, longCase.Mfe);
            Assert.AreEqual(-2m, longCase.MaePercent);
            Assert.AreEqual(3m, longCase.MfePercent);

            var shortRow = ExcursionTrade(direction: "Short", quantity: 2m, entryPrice: 100m);
            var shortCase = WLScoreCard.WithExcursion(
                shortRow,
                new WLScoreCardExcursion(AdversePrice: 103m, FavourablePrice: 98m),
                contractMultiplier: 50m,
                conversionRate: 0.9m);

            Assert.AreEqual(-270m, shortCase.Mae, "a short loses when the price rises");
            Assert.AreEqual(180m, shortCase.Mfe);
            Assert.AreEqual(-3m, shortCase.MaePercent);
            Assert.AreEqual(2m, shortCase.MfePercent);

            var unpricedRow = ExcursionTrade(direction: "Long", quantity: 1m, entryPrice: 0m);
            var unpriced = WLScoreCard.WithExcursion(
                unpricedRow,
                new WLScoreCardExcursion(AdversePrice: 0m, FavourablePrice: 1m),
                1m,
                1m);
            Assert.IsNull(unpriced.MaePercent, "a non-positive entry price has no percentage basis");
            Assert.IsNull(unpriced.MfePercent);
            Assert.AreEqual(1m, unpriced.Mfe, "the currency amount stays defined");
        }

        [Test]
        public void CalculateExcursionBoundsASameBarRoundTripWithTheFillPricesOnly()
        {
            var bars = new[]
            {
                ExcursionBar(10, 11, 10m, 20m, 5m, 10m)
            };

            var excursion = WLScoreCard.CalculateExcursion(
                bars, Hour(11), Hour(11), entryPrice: 10m, exitPrice: 9.4m, longPosition: true);

            Assert.AreEqual(9.4m, excursion.AdversePrice, "the 5 print is not attributable to the round trip");
            Assert.AreEqual(10m, excursion.FavourablePrice, "the 20 print is not attributable either");
        }

        [Test]
        public void CalculateExcursionWindowsAPartialExitAndSkipsGapAndFillForwardBars()
        {
            var bars = new[]
            {
                ExcursionBar(10, 11, 10m, 12m, 8m, 11m),
                // A fill-forward bar repeats prices the position already saw; it never adds a range.
                ExcursionBar(11, 12, 11m, 20m, 1m, 11m, fillForward: true),
                // The 12-14 session is missing entirely: a real gap, not a bar to interpolate.
                ExcursionBar(14, 15, 11m, 13m, 10.5m, 12m)
            };

            var partial = WLScoreCard.CalculateExcursion(
                bars, Hour(10), Hour(11), entryPrice: 10m, exitPrice: 11m, longPosition: true);
            Assert.AreEqual(8m, partial.AdversePrice);
            Assert.AreEqual(12m, partial.FavourablePrice);

            var full = WLScoreCard.CalculateExcursion(
                bars, Hour(10), Hour(15), entryPrice: 10m, exitPrice: 12m, longPosition: true);
            Assert.AreEqual(8m, full.AdversePrice);
            Assert.AreEqual(13m, full.FavourablePrice, "only the delivered 14-15 bar adds its high");
        }

        [Test]
        public void CalculateExcursionIgnoresBarsThatStraddleEitherFillStamp()
        {
            var bars = new[]
            {
                ExcursionBar(9, 10, 10m, 30m, 2m, 10m),
                ExcursionBar(10, 11, 10m, 20m, 5m, 10m),
                ExcursionBar(11, 12, 10m, 40m, 3m, 10m)
            };

            // Entry and exit both fall inside a bar, so the 09:00-10:00 and 11:00-12:00 bars are only
            // partly held and their 30/2 and 40/3 ranges are not attributable; 10:00-11:00 is whole.
            var excursion = WLScoreCard.CalculateExcursion(
                bars, Hour(9) + TimeSpan.FromMinutes(30), Hour(11) + TimeSpan.FromMinutes(30),
                entryPrice: 10m, exitPrice: 9m, longPosition: true);

            Assert.AreEqual(5m, excursion.AdversePrice, "only the wholly held bar's low counts");
            Assert.AreEqual(20m, excursion.FavourablePrice, "only the wholly held bar's high counts");
        }

        [Test]
        public void CalculateExcursionFallsBackToTheFillPricesWithoutAnyDeliveredBar()
        {
            var excursion = WLScoreCard.CalculateExcursion(
                Array.Empty<WLScoreCardBar>(), Hour(10), Hour(12),
                entryPrice: 50m, exitPrice: 55m, longPosition: true);

            Assert.AreEqual(50m, excursion.AdversePrice, "a flat or missing window cannot be adverse");
            Assert.AreEqual(55m, excursion.FavourablePrice, "the exit price still counts");
        }

        [Test]
        public void CalculateExcursionBoundsADailyMarketOnOpenEntryAndExitByTheirOwnInstants()
        {
            // Daily equity bars, as EquityFillModel prices them: a market-on-open fill is stamped at the
            // bar's end but priced at its open, so neither bar's full range belongs to the position.
            var bars = new[]
            {
                DayBar(1, 100m, 150m, 90m, 120m),   // market-on-open entry at 100
                DayBar(2, 121m, 130m, 80m, 125m),   // interior
                DayBar(3, 126m, 200m, 60m, 127m)    // market-on-open exit at 126
            };

            var openTimed = WLScoreCard.CalculateExcursion(
                bars, bars[0].EndTimeLocal, bars[2].EndTimeLocal,
                entryPrice: 100m, exitPrice: 126m, longPosition: true,
                entryTiming: WLScoreCardFillTiming.BarOpen, exitTiming: WLScoreCardFillTiming.BarOpen);

            // The entry bar was held from its open, so its 150/90 range counts; the exit bar starts at the
            // exit and its 200/60 range must not leak in.
            Assert.AreEqual(80m, openTimed.AdversePrice);
            Assert.AreEqual(150m, openTimed.FavourablePrice);

            // Treating both bars as end priced is what the stamped times alone suggest: it drops the
            // entry bar and takes the whole exit bar, which is the wrong answer in both directions.
            var endTimed = WLScoreCard.CalculateExcursion(
                bars, bars[0].EndTimeLocal, bars[2].EndTimeLocal,
                entryPrice: 100m, exitPrice: 126m, longPosition: true);
            Assert.AreEqual(60m, endTimed.AdversePrice);
            Assert.AreEqual(200m, endTimed.FavourablePrice);
        }

        [Test]
        public void CalculateExcursionCountsTheExitBarForClosePricedAndDropsItForInteriorFills()
        {
            var bars = new[]
            {
                DayBar(1, 100m, 110m, 95m, 100m),   // entry bar, never held
                DayBar(2, 101m, 130m, 70m, 125m)    // exit bar
            };

            // A market-on-close exit is priced at this bar's close and stamped at its end: it was held.
            var close = WLScoreCard.CalculateExcursion(
                bars, bars[0].EndTimeLocal, bars[1].EndTimeLocal,
                entryPrice: 100m, exitPrice: 125m, longPosition: true,
                entryTiming: WLScoreCardFillTiming.BarEnd, exitTiming: WLScoreCardFillTiming.BarEnd);
            Assert.AreEqual(70m, close.AdversePrice);
            Assert.AreEqual(130m, close.FavourablePrice);

            // A stop or limit exit filled inside the bar at an unknown time, so its range is not attributed.
            var interior = WLScoreCard.CalculateExcursion(
                bars, bars[0].EndTimeLocal, bars[1].EndTimeLocal,
                entryPrice: 100m, exitPrice: 115m, longPosition: true,
                entryTiming: WLScoreCardFillTiming.BarEnd, exitTiming: WLScoreCardFillTiming.BarInterior);
            Assert.AreEqual(100m, interior.AdversePrice, "nothing below the entry is claimed");
            Assert.AreEqual(115m, interior.FavourablePrice, "only the exit price is claimed");

            // An interior entry attributes nothing of the entry bar either, which is the default too.
            var interiorEntry = WLScoreCard.CalculateExcursion(
                bars, bars[0].EndTimeLocal, bars[1].EndTimeLocal,
                entryPrice: 105m, exitPrice: 115m, longPosition: true,
                entryTiming: WLScoreCardFillTiming.BarInterior, exitTiming: WLScoreCardFillTiming.BarInterior);
            Assert.AreEqual(105m, interiorEntry.AdversePrice);
            Assert.AreEqual(115m, interiorEntry.FavourablePrice);
        }

        [Test]
        public void ExcursionWindowMatchesTheReferenceScanForEveryExitAndTiming()
        {
            var random = new Random(20241209);
            for (var iteration = 0; iteration < 40; iteration++)
            {
                var bars = RandomBars(random, 2 + random.Next(8));
                for (var exit = 1; exit < bars.Count; exit++)
                {
                    foreach (var entryTiming in Timings)
                    {
                        foreach (var exitTiming in Timings)
                        {
                            var window = new WLScoreCardExcursionWindow();
                            for (var index = 0; index <= exit; index++)
                            {
                                window.Add(bars[index]);
                                if (index == 0)
                                {
                                    window.BeginEpisode(1);
                                }
                            }

                            var expected = WLScoreCard.CalculateExcursion(
                                bars.Take(exit + 1).ToArray(), bars[0].EndTimeLocal, bars[exit].EndTimeLocal,
                                bars[0].Close!.Value, bars[exit].Close!.Value, true, entryTiming, exitTiming);
                            var actual = window.CalculateExcursion(
                                bars[0].EndTimeLocal, bars[exit].EndTimeLocal,
                                bars[0].Close!.Value, bars[exit].Close!.Value, true, entryTiming, exitTiming);

                            Assert.AreEqual(expected, actual,
                                $"iteration {iteration} exit {exit} {entryTiming}/{exitTiming}");
                        }
                    }
                }
            }
        }

        [Test]
        public void ExcursionWindowIgnoresPricesBeforeALaterPerRowEntry()
        {
            // Pyramiding: the added slice becomes its own row with a later entry stamp, so prices from
            // before that entry (here the 50/200 bar) must not reach its excursions.
            var bars = new List<WLScoreCardBar>
            {
                PriceBar(0, 100m, 110m, 90m, 100m),
                PriceBar(1, 100m, 105m, 95m, 100m),
                PriceBar(2, 100m, 200m, 50m, 100m),
                PriceBar(3, 100m, 104m, 96m, 100m),
                PriceBar(4, 100m, 103m, 97m, 100m)
            };

            foreach (var entryTiming in new[] { WLScoreCardFillTiming.BarEnd, WLScoreCardFillTiming.BarOpen })
            {
                foreach (var longPosition in new[] { true, false })
                {
                    for (var addedInAt = 1; addedInAt <= 3; addedInAt++)
                    {
                        var window = WindowOver(bars, bars.Count - 1);
                        var expected = WLScoreCard.CalculateExcursion(
                            bars, bars[addedInAt].EndTimeLocal, bars[4].EndTimeLocal,
                            100m, 100m, longPosition, entryTiming, WLScoreCardFillTiming.BarEnd);
                        var actual = window.CalculateExcursion(
                            bars[addedInAt].EndTimeLocal, bars[4].EndTimeLocal,
                            100m, 100m, longPosition, entryTiming, WLScoreCardFillTiming.BarEnd);

                        Assert.AreEqual(expected, actual,
                            $"{entryTiming} long={longPosition} added in at bar {addedInAt}");
                    }
                }
            }
        }

        [Test]
        public void ExcursionWindowMatchesTheReferenceForArbitraryRowBounds()
        {
            // Rows can enter and exit anywhere inside one episode (pyramided slices, partial closes), so
            // the window must agree with the reference scan for every pair of bounds.
            var random = new Random(424242);
            for (var iteration = 0; iteration < 30; iteration++)
            {
                var bars = RandomBars(random, 3 + random.Next(9));
                for (var entry = 0; entry < bars.Count - 1; entry++)
                {
                    for (var exit = entry + 1; exit < bars.Count; exit++)
                    {
                        foreach (var entryTiming in Timings)
                        {
                            foreach (var exitTiming in Timings)
                            {
                                foreach (var longPosition in new[] { true, false })
                                {
                                    var window = WindowOver(bars, bars.Count - 1);
                                    var expected = WLScoreCard.CalculateExcursion(
                                        bars, bars[entry].EndTimeLocal, bars[exit].EndTimeLocal,
                                        100m, 101m, longPosition, entryTiming, exitTiming);
                                    var actual = window.CalculateExcursion(
                                        bars[entry].EndTimeLocal, bars[exit].EndTimeLocal,
                                        100m, 101m, longPosition, entryTiming, exitTiming);

                                    Assert.AreEqual(expected, actual,
                                        $"iteration {iteration} entry {entry} exit {exit} " +
                                        $"{entryTiming}/{exitTiming} long={longPosition}");
                                }
                            }
                        }
                    }
                }
            }
        }

        private static WLScoreCardExcursionWindow WindowOver(List<WLScoreCardBar> bars, int through)
        {
            var window = new WLScoreCardExcursionWindow();
            for (var index = 0; index <= through; index++)
            {
                window.Add(bars[index]);
                if (index == 0)
                {
                    window.BeginEpisode(1);
                }
            }
            return window;
        }

        private static WLScoreCardBar PriceBar(
            int index, decimal open, decimal high, decimal low, decimal close)
        {
            var start = new DateTime(2024, 1, 1).AddHours(index);
            return new WLScoreCardBar(start, start.AddHours(1), false, open, high, low, close);
        }

        [Test]
        public void ScoreCardLifecycleRetainsOnlyTheCurrentHold()
        {
            // Drives the real sampling path (bars, conversion, flat release, reversal) and states what is
            // retained after every transition. No timing: retained bars are the operation count that
            // bounds a closing row's work.
            var algorithm = new ExcursionProbe();
            algorithm.Initialize();
            algorithm.SetFinishedWarmingUp();
            var symbol = Symbol.Create("SPY", SecurityType.Equity, Market.USA);
            var day = Utc(2024, 1, 2).AddHours(21);
            var windows = algorithm.ScoreCardWindows;

            // Open a long position and hold it: one window, one bar per slice, nothing from before it.
            algorithm.SetHolding(2m);
            algorithm.FeedDay(day, 100m, 110m, 90m, 100m, 10000m);
            Assert.AreEqual(1, windows.Count);
            Assert.AreEqual(1, windows[symbol].Count, "only the entry bar so far");
            Assert.AreEqual(2m, windows[symbol].EpisodeQuantity);
            Assert.AreEqual(1, windows[symbol].EpisodeSign);

            algorithm.FeedDay(day.AddDays(1), 100m, 105m, 95m, 100m, 10000m);
            Assert.AreEqual(2, windows[symbol].Count, "the hold grows by one bar per slice");

            // A partial exit leaves the same hold and its bars.
            algorithm.SetHolding(1m);
            algorithm.FeedDay(day.AddDays(2), 100m, 104m, 96m, 100m, 10000m);
            Assert.AreEqual(3, windows[symbol].Count, "a partial exit keeps the hold's bars");
            Assert.AreEqual(2m, windows[symbol].EpisodeQuantity, "the episode did not restart");
            Assert.IsNull(algorithm.Report, "nothing is published before the run ends");

            // Flattening releases the window: nothing is carried into the next hold.
            algorithm.SetHolding(0m);
            algorithm.FeedDay(day.AddDays(3), 100m, 103m, 97m, 100m, 10000m);
            Assert.AreEqual(0, windows.Count, "a flat symbol retains nothing");

            // Reopening short starts a fresh window at the new entry bar.
            algorithm.SetHolding(-2m);
            algorithm.FeedDay(day.AddDays(4), 100m, 102m, 98m, 100m, 10000m);
            Assert.AreEqual(1, windows.Count);
            Assert.AreEqual(1, windows[symbol].Count);
            Assert.AreEqual(-1, windows[symbol].EpisodeSign);

            // A reversal closes the short and opens a long: the new hold starts at this bar.
            algorithm.SetHolding(3m);
            algorithm.FeedDay(day.AddDays(5), 100m, 101m, 99m, 100m, 10000m);
            Assert.AreEqual(1, windows[symbol].Count, "the reversal restarts at the newest bar");
            Assert.AreEqual(1, windows[symbol].EpisodeSign);
            Assert.AreEqual(3m, windows[symbol].EpisodeQuantity);

            // A window whose symbol is no longer in the security list is dropped on the next pass,
            // which is what a security removed between samples leaves behind.
            var removed = Symbol.Create("QQQ", SecurityType.Equity, Market.USA);
            windows[removed] = new WLScoreCardExcursionWindow();
            algorithm.CloseScoreCardWindowsForTest();
            Assert.IsFalse(windows.ContainsKey(removed), "a removed symbol retains nothing");
            Assert.AreEqual(1, windows.Count, "the open hold keeps its own window");
        }

        [Test]
        public void ScoreCardRetainedBarsTrackTheHoldNotTheRun()
        {
            // Fifty independent short holds through the production path: the window never outlives its
            // hold, so retained bars stay at one hold instead of growing with the run.
            var algorithm = new ExcursionProbe();
            algorithm.Initialize();
            algorithm.SetFinishedWarmingUp();
            var day = Utc(2024, 1, 2).AddHours(21);
            var windows = algorithm.ScoreCardWindows;
            const int barsPerHold = 3;

            for (var hold = 0; hold < 50; hold++)
            {
                var start = day.AddDays(hold * (barsPerHold + 1));
                algorithm.SetHolding(1m);
                for (var index = 0; index < barsPerHold; index++)
                {
                    algorithm.FeedDay(start.AddDays(index), 100m, 101m, 99m, 100m, 10000m);
                    Assert.AreEqual(index + 1, windows.Values.Single().Count,
                        $"hold {hold} retained {windows.Values.Single().Count} bars after {index + 1} slices");
                }
                algorithm.SetHolding(0m);
                algorithm.FeedDay(start.AddDays(barsPerHold), 100m, 101m, 99m, 100m, 10000m);
                Assert.AreEqual(0, windows.Count, $"hold {hold} released its window");
            }
        }

        [Test]
        public void ScoreCardKeepsAPyramidedHoldOpenThroughAPartialClose()
        {
            // Two units opened and two more added are one hold of four, so closing two of them is a
            // partial exit of that hold: the two units still open keep the bars of the whole hold.
            var algorithm = new ExcursionProbe();
            algorithm.Initialize();
            algorithm.SetFinishedWarmingUp();
            var symbol = Symbol.Create("SPY", SecurityType.Equity, Market.USA);
            var day = Utc(2024, 1, 8).AddHours(21);
            var windows = algorithm.ScoreCardWindows;

            algorithm.SetHolding(2m);
            algorithm.FeedDay(day, 100m, 102m, 99m, 100m, 10000m);
            algorithm.SetHolding(4m);
            algorithm.FeedDay(day.AddDays(1), 100m, 103m, 98m, 100m, 10000m);
            algorithm.FeedDay(day.AddDays(2), 100m, 101m, 97m, 100m, 10000m);
            Assert.AreEqual(3, windows[symbol].Count);
            Assert.AreEqual(2m, windows[symbol].EpisodeQuantity, "the episode began at two units");
            Assert.AreEqual(4m, windows[symbol].OpenQuantity, "the pyramid grew the open hold to four");

            // The pyramid's own first row closes two of the four units while two stay open.
            InjectClosedTrade(algorithm, day, day.AddDays(3), 100m, 100m, 2m, "probe-pyramid-first");
            algorithm.SetHolding(2m);
            algorithm.FeedDay(day.AddDays(3), 100m, 101m, 96m, 100m, 10000m);

            Assert.AreEqual(1, windows.Count);
            Assert.AreEqual(4, windows[symbol].Count,
                "a partial close of a pyramided hold keeps every bar the hold saw");
            Assert.AreEqual(2m, windows[symbol].EpisodeQuantity, "the episode did not restart");
            Assert.AreEqual(2m, windows[symbol].OpenQuantity,
                "what is still open is what a later close has to exhaust");

            // Closing every open unit and entering again in one slice is a new hold.
            InjectClosedTrade(algorithm, day.AddDays(1), day.AddDays(4), 100m, 100m, 2m, "probe-pyramid-full");
            algorithm.SetHolding(2m);
            algorithm.FeedDay(day.AddDays(4), 100m, 101m, 97m, 100m, 10000m);
            Assert.AreEqual(1, windows[symbol].Count, "a fully closed and re-entered hold restarts at this bar");
            Assert.AreEqual(2m, windows[symbol].EpisodeQuantity);

            // A reversal closes the hold and opens the other side, which is a new hold too.
            InjectClosedTrade(algorithm, day.AddDays(1), day.AddDays(5), 100m, 100m, 2m, "probe-reversal-close");
            algorithm.SetHolding(-1m);
            algorithm.FeedDay(day.AddDays(5), 100m, 101m, 98m, 100m, 10000m);
            Assert.AreEqual(1, windows[symbol].Count);
            Assert.AreEqual(-1, windows[symbol].EpisodeSign, "the reversal starts its own hold at this bar");
        }

        private static readonly WLScoreCardFillTiming[] Timings =
        {
            WLScoreCardFillTiming.BarEnd,
            WLScoreCardFillTiming.BarOpen,
            WLScoreCardFillTiming.BarInterior
        };

        private static List<WLScoreCardBar> RandomBars(Random random, int count)
        {
            var bars = new List<WLScoreCardBar>(count);
            var price = 100m;
            var start = new DateTime(2024, 1, 1);
            for (var index = 0; index < count; index++)
            {
                // Alternate contiguous and gapped bars, and sprinkle fill-forward bars that must not count.
                var begin = start.AddMinutes(index * 90L);
                var close = price + (decimal)(random.NextDouble() - 0.5) * 4m;
                var high = Math.Max(price, close) + (decimal)random.NextDouble() * 2m;
                var low = Math.Min(price, close) - (decimal)random.NextDouble() * 2m;
                var fillForward = index > 0 && random.Next(5) == 0;
                bars.Add(new WLScoreCardBar(
                    begin, begin.AddMinutes(60), fillForward, price, high, low, close));
                price = close;
            }
            return bars;
        }

        private static WLScoreCardBar DayBar(int day, decimal open, decimal high, decimal low, decimal close)
        {
            var start = new DateTime(2024, 1, day);
            return new WLScoreCardBar(start, start.AddDays(1), false, open, high, low, close);
        }

        [Test]
        public void ScoreCardRestartsTheExcursionWindowOnlyForANewHold()
        {
            var algorithm = new ScoreCardSamplingProbe();
            var symbol = Symbol.Create("SPY", SecurityType.Equity, Market.USA);
            var window = new WLScoreCardExcursionWindow();
            window.Add(ExcursionBar(9, 10, 100m, 110m, 90m, 100m));
            window.BeginEpisode(1, 2m);

            var closedField = typeof(WLStrategyBase).GetField(
                "_wlScoreCardClosedQuantities", BindingFlags.Instance | BindingFlags.NonPublic);
            var isNewHold = typeof(WLStrategyBase).GetMethod(
                "IsNewScoreCardHold", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(closedField);
            Assert.IsNotNull(isNewHold);
            var closedQuantities = (Dictionary<Symbol, decimal>)closedField.GetValue(algorithm);

            bool IsNew(decimal closed, decimal holding)
            {
                closedQuantities.Clear();
                if (closed > 0m)
                {
                    closedQuantities[symbol] = closed;
                }
                return (bool)isNewHold.Invoke(algorithm, new object[] { window, symbol, holding });
            }

            Assert.IsFalse(IsNew(0m, 2m), "the same hold simply continues");
            Assert.IsFalse(IsNew(1m, 1m), "a partial exit leaves the same hold open");
            Assert.IsTrue(IsNew(2m, 2m), "a full close and a fresh same-side entry are a new hold");
            Assert.IsTrue(IsNew(2m, -2m), "a reversal is a new hold");

            // A pyramid is one hold of four however many tranches it has: closing two of them stays in
            // the same hold, and only closing every unit that was open ends it.
            window.BeginEpisode(1, 2m);
            window.ObserveOpenQuantity(4m);
            Assert.IsFalse(IsNew(2m, 2m), "a partial close of a pyramided hold is not a new hold");
            Assert.IsFalse(IsNew(3m, 1m), "the tranche still open keeps the hold");
            Assert.IsTrue(IsNew(4m, 2m), "closing every unit that was open and re-entering is a new hold");
            Assert.IsTrue(IsNew(5m, -1m), "an over-close into the other side is a new hold");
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
        public void ScoreCardWritesTheFourArtifactsOnlyAtCompletion()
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
            Assert.AreEqual(4, store.Saves);
            Assert.IsTrue(store.ContainsKey("wl-scorecard/equity-drawdown.json"));
            Assert.IsTrue(store.ContainsKey("wl-scorecard/closed-trades.json"));
            Assert.IsTrue(store.ContainsKey("wl-scorecard/nsf-positions.json"));
            Assert.IsTrue(store.ContainsKey("wl-scorecard/period-returns.json"));
            var tradesJson = System.Text.Encoding.UTF8.GetString(store.ReadBytes("wl-scorecard/closed-trades.json"));
            StringAssert.Contains("\"Direction\"", tradesJson, "the exported trade rows carry the side");
            Assert.IsNotNull(algorithm.Report);
            Assert.AreEqual(5, algorithm.Report.EquityAndDrawdownCurve.Count, "per-slice sampling is preserved");

            var afterFirst = store.Saves;
            algorithm.Complete();
            Assert.AreEqual(afterFirst, store.Saves);
        }

        [Test]
        public void PyramidedPartialCloseKeepsTheSurvivingTranchesExcursionWindow()
        {
            // A pyramid opens two units and adds two more, then closes two of them while two stay open.
            // The surviving two units are the tranche that entered with the add, so their later row must
            // measure bars from its own entry onwards - including the interior bar between the add and
            // the partial close, which only a window that survived the partial close still holds.
            var algorithm = new ExcursionProbe();
            algorithm.Initialize();
            algorithm.SetFinishedWarmingUp();
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            var day = Utc(2024, 1, 8).AddHours(21);

            algorithm.SetHolding(2m);
            algorithm.FeedDay(day, 100m, 102m, 99m, 100m, 10000m);
            algorithm.SetHolding(4m);
            algorithm.FeedDay(day.AddDays(1), 100m, 103m, 98m, 100m, 10000m);
            // The only bar whose 90 low the surviving tranche was ever exposed to.
            algorithm.FeedDay(day.AddDays(2), 100m, 101m, 90m, 100m, 10000m);

            InjectClosedTrade(algorithm, day, day.AddDays(3), 100m, 100m, 2m, "probe-pyramid-first");
            algorithm.SetHolding(2m);
            algorithm.FeedDay(day.AddDays(3), 100m, 101m, 96m, 100m, 10000m);
            algorithm.FeedDay(day.AddDays(4), 100m, 105m, 97m, 100m, 10000m);

            InjectClosedTrade(algorithm, day.AddDays(1), day.AddDays(5), 100m, 105m, 2m, "probe-pyramid-survivor");
            algorithm.SetHolding(0m);
            algorithm.FeedDay(day.AddDays(5), 105m, 106m, 104m, 105m, 10000m);
            algorithm.Complete();

            var survivor = algorithm.Report.ClosedTrades
                .Single(row => row.EntryTimeUtc == day.AddDays(1));
            // Two units, multiplier 1, USD account: two account-currency units per price point. The probe
            // trade carries no order ids, so only the interior bars of the window are attributed: the 90
            // low after the add is the worst price the surviving tranche saw, and the 105 high before its
            // exit is the best.
            Assert.AreEqual(-20m, survivor.Mae, "the 90 low printed while the surviving tranche was open");
            Assert.AreEqual(10m, survivor.Mfe, "the best interior bar high of that window");

            var tradesJson = System.Text.Encoding.UTF8.GetString(store.ReadBytes("wl-scorecard/closed-trades.json"));
            StringAssert.Contains("\"Mae\":-20", tradesJson);
        }

        [Test]
        public void ScoreCardTradeRowsCarryBarsDerivedExcursions()
        {
            var algorithm = new ExcursionProbe();
            algorithm.Initialize();
            algorithm.SetFinishedWarmingUp();
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);

            // Daily bars. The entry bar is deliberately wide: a row that counted it would report the
            // 50/200 range instead of the 94/112 range the position was certainly exposed to.
            var entryBarEnd = Utc(2024, 1, 2).AddHours(21);
            var interiorBarEnd = Utc(2024, 1, 3).AddHours(21);
            var exitBarEnd = Utc(2024, 1, 4).AddHours(21);
            algorithm.SetHolding(2m);
            algorithm.FeedDay(entryBarEnd, 100m, 200m, 50m, 100m, 10000m);
            algorithm.FeedDay(interiorBarEnd, 100m, 112m, 94m, 104m, 10000m);
            algorithm.FeedDay(exitBarEnd, 104m, 108m, 96m, 103m, 10000m);
            algorithm.SetHolding(0m);

            InjectClosedTrade(algorithm, entryBarEnd, exitBarEnd, 100m, 103m, 2m);
            algorithm.Complete();

            var row = algorithm.Report.ClosedTrades.Single();
            // Two shares, multiplier 1, USD account: 2 account-currency units per price point. The
            // probe trade carries no order ids, so no bar range is attributed and only the interior
            // bar the position was certainly exposed to counts.
            Assert.AreEqual(-12m, row.Mae, "worst move is the interior bar low against a 100 entry");
            Assert.AreEqual(24m, row.Mfe, "best move is the interior bar high against a 100 entry");
            Assert.AreEqual(-6m, row.MaePercent);
            Assert.AreEqual(12m, row.MfePercent);

            var tradesJson = System.Text.Encoding.UTF8.GetString(store.ReadBytes("wl-scorecard/closed-trades.json"));
            StringAssert.Contains("\"Mae\":-12", tradesJson);
            StringAssert.Contains("\"Mfe\":24", tradesJson);
            StringAssert.Contains("\"MaePercent\":-6", tradesJson);
            StringAssert.Contains("\"MfePercent\":12", tradesJson);
        }

        [Test]
        public void SameSliceRoundTripDerivesBothExcursionsFromItsFills()
        {
            // A trade opened and closed inside one delivered slice never has a window, because the
            // position is already flat when the slice is sampled. Its excursions still come from its
            // two fills, with no bar range, as the readme defines for a same-bar round trip.
            var algorithm = new ExcursionProbe();
            algorithm.Initialize();
            algorithm.SetFinishedWarmingUp();
            var store = new CountingObjectStore();
            algorithm.SetObjectStore(store);
            var barEnd = Utc(2024, 1, 2).AddHours(21);

            // The bar's own 200/50 range must not reach a row that never held it.
            algorithm.FeedDay(barEnd, 100m, 200m, 50m, 104m, 10000m);
            Assert.AreEqual(0, algorithm.ScoreCardWindows.Count, "no window is kept for a flat symbol");

            InjectClosedTrade(algorithm, barEnd, barEnd, 100m, 104m, 2m);
            algorithm.Complete();

            var row = algorithm.Report.ClosedTrades.Single();
            Assert.AreEqual(0m, row.Mae, "the entry fill is the worst price this round trip saw");
            Assert.AreEqual(8m, row.Mfe, "the exit fill is the best price, two shares at 4 points");
            Assert.AreEqual(0m, row.MaePercent);
            Assert.AreEqual(4m, row.MfePercent);

            var tradesJson = System.Text.Encoding.UTF8.GetString(store.ReadBytes("wl-scorecard/closed-trades.json"));
            StringAssert.Contains("\"Mae\":0", tradesJson);
            StringAssert.Contains("\"Mfe\":8", tradesJson);
            Assert.IsFalse(tradesJson.Contains("\"Mae\":null"), "a same-slice round trip is not unavailable");
        }

        [Test]
        public void SameSliceRoundTripLossIsMeasuredFromTheFills()
        {
            // The same path in the other direction: a round trip that loses still reports both extremes.
            var algorithm = new ExcursionProbe();
            algorithm.Initialize();
            algorithm.SetFinishedWarmingUp();
            var symbol = Symbol.Create("SPY", SecurityType.Equity, Market.USA);
            var barEnd = Utc(2024, 1, 3).AddHours(21);
            algorithm.FeedDay(barEnd, 100m, 120m, 60m, 98m, 10000m);

            var closedTrades = (List<Trade>)typeof(TradeBuilder)
                .GetField("_closedTrades", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(algorithm.TradeBuilder);
            closedTrades.Add(new Trade
            {
                Id = "probe-same-slice-short",
                Symbols = new List<Symbol> { symbol },
                Direction = TradeDirection.Short,
                Quantity = 1m,
                EntryTime = barEnd,
                ExitTime = barEnd,
                EntryPrice = 100m,
                ExitPrice = 103m,
                ProfitLoss = -3m,
                TotalFees = 0m
            });
            algorithm.Complete();

            var row = algorithm.Report.ClosedTrades.Single();
            Assert.AreEqual(-3m, row.Mae, "a short is hurt by the higher exit fill");
            Assert.AreEqual(0m, row.Mfe, "the entry fill is the best price it saw");
            Assert.AreEqual(-3m, row.MaePercent);
            Assert.AreEqual(0m, row.MfePercent);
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
                SetAlgorithmId(nameof(ScoreCardSamplingProbe));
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

        /// <summary>
        /// ScoreCard probe with a real SPY security, so trade conversion can resolve the symbol's
        /// multiplier, conversion rate and exchange time zone the way an engine run does.
        /// </summary>
        private sealed class ExcursionProbe : WLStrategyBase
        {
            public WLBacktestReport Report => WLBacktestReport;

            public void Complete()
            {
                OnEndOfAlgorithm();
            }

            /// <summary>Test view of the retained excursion windows.</summary>
            public Dictionary<Symbol, WLScoreCardExcursionWindow> ScoreCardWindows =>
                (Dictionary<Symbol, WLScoreCardExcursionWindow>)typeof(WLStrategyBase)
                    .GetField("_wlScoreCardWindows", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(this);

            /// <summary>Test hook for the flat and reversal release pass.</summary>
            public void CloseScoreCardWindowsForTest()
            {
                _ = typeof(WLStrategyBase)
                    .GetMethod("CloseScoreCardWindows", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(this, null);
            }

            /// <summary>Simulates the net position a closed trade represents, without placing orders.</summary>
            public void SetHolding(decimal quantity)
            {
                var symbol = QuantConnect.Symbol.Create("SPY", SecurityType.Equity, QuantConnect.Market.USA);
                Securities[symbol].Holdings.SetHoldings(100m, quantity);
            }

            /// <summary>Delivers one daily bar that ends at the supplied UTC stamp.</summary>
            public void FeedDay(
                DateTime utcBarEnd, decimal open, decimal high, decimal low, decimal close, decimal cash)
            {
                SetCash(cash);
                var symbol = QuantConnect.Symbol.Create("SPY", SecurityType.Equity, QuantConnect.Market.USA);
                var period = TimeSpan.FromDays(1);
                var endLocal = Instant.FromDateTimeUtc(utcBarEnd)
                    .InZone(Securities[symbol].Exchange.TimeZone).LocalDateTime.ToDateTimeUnspecified();
                var start = endLocal - period;
                var bar = new TradeBar(start, symbol, open, high, low, close, 100m, period);
                var slice = new Slice(start, new BaseData[] { bar }, utcBarEnd);
                SetDateTime(utcBarEnd);
                SetCurrentSlice(slice);
                OnData(slice);
                ((IBacktestSliceHooks)this).AfterClosingScan(slice);
            }

            public override void Initialize()
            {
                SetAlgorithmId(nameof(ExcursionProbe));
                SetCash(10000m);
                SubscriptionManager.SetDataManager(new DataManagerStub(this));
                AddEquity("SPY", Resolution.Daily);
                EnableWLScoreCard(new WLScoreCardOptions());
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
            }
        }

        private static void InjectClosedTrade(
            WLStrategyBase algorithm, DateTime entry, DateTime exit,
            decimal entryPrice, decimal exitPrice, decimal quantity, string id = "probe-excursion")
        {
            var closedTrades = (List<Trade>)typeof(TradeBuilder)
                .GetField("_closedTrades", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(algorithm.TradeBuilder);
            closedTrades.Add(new Trade
            {
                Id = id,
                Symbols = new List<Symbol> { Symbol.Create("SPY", SecurityType.Equity, Market.USA) },
                Direction = TradeDirection.Long,
                Quantity = quantity,
                EntryTime = entry,
                ExitTime = exit,
                EntryPrice = entryPrice,
                ExitPrice = exitPrice,
                ProfitLoss = 6m,
                TotalFees = 0m
            });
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

        private static DateTime Hour(int hour)
        {
            return new DateTime(2024, 1, 2).AddHours(hour);
        }

        private static WLScoreCardBar ExcursionBar(
            int startHour, int endHour, decimal open, decimal high, decimal low, decimal close,
            bool fillForward = false)
        {
            return new WLScoreCardBar(
                Hour(startHour), Hour(endHour), fillForward, open, high, low, close);
        }

        private static WLScoreCardTrade ExcursionTrade(string direction, decimal quantity, decimal entryPrice)
        {
            return new WLScoreCardTrade(
                "SPY", Hour(9), Hour(10), quantity, entryPrice, entryPrice, 0m, 0m, 0m, 1, direction);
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
