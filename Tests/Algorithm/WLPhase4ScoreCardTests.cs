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
using NodaTime;
using QuantConnect.Algorithm.WLStyle;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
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

        private static WLScoreCardTrade Trade(DateTime entry, decimal profit)
        {
            return new WLScoreCardTrade("SPY", entry, entry.AddDays(2), 1m, 10m, 10m + profit,
                0m, 100m, profit, 2);
        }

        private static DateTime Utc(int year, int month, int day)
        {
            return new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);
        }
    }
}
