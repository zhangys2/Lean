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
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using NodaTime;
using NUnit.Framework;
using QuantConnect.Algorithm.WLStyle;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
    [SuppressMessage("Design", "CA1515", Justification = "NUnit test fixture discovery requires a public fixture.")]
    public class WLPeriodReturnsTests
    {
        [Test]
        public void CalculateUsesLastObservationInEachMonthAndPreviousCalendarClose()
        {
            var input = CreateInput(
                new DateTime(2024, 1, 15),
                new DateTime(2024, 3, 20, 23, 59, 59),
                new[]
                {
                    Point(2024, 1, 20, 110m),
                    Point(2024, 1, 31, 120m),
                    Point(2024, 2, 15, 132m),
                    Point(2024, 3, 1, 126m)
                },
                diagnostics: new WLPeriodSamplingDiagnostics { EligiblePointCount = 4, WarmupSliceCount = 3, MissingBarSliceCount = 4, FillForwardOnlySliceCount = 5 });

            var artifact = WLPeriodReturns.Calculate(input);

            Assert.That(artifact.ObservedStartTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 1, 20))));
            Assert.That(artifact.ObservedEndTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 3, 1))));
            Assert.That(artifact.Monthly.Rows.Count, Is.EqualTo(3));
            Assert.That(artifact.Monthly.Availability, Is.EqualTo("partial"));
            Assert.That(artifact.Annual.Availability, Is.EqualTo("partial"));
            var year = artifact.Annual.Rows.Single();
            Assert.That(year.IsPartial, Is.True);
            Assert.That(year.Return, Is.EqualTo(0.26m));
            Assert.That(year.Warnings, Is.Empty);
            var january = artifact.Monthly.Rows[0];
            Assert.That(january.PeriodStart, Is.EqualTo(new DateOnly(2024, 1, 1)));
            Assert.That(january.PeriodEnd, Is.EqualTo(new DateOnly(2024, 1, 31)));
            Assert.That(january.CloseTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 1, 31))));
            Assert.That(january.CloseEquity, Is.EqualTo(120m));
            Assert.That(january.PreviousCloseEquity, Is.EqualTo(100m));
            Assert.That(january.PreviousCloseTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 1, 15))));
            Assert.That(january.Return, Is.EqualTo(0.2m));
            Assert.That(january.Reason, Is.Null);

            var february = artifact.Monthly.Rows[1];
            Assert.That(february.CloseEquity, Is.EqualTo(132m));
            Assert.That(february.PreviousCloseTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 1, 31))));
            Assert.That(february.PreviousCloseEquity, Is.EqualTo(120m));
            Assert.That(february.Return, Is.EqualTo(0.1m));

            var march = artifact.Monthly.Rows[2];
            Assert.That((january.IsPartial, february.IsPartial, march.IsPartial), Is.EqualTo((true, false, true)));
            Assert.That(march.CloseEquity, Is.EqualTo(126m));
            Assert.That(march.PreviousCloseTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 2, 15))));
            Assert.That(march.PreviousCloseEquity, Is.EqualTo(132m));
            Assert.That(march.Return, Is.EqualTo(126m / 132m - 1m));
        }

        [Test]
        public void CalculateMarksMissingMonthsWithoutChainingAcrossGaps()
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 5, 31, 23, 59, 59),
                new[]
                {
                    Point(2024, 1, 31, 110m),
                    Point(2024, 4, 30, 121m),
                    Point(2024, 5, 31, 133.1m)
                }));

            var rows = artifact.Monthly.Rows;
            Assert.That(rows.Count, Is.EqualTo(5));
            Assert.That(rows[0].Return, Is.EqualTo(0.1m));
            Assert.That(rows[1].Return, Is.Null);
            Assert.That(rows[1].Reason, Is.EqualTo("missing-current-close"));
            Assert.That(rows[2].Return, Is.Null);
            Assert.That(rows[2].Reason, Is.EqualTo("missing-current-close"),
                "missing current close takes precedence when both closes are absent");
            Assert.That(rows[3].Return, Is.Null);
            Assert.That(rows[3].Reason, Is.EqualTo("missing-previous-close"));
            Assert.That(rows[3].PreviousCloseEquity, Is.Null);
            Assert.That(rows[3].CloseEquity, Is.EqualTo(121m));
            Assert.That(rows[4].PreviousCloseEquity, Is.EqualTo(121m));
            Assert.That(rows[4].Return, Is.EqualTo(0.1m));
            Assert.That(artifact.Monthly.Availability, Is.EqualTo("partial"));
            Assert.That(artifact.Annual.Availability, Is.EqualTo("partial"));
            Assert.That(artifact.Annual.Rows.Single().Return, Is.EqualTo(0.331m));
            AssertWarnings(artifact.Annual.Rows.Single(), "interior-gap", "reconciliation-exception");
        }

        [TestCase(2023, 28)]
        [TestCase(2024, 29)]
        public void CalculateMissingFebruaryCloseTakesPrecedenceOverNegativeJanuaryClose(int year, int lastDay)
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(year, 1, 1), new DateTime(year, 2, lastDay),
                new[] { Point(year, 1, 31, -10m) }, startingEquityTimeUtc: new DateTimeOffset(Utc(year, 1, 1))));

            var february = artifact.Monthly.Rows[1];
            Assert.That(february.PeriodEnd, Is.EqualTo(new DateOnly(year, 2, lastDay)));
            Assert.That(february.PreviousCloseEquity, Is.EqualTo(-10m));
            Assert.That(february.Return, Is.Null);
            Assert.That(february.Reason, Is.EqualTo("missing-current-close"));
        }

        [Test]
        public void CalculateUsesNonPositivePreviousEquityAsNaAndAdvancesDenominator()
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 5, 31, 23, 59, 59),
                new[]
                {
                    Point(2024, 1, 31, -10m),
                    Point(2024, 2, 28, 20m),
                    Point(2024, 3, 31, 0m),
                    Point(2024, 4, 30, 10m),
                    Point(2024, 5, 31, 20m)
                }));

            var rows = artifact.Monthly.Rows;
            Assert.That(rows[0].Return, Is.EqualTo(-1.1m), "a negative current close is representable");
            Assert.That(rows[1].Reason, Is.EqualTo("non-positive-previous-equity"));
            Assert.That(rows[1].PreviousCloseEquity, Is.EqualTo(-10m));
            Assert.That(rows[1].CloseEquity, Is.EqualTo(20m));
            Assert.That(rows[2].PreviousCloseEquity, Is.EqualTo(20m));
            Assert.That(rows[2].Return, Is.EqualTo(-1m), "a zero current close is representable");
            Assert.That(rows[3].Reason, Is.EqualTo("non-positive-previous-equity"));
            Assert.That(rows[3].PreviousCloseEquity, Is.EqualTo(0m));
            Assert.That(rows[3].CloseEquity, Is.EqualTo(10m));
            Assert.That(rows[4].PreviousCloseEquity, Is.EqualTo(10m));
            Assert.That(rows[4].Return, Is.EqualTo(1m));
            Assert.That(artifact.Annual.Rows.Single().Return, Is.EqualTo(-0.8m));
            AssertWarnings(artifact.Annual.Rows.Single(), "non-positive-monthly-denominator", "reconciliation-exception");
        }

        [Test]
        public void CalculateZeroStartingEquityMakesOnlyFirstRowNa()
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 2, 29, 23, 59, 59),
                new[]
                {
                    Point(2024, 1, 31, 110m),
                    Point(2024, 2, 28, 121m)
                },
                startingEquity: 0m));

            Assert.That(artifact.Monthly.Rows[0].Return, Is.Null);
            Assert.That(artifact.Monthly.Rows[0].Reason, Is.EqualTo("non-positive-previous-equity"));
            Assert.That(artifact.Monthly.Rows[1].PreviousCloseEquity, Is.EqualTo(110m));
            Assert.That(artifact.Monthly.Rows[1].Return, Is.EqualTo(0.1m));
        }

        [Test]
        public void CalculateEmptyEquityInputIsExplicitlyUnavailable()
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 2, 29, 23, 59, 59),
                Array.Empty<WLScoreCardEquityPoint>()));

            Assert.That(artifact.Monthly.Availability, Is.EqualTo("unavailable"));
            Assert.That(artifact.Monthly.Reason, Is.EqualTo("no-eligible-observations"));
            Assert.That(artifact.Annual.Availability, Is.EqualTo("unavailable"));
            Assert.That(artifact.Annual.Reason, Is.EqualTo("no-eligible-observations"));
            Assert.That(artifact.Annual.Rows.Single().Reason, Is.EqualTo("missing-current-close"));
            var empty = artifact with { Monthly = artifact.Monthly with { Rows = [] }, StartingEquity = 0m };
            Assert.That(WLPeriodReturns.Reconcile(empty, 110m).Annual.Reason, Is.EqualTo("no-eligible-observations"));
            Assert.That(artifact.Monthly.Rows.Count, Is.EqualTo(2));
            Assert.That(artifact.Monthly.Rows.All(row => row.Return == null && row.Reason == "missing-current-close"), Is.True);
            Assert.That(artifact.ObservedStartTimeUtc, Is.Null);
            Assert.That(artifact.ObservedEndTimeUtc, Is.Null);
        }

        [Test]
        public void CalculateRejectsConfiguredStartAfterEnd()
        {
            var input = CreateInput(
                new DateTime(2024, 2, 1),
                new DateTime(2024, 1, 31, 23, 59, 59),
                new[] { Point(2024, 1, 15, 110m) });

            Assert.Throws<ArgumentException>(() => WLPeriodReturns.Calculate(input));
        }

        [TestCase(2024, 3, 10, 2, 30, false)]
        [TestCase(2024, 11, 3, 1, 30, false)]
        [TestCase(2024, 11, 3, 1, 30, true)]
        public void CalculateMarksAmbiguousConfiguredLocalBoundsUnavailable(
            int year, int month, int day, int hour, int minute, bool atEnd)
        {
            var boundary = new DateTime(year, month, day, hour, minute, 0);
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                atEnd ? boundary.Date.AddDays(-1) : boundary,
                atEnd ? boundary : boundary.Date.AddDays(2).AddTicks(-1),
                new[] { Point(year, month, atEnd ? day : day + 1, 110m) },
                DateTimeZoneProviders.Tzdb["America/New_York"]));

            Assert.That(artifact.Monthly.Availability, Is.EqualTo("unavailable"));
            Assert.That(artifact.Monthly.Reason, Is.EqualTo("ambiguous-configured-boundary"));
            Assert.That(artifact.ObservedStartTimeUtc, Is.EqualTo(artifact.ObservedEndTimeUtc).And.Not.Null);
            Assert.That(artifact.Monthly.Rows, Is.Empty);
            Assert.That(artifact.Annual.Availability, Is.EqualTo("unavailable"));
            Assert.That(artifact.Annual.Reason, Is.EqualTo(artifact.Monthly.Reason));
            Assert.That(artifact.Annual.Rows, Is.Empty);
        }

        [TestCase(0)]
        [TestCase(1)]
        public void CalculateMarksDuplicateOrOutOfOrderTimestampsUnavailable(int scenario)
        {
            var first = Point(2024, 1, 31, 110m);
            var second = scenario == 0 ? Point(2024, 1, 31, 120m) : Point(2024, 1, 30, 120m);

            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 2, 29, 23, 59, 59),
                new[] { first, second }));

            Assert.That(artifact.Monthly.Availability, Is.EqualTo("unavailable"));
            Assert.That(artifact.Monthly.Reason, Is.EqualTo("ambiguous-timestamps"));
            Assert.That(artifact.Monthly.Rows, Is.Empty);
            Assert.That(artifact.Annual.Availability, Is.EqualTo("unavailable"));
            Assert.That(artifact.Annual.Reason, Is.EqualTo(artifact.Monthly.Reason));
            Assert.That(artifact.Annual.Rows, Is.Empty);
            Assert.That(artifact.ObservedStartTimeUtc, Is.Null);
            Assert.That(artifact.ObservedEndTimeUtc, Is.Null);
        }

        [Test]
        public void CalculateRejectsNullCallerContracts()
        {
            var valid = CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 1, 31, 23, 59, 59),
                new[] { Point(2024, 1, 31, 110m) });

            Assert.Throws<ArgumentNullException>(() => WLPeriodReturns.Calculate(null));
            Assert.Throws<ArgumentNullException>(() => WLPeriodReturns.Calculate(valid with { Run = null }));
            Assert.Throws<ArgumentNullException>(() => WLPeriodReturns.Calculate(valid with { EquityPoints = null }));
            Assert.Throws<ArgumentNullException>(() => WLPeriodReturns.Calculate(valid with { RatioOptions = null }));
            Assert.Throws<ArgumentNullException>(() => WLPeriodReturns.Calculate(valid with { Run = valid.Run with { TimeZone = null } }));
            Assert.Throws<ArgumentNullException>(() => WLPeriodReturns.Calculate(valid with { Run = valid.Run with { Diagnostics = null } }));
            Assert.Throws<ArgumentNullException>(() => WLPeriodReturns.Calculate(valid with
            {
                RatioOptions = valid.RatioOptions with { MonthlyRiskFreeReturns = null }
            }));
            Assert.Throws<ArgumentNullException>(() => WLPeriodReturns.Calculate(valid with { Run = valid.Run with { AlgorithmId = null } }));
            Assert.Throws<ArgumentNullException>(() => WLPeriodReturns.Calculate(valid with { Run = valid.Run with { EnablementTimeZoneId = null } }));
            Assert.Throws<ArgumentNullException>(() => WLPeriodReturns.Calculate(valid with { Run = valid.Run with { TzdbVersion = null } }));
        }

        [TestCase("")]
        [TestCase(" \t")]
        public void CalculateRejectsBlankRunMetadata(string value)
        {
            var valid = CreateInput(new DateTime(2024, 1, 1), new DateTime(2024, 1, 31), new[] { Point(2024, 1, 31, 110m) });
            Assert.Throws<ArgumentException>(() => WLPeriodReturns.Calculate(valid with { Run = valid.Run with { AlgorithmId = value } }));
            Assert.Throws<ArgumentException>(() => WLPeriodReturns.Calculate(valid with { Run = valid.Run with { EnablementTimeZoneId = value } }));
            Assert.Throws<ArgumentException>(() => WLPeriodReturns.Calculate(valid with { Run = valid.Run with { TzdbVersion = value } }));
        }

        [Test]
        public void CalculateRejectsNegativeStartingEquityAndZonedLocalBounds()
        {
            var points = new[] { Point(2024, 1, 31, 110m) };
            Assert.Throws<ArgumentOutOfRangeException>(() => WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 1, 31, 23, 59, 59),
                points,
                startingEquity: -1m)));
            Assert.Throws<ArgumentException>(() => WLPeriodReturns.Calculate(CreateInput(
                Utc(2024, 1, 1),
                new DateTime(2024, 1, 31, 23, 59, 59),
                points)));
        }

        [Test]
        public void CalculateTimezoneChangeAfterEnablementIsUnavailable()
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 1, 31, 23, 59, 59),
                new[] { Point(2024, 1, 31, 110m) },
                enablementTimeZoneId: "America/New_York"));

            Assert.That(artifact.Monthly.Availability, Is.EqualTo("unavailable"));
            Assert.That(artifact.Monthly.Reason, Is.EqualTo("timezone-changed-after-enablement"));
            Assert.That(artifact.ObservedEndTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 1, 31))));
            Assert.That(artifact.Monthly.Rows, Is.Empty);
            Assert.That(artifact.Annual.Availability, Is.EqualTo("unavailable"));
            Assert.That(artifact.Annual.Reason, Is.EqualTo(artifact.Monthly.Reason));
            Assert.That(artifact.Annual.Rows, Is.Empty);
        }

        [Test]
        public void CalculateUsesAlgorithmLocalMonthsAndPreservesRatioInputs()
        {
            var zone = DateTimeZoneProviders.Tzdb["America/Los_Angeles"];
            var riskFree = new Dictionary<DateTime, decimal>
            {
                [new DateTime(2024, 1, 1)] = 0.01m,
                [new DateTime(2024, 2, 1)] = 0.02m
            };
            var options = new WLPeriodRatioOptions(0.005m, riskFree);
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 2, 29, 23, 59, 59),
                new[]
                {
                    PointAt(Utc(2024, 2, 1).AddMinutes(30), 110m),
                    PointAt(Utc(2024, 2, 1).AddHours(2), 115m),
                    PointAt(Utc(2024, 2, 1).AddHours(8), 120m),
                    PointAt(Utc(2024, 2, 29).AddHours(23).AddMinutes(30), 132m)
                },
                zone,
                ratioOptions: options));

            var rows = artifact.Monthly.Rows;
            Assert.That(rows.Count, Is.EqualTo(2));
            Assert.That(rows[0].CloseTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 2, 1).AddHours(2))));
            Assert.That(rows[0].CloseEquity, Is.EqualTo(115m));
            Assert.That(rows[0].Return, Is.EqualTo(0.15m));
            Assert.That(rows[1].PreviousCloseTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 2, 1).AddHours(2))));
            Assert.That(rows[1].PreviousCloseEquity, Is.EqualTo(115m));
            Assert.That(rows[1].CloseEquity, Is.EqualTo(132m));
            Assert.That(rows[1].Return, Is.EqualTo(132m / 115m - 1m));
            Assert.That(artifact.Annual.Rows.Single().Return, Is.EqualTo(0.32m));
            Assert.That(artifact.RatioOptions.MonthlyMinimumAcceptableReturn, Is.EqualTo(0.005m));
            Assert.That(artifact.RatioOptions.MonthlyRiskFreeReturns[new DateTime(2024, 1, 1)], Is.EqualTo(0.01m));
            Assert.That(artifact.RatioOptions.MonthlyRiskFreeReturns[new DateTime(2024, 2, 1)], Is.EqualTo(0.02m));
        }

        [Test]
        public void CalculateAllowsRepeatedLocalTimeWhenUtcOrderIsStrict()
        {
            var zone = DateTimeZoneProviders.Tzdb["America/New_York"];
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 11, 1),
                new DateTime(2024, 11, 3, 23, 59, 59),
                new[]
                {
                    PointAt(Utc(2024, 11, 1).AddHours(12), 105m),
                    PointAt(Utc(2024, 11, 3).AddHours(5).AddMinutes(30), 110m),
                    PointAt(Utc(2024, 11, 3).AddHours(6).AddMinutes(30), 120m)
                },
                zone));

            var row = artifact.Monthly.Rows.Single();
            Assert.That(artifact.Monthly.Availability, Is.EqualTo("partial"));
            Assert.That(row.CloseTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 11, 3).AddHours(6).AddMinutes(30))));
            Assert.That(row.CloseEquity, Is.EqualTo(120m));
            Assert.That(row.Return, Is.EqualTo(0.2m));
            Assert.That(artifact.Annual.Availability, Is.EqualTo("partial"));
            Assert.That(artifact.Annual.Rows.Single().IsPartial, Is.True);
            Assert.That(artifact.Annual.Rows.Single().Return, Is.EqualTo(0.2m));
        }

        [Test]
        public void CalculateRealOracleMonthlyRowsReproducePublishedRatioInputs()
        {
            // EVD-018: compact month closes from the verified CutoverSmoke curve. Lean Start Equity
            // is an oracle assumption only; missing enablement metadata makes that run ineligible for backfill.
            var points = new[]
            {
                PointAt(Utc(2023, 12, 29).AddHours(21), 99966.213463991m),
                PointAt(Utc(2024, 1, 31).AddHours(21), 99703.842893513m),
                PointAt(Utc(2024, 2, 29).AddHours(21), 99434.74257983700m),
                PointAt(Utc(2024, 3, 28).AddHours(20), 99152.7426021720m),
                PointAt(Utc(2024, 4, 30).AddHours(20), 98821.2384825160m),
                PointAt(Utc(2024, 5, 31).AddHours(20), 98501.76437665700m),
                PointAt(Utc(2024, 6, 28).AddHours(20), 98239.93161184750m),
                PointAt(Utc(2024, 7, 31).AddHours(20), 97946.7662244195m),
                PointAt(Utc(2024, 8, 30).AddHours(20), 97607.17627486350m),
                PointAt(Utc(2024, 9, 30).AddHours(20), 97356.53382145200m),
                PointAt(Utc(2024, 10, 31).AddHours(20), 97033.1977322040m),
                PointAt(Utc(2024, 11, 29).AddHours(18), 96797.3589994520m),
                PointAt(Utc(2024, 12, 30).AddHours(21), 96510.9129188810m)
            };
            var zone = DateTimeZoneProviders.Tzdb["America/New_York"];

            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2023, 12, 28),
                new DateTime(2024, 12, 30, 23, 59, 59),
                points,
                zone,
                startingEquity: 100000m,
                startingEquityTimeUtc: new DateTimeOffset(Utc(2023, 12, 28))));

            Assert.That(artifact.Monthly.Rows.Count, Is.EqualTo(13));
            Assert.That(artifact.Monthly.Rows.All(row => row.Return.HasValue), Is.True);
            Assert.That(artifact.Monthly.Rows[0].Return, Is.EqualTo(-0.00033786536009m));
            Assert.That(artifact.Monthly.Rows[^1].Return.Value,
                Is.EqualTo(-0.002959234461888796578480153167m).Within(1e-24m));
            AssertPublishedRatios(artifact.Monthly.Rows);
            Assert.That(artifact.Annual.Rows.Select(row => row.Return),
                Is.EqualTo(new[] { -0.00033786536009m, -0.0345646836603913150509299911m }));
            Assert.That(artifact.Annual.Rows.All(row => row.IsPartial && row.Warnings.Count == 0), Is.True);

            var legacy = WLScoreCard.Calculate(new WLScoreCardInput(
                100000m,
                points,
                Array.Empty<WLScoreCardTrade>(),
                AlgorithmTimeZone: zone));
            Assert.That((double)legacy.SharpeRatio.Value, Is.EqualTo(-11.9482359214714).Within(1e-12));
            Assert.That((double)legacy.SortinoRatio.Value, Is.EqualTo(-3.33705709806385).Within(1e-12));
        }

        private static void AssertPublishedRatios(IReadOnlyList<WLPeriodReturnRow> rows)
        {
            var values = rows.Select(row => row.Return.Value).ToArray();
            var mean = values.Average();
            var variance = values.Sum(value => (value - mean) * (value - mean)) / (values.Length - 1);
            var sharpe = (double)(12m * mean / (decimal)Math.Sqrt((double)variance * 12d));
            var downside = Math.Sqrt((double)values.Where(value => value < 0m).Average(value => value * value));
            var sortino = Math.Sqrt(12d) * (double)mean / downside;
            Assert.That(sharpe, Is.EqualTo(-11.9482359214714).Within(1e-12));
            Assert.That(sortino, Is.EqualTo(-3.33705709806385).Within(1e-12));
        }

        [TestCase(1, true)]
        [TestCase(1, false)]
        [TestCase(0, true)]
        public void CalculateCarriesIdentityBoundsAndDiagnostics(int nonIncreasingCount, bool includeRejectedRow)
        {
            var diagnostics = new WLPeriodSamplingDiagnostics
            {
                EligiblePointCount = 2,
                WarmupSliceCount = 3,
                MissingBarSliceCount = 4,
                FillForwardOnlySliceCount = 5,
                NonIncreasingTimestampCount = nonIncreasingCount,
                RejectedTimestamps = includeRejectedRow
                    ? new[] { new WLPeriodRejectedTimestamp(Utc(2024, 1, 19), "out-of-order") }
                    : Array.Empty<WLPeriodRejectedTimestamp>()
            };
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 15),
                new DateTime(2024, 1, 31, 23, 59, 59),
                new[]
                {
                    Point(2024, 1, 20, 110m),
                    Point(2024, 1, 31, 120m)
                },
                diagnostics: diagnostics));

            Assert.That(artifact.SchemaVersion, Is.EqualTo(1));
            Assert.That(artifact.AlgorithmId, Is.EqualTo("algorithm-id"));
            Assert.That(artifact.StudioRunId, Is.EqualTo("studio-run-id"));
            Assert.That(artifact.Provenance, Is.EqualTo("ScoreCard"));
            Assert.That(artifact.TimeZoneId, Is.EqualTo("UTC"));
            Assert.That(artifact.EnablementTimeZoneId, Is.EqualTo("UTC"));
            Assert.That(artifact.TzdbVersion, Is.EqualTo("test-tzdb"));
            Assert.That(artifact.ConfiguredStartLocal, Is.EqualTo(new DateTime(2024, 1, 15)));
            Assert.That(artifact.ConfiguredEndLocal, Is.EqualTo(new DateTime(2024, 1, 31, 23, 59, 59)));
            Assert.That(artifact.StartingEquity, Is.EqualTo(100m));
            Assert.That(artifact.StartingEquityTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 1, 15))));
            Assert.That(artifact.Monthly.Availability, Is.EqualTo("unavailable"));
            Assert.That(artifact.Monthly.Reason, Is.EqualTo("ambiguous-timestamps"));
            Assert.That(artifact.Monthly.Rows, Is.Empty);
            Assert.That(artifact.Annual.Availability, Is.EqualTo("unavailable"));
            Assert.That(artifact.Annual.Reason, Is.EqualTo(artifact.Monthly.Reason));
            Assert.That(artifact.Annual.Rows, Is.Empty);
            Assert.That(artifact.ObservedStartTimeUtc, Is.Null);
            Assert.That(artifact.ObservedEndTimeUtc, Is.Null);
            Assert.That(artifact.Diagnostics, Is.SameAs(diagnostics));
            Assert.That(artifact.Monthly.Unit, Is.EqualTo("fraction"));
        }

        [Test]
        public void CalculateTimezoneFixtureChangesMonthlyRatioAvailability()
        {
            var points = new[]
            {
                PointAt(Utc(2024, 2, 1).AddMinutes(30), 110m),
                PointAt(Utc(2024, 2, 1).AddHours(2), 110m),
                PointAt(Utc(2024, 2, 1).AddHours(18), 120m)
            };
            var losAngeles = DateTimeZoneProviders.Tzdb["America/Los_Angeles"];

            var utcArtifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 2, 1),
                new DateTime(2024, 2, 29, 23, 59, 59),
                points));
            var localArtifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 2, 29, 23, 59, 59),
                points,
                losAngeles));

            Assert.That(utcArtifact.Monthly.Rows.Count, Is.EqualTo(1));
            Assert.That(localArtifact.Monthly.Rows.Count, Is.EqualTo(2));
            Assert.That(localArtifact.Monthly.Rows[0].Return, Is.EqualTo(0.1m));
            Assert.That(localArtifact.Monthly.Rows[1].Return, Is.EqualTo(120m / 110m - 1m));
            var utcLegacy = WLScoreCard.Calculate(new WLScoreCardInput(
                100m, points, Array.Empty<WLScoreCardTrade>(), AlgorithmTimeZone: DateTimeZone.Utc));
            var localLegacy = WLScoreCard.Calculate(new WLScoreCardInput(
                100m, points, Array.Empty<WLScoreCardTrade>(), AlgorithmTimeZone: losAngeles));
            Assert.That(utcLegacy.SharpeRatio, Is.Null);
            Assert.That(localLegacy.SharpeRatio, Is.Not.Null);
        }

        [Test]
        public void CalculateNoNumericRowsUsesDocumentedSeriesReason()
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 1, 31, 23, 59, 59),
                new[] { Point(2024, 1, 31, 110m) },
                startingEquity: 0m));

            Assert.That(artifact.Monthly.Availability, Is.EqualTo("unavailable"));
            Assert.That(artifact.Monthly.Reason, Is.EqualTo("no-numeric-period-returns"));
            Assert.That(artifact.Monthly.Rows.Single().Reason, Is.EqualTo("non-positive-previous-equity"));
            Assert.That(artifact.Annual.Availability, Is.EqualTo("unavailable"));
            Assert.That(artifact.Annual.Reason, Is.EqualTo("no-numeric-period-returns"));
            Assert.That(artifact.Annual.Rows.Single().Reason, Is.EqualTo("non-positive-previous-equity"));
        }

        [Test]
        public void CalculateRejectsNullCollectionElements()
        {
            var valid = CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 1, 31, 23, 59, 59),
                new[] { Point(2024, 1, 31, 110m) });

            Assert.Throws<ArgumentException>(() => WLPeriodReturns.Calculate(valid with
            {
                EquityPoints = new WLScoreCardEquityPoint[] { null }
            }));
            Assert.Throws<ArgumentNullException>(() => WLPeriodReturns.Calculate(valid with
            {
                Run = valid.Run with
                {
                    Diagnostics = valid.Run.Diagnostics with { RejectedTimestamps = null }
                }
            }));
            Assert.Throws<ArgumentException>(() => WLPeriodReturns.Calculate(valid with
            {
                Run = valid.Run with
                {
                    Diagnostics = valid.Run.Diagnostics with
                    {
                        RejectedTimestamps = new WLPeriodRejectedTimestamp[] { null }
                    }
                }
            }));
        }

        [Test]
        public void CalculateRejectsNonUtcKindsAndStartingOffsets()
        {
            var local = new WLScoreCardEquityPoint(
                DateTime.SpecifyKind(Utc(2024, 1, 31), DateTimeKind.Local), 110m, true);
            var unspecified = new WLScoreCardEquityPoint(
                DateTime.SpecifyKind(Utc(2024, 1, 31), DateTimeKind.Unspecified), 110m, true);
            Assert.Throws<ArgumentException>(() => WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1), new DateTime(2024, 1, 31, 23, 59, 59), new[] { local })));
            Assert.Throws<ArgumentException>(() => WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1), new DateTime(2024, 1, 31, 23, 59, 59), new[] { unspecified })));

            var valid = CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 1, 31, 23, 59, 59),
                new[] { Point(2024, 1, 31, 110m) });
            Assert.Throws<ArgumentException>(() => WLPeriodReturns.Calculate(valid with
            {
                StartingEquityTimeUtc = new DateTimeOffset(2024, 1, 15, 0, 0, 0, TimeSpan.FromHours(14))
            }));
        }

        [TestCase(DateTimeKind.Local, "out-of-order")]
        [TestCase(DateTimeKind.Unspecified, "out-of-order")]
        [TestCase(DateTimeKind.Utc, null)]
        [TestCase(DateTimeKind.Utc, "")]
        [TestCase(DateTimeKind.Utc, " \t")]
        public void CalculateRejectsInvalidRejectedTimestamps(DateTimeKind kind, string reason)
        {
            var diagnostics = new WLPeriodSamplingDiagnostics
            {
                EligiblePointCount = 1,
                NonIncreasingTimestampCount = 2,
                RejectedTimestamps = new[]
                {
                    new WLPeriodRejectedTimestamp(Utc(2024, 1, 19), "out-of-order"),
                    new WLPeriodRejectedTimestamp(DateTime.SpecifyKind(Utc(2024, 1, 18), kind), reason)
                }
            };
            Assert.Throws<ArgumentException>(() => WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1), new DateTime(2024, 1, 31), new[] { Point(2024, 1, 31, 110m) },
                diagnostics: diagnostics)));
        }

        [Test]
        public void CalculateRejectsNegativeDiagnosticCounters()
        {
            var valid = CreateInput(new DateTime(2024, 1, 1), new DateTime(2024, 1, 31), new[] { Point(2024, 1, 31, 110m) });
            void AssertRejected(WLPeriodSamplingDiagnostics diagnostics) =>
                Assert.Throws<ArgumentOutOfRangeException>(() => WLPeriodReturns.Calculate(
                    valid with { Run = valid.Run with { Diagnostics = diagnostics } }));

            var counts = new WLPeriodSamplingDiagnostics { EligiblePointCount = 1 };
            AssertRejected(counts with { EligiblePointCount = -1 });
            AssertRejected(counts with { WarmupSliceCount = -1 });
            AssertRejected(counts with { MissingBarSliceCount = -1 });
            AssertRejected(counts with { FillForwardOnlySliceCount = -1 });
            AssertRejected(counts with { NonIncreasingTimestampCount = -1 });
        }

        [Test]
        public void CalculateRejectsEnablementAfterFirstObservation()
        {
            var input = CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 1, 31, 23, 59, 59),
                new[] { Point(2024, 1, 31, 110m) },
                startingEquityTimeUtc: new DateTimeOffset(Utc(2024, 2, 1)));

            Assert.Throws<ArgumentException>(() => WLPeriodReturns.Calculate(input));
        }

        [Test]
        public void CalculateDecimalOverflowIsCallerContractError()
        {
            var input = CreateInput(
                new DateTime(2024, 1, 1),
                new DateTime(2024, 1, 31, 23, 59, 59),
                new[] { Point(2024, 1, 31, decimal.MaxValue) },
                startingEquity: 1e-28m);

            Assert.Throws<ArgumentOutOfRangeException>(() => WLPeriodReturns.Calculate(input));
        }

        [Test]
        public void CalculateHandlesTerminalCalendarMonth()
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(9999, 12, 1),
                DateTime.MaxValue,
                new[] { PointAt(Utc(9999, 12, 31).AddHours(23), 110m) }));

            var row = artifact.Monthly.Rows.Single();
            Assert.That(row.PeriodStart, Is.EqualTo(new DateOnly(9999, 12, 1)));
            Assert.That(row.PeriodEnd, Is.EqualTo(new DateOnly(9999, 12, 31)));
            Assert.That(row.Return, Is.EqualTo(0.1m));
            var year = artifact.Annual.Rows.Single();
            Assert.That(year.PeriodStart, Is.EqualTo(new DateOnly(9999, 1, 1)));
            Assert.That(year.PeriodEnd, Is.EqualTo(DateOnly.MaxValue));
            Assert.That(year.Return, Is.EqualTo(0.1m));
        }

        [Test]
        public void CalendarClosesAndObservedBoundsAreNotClippedToConfiguredDates()
        {
            var input = CreateInput(new DateTime(2024, 11, 15), new DateTime(2024, 12, 20),
                new[] { Point(2024, 11, 10, 110m), Point(2024, 12, 25, 132m) });
            var artifact = WLPeriodReturns.Calculate(input);
            Assert.That(artifact.ObservedStartTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 11, 10))));
            Assert.That(artifact.ObservedEndTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2024, 12, 25))));
            Assert.That(artifact.Monthly.Rows[0].CloseEquity, Is.EqualTo(110m));
            Assert.That(artifact.Monthly.Rows[1].CloseEquity, Is.EqualTo(132m));
            Assert.That(artifact.Annual.Rows.Single().CloseEquity, Is.EqualTo(132m));

            var later = WLPeriodReturns.Calculate(input with { EquityPoints = [.. input.EquityPoints, Point(2025, 1, 1, 150m)] });
            Assert.That(later.ObservedEndTimeUtc, Is.EqualTo(new DateTimeOffset(Utc(2025, 1, 1))));
            Assert.That(later.Annual.Rows.Single().Return, Is.EqualTo(0.32m));
            var november = WLPeriodReturns.Calculate(input with { Run = input.Run with { ConfiguredEndLocal = new DateTime(2024, 11, 30) } });
            Assert.That(november.Monthly.Rows.Single().CloseEquity, Is.EqualTo(110m));
            Assert.That(november.Annual.Rows.Single().CloseEquity, Is.EqualTo(132m));
            AssertWarnings(november.Annual.Rows.Single(), "missing-monthly-boundary", "reconciliation-exception");
        }

        [TestCase("America/Juneau", 1867, 10, 19, 0, true)]
        [TestCase("Pacific/Kwajalein", 1969, 9, 30, 12, false)]
        public void OnlyBackwardCalendarDatesInvalidateOrderedInstants(string zone, int year, int month, int day, int hour, bool backwards)
        {
            var time = Utc(year, month, day).AddHours(hour);
            var start = new DateTime(year, month, 1);
            var artifact = WLPeriodReturns.Calculate(CreateInput(start, start.AddMonths(1).AddDays(-1),
                new[] { PointAt(time, 110m), PointAt(time.AddHours(1), 120m) }, DateTimeZoneProviders.Tzdb[zone],
                startingEquityTimeUtc: new DateTimeOffset(time)));
            if (!backwards)
            {
                Assert.That(artifact.Monthly.Rows.Single().Return, Is.EqualTo(0.2m));
                Assert.That(artifact.Annual.Rows.Single().Return, Is.EqualTo(0.2m));
                return;
            }
            Assert.That(artifact.ObservedStartTimeUtc, Is.Null);
            Assert.That(artifact.ObservedEndTimeUtc, Is.Null);
            foreach (var series in new[] { artifact.Monthly, artifact.Annual })
            {
                Assert.That(series.Reason, Is.EqualTo("ambiguous-timestamps"));
                Assert.That(series.Rows, Is.Empty);
            }
        }

        [Test]
        public void YearClosesUseLocalMidnightAndActualEnablementAcrossLeapYear()
        {
            var midnight = Utc(2025, 1, 1).AddHours(8);
            var enabled = new DateTimeOffset(Utc(2024, 2, 15).AddHours(16));
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 2, 15), new DateTime(2025, 1, 2),
                new[] { Point(2024, 2, 29, 90m), PointAt(midnight.AddTicks(-1), 120m), PointAt(midnight, 132m) },
                DateTimeZoneProviders.Tzdb["America/Los_Angeles"], startingEquity: 80m, startingEquityTimeUtc: enabled));

            var years = artifact.Annual.Rows;
            Assert.That(years.Select(row => row.PeriodStart), Is.EqualTo(new[] { new DateOnly(2024, 1, 1), new DateOnly(2025, 1, 1) }));
            Assert.That(years.Select(row => row.PeriodEnd), Is.EqualTo(new[] { new DateOnly(2024, 12, 31), new DateOnly(2025, 12, 31) }));
            Assert.That(years[0].PreviousCloseTimeUtc, Is.EqualTo(enabled));
            Assert.That(years[0].PreviousCloseEquity, Is.EqualTo(80m));
            Assert.That(years[0].CloseTimeUtc, Is.EqualTo(new DateTimeOffset(midnight.AddTicks(-1))));
            Assert.That(years[0].Return, Is.EqualTo(0.5m));
            Assert.That(years[1].PreviousCloseTimeUtc, Is.EqualTo(years[0].CloseTimeUtc));
            Assert.That(years[1].PreviousCloseEquity, Is.EqualTo(120m));
            Assert.That(years[1].CloseTimeUtc, Is.EqualTo(new DateTimeOffset(midnight)));
            Assert.That(years[1].Return, Is.EqualTo(0.1m));
            Assert.That(years.All(row => row.IsPartial), Is.True);
            Assert.That(years[1].Warnings, Is.Empty);
        }

        [Test]
        public void FullLocalDatesAreAvailableRegardlessOfClockTimeOrTradingDays()
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1, 12, 0, 0), new DateTime(2024, 12, 31),
                Enumerable.Range(1, 12).Select(month => Point(2024, month, 20, 100m + month)).ToArray()));

            foreach (var series in new[] { artifact.Monthly, artifact.Annual })
            {
                Assert.That(series.Availability, Is.EqualTo("available"));
                Assert.That(series.Unit, Is.EqualTo("fraction"));
                Assert.That(series.Rows.All(row => !row.IsPartial && row.Warnings.Count == 0), Is.True);
            }
            Assert.That(artifact.Annual.Rows.Single().Return, Is.EqualTo(0.12m));
        }

        [Test]
        public void MissingYearsTakePrecedenceAndBreakTheDenominatorChain()
        {
            var years = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 12, 1), new DateTime(2028, 12, 31),
                new[] { Point(2024, 12, 31, -10m), Point(2027, 12, 31, 80m), Point(2028, 12, 31, 100m) })).Annual;

            Assert.That(years.Availability, Is.EqualTo("partial"));
            Assert.That(years.Rows.Select(row => row.Reason), Is.EqualTo(new[]
                { null, "missing-current-close", "missing-current-close", "missing-previous-close", null }));
            Assert.That(years.Rows.Select(row => row.Return), Is.EqualTo(new decimal?[] { -1.1m, null, null, null, 0.25m }));
            Assert.That(years.Rows[3].PreviousCloseTimeUtc, Is.Null);
            Assert.That(years.Rows[3].PreviousCloseEquity, Is.Null);
            Assert.That(years.Rows[4].PreviousCloseEquity, Is.EqualTo(80m));
            AssertWarnings(years.Rows[2], "missing-monthly-boundary", "interior-gap", "reconciliation-exception");
            var missing = WLPeriodReturns.Calculate(CreateInput(new DateTime(2024, 1, 1), new DateTime(2025, 1, 31),
                new[] { Point(2025, 1, 31, 100m) })).Annual.Rows;
            Assert.That(missing[0].Reason, Is.EqualTo("missing-current-close"));
            AssertWarnings(missing[0], "missing-monthly-boundary", "interior-gap", "reconciliation-exception");
            Assert.That(missing[1].Reason, Is.EqualTo("missing-previous-close"));
            AssertWarnings(missing[1], "missing-monthly-boundary", "reconciliation-exception");
        }

        [TestCase(0)]
        [TestCase(-10)]
        public void NonPositiveYearCloseMakesNextYearNa(int equity)
        {
            var years = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 12, 1), new DateTime(2025, 1, 31),
                new[] { Point(2024, 12, 31, equity), Point(2025, 1, 31, 110m) })).Annual.Rows;

            Assert.That(years[1].Return, Is.Null);
            Assert.That(years[1].PreviousCloseEquity, Is.EqualTo(equity));
            Assert.That(years[1].Reason, Is.EqualTo("non-positive-previous-equity"));
            AssertWarnings(years[1], "non-positive-monthly-denominator", "reconciliation-exception");
        }

        [Test]
        public void MissingDecemberDoesNotInvalidateLastEligibleYearClose()
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 11, 1), new DateTime(2025, 1, 31),
                new[] { Point(2024, 11, 29, 120m), Point(2025, 1, 31, 132m) }));

            Assert.That(artifact.Annual.Rows[0].Return, Is.EqualTo(0.2m));
            Assert.That(artifact.Annual.Rows[1].Return, Is.EqualTo(0.1m));
            foreach (var year in artifact.Annual.Rows)
            {
                AssertWarnings(year, "missing-monthly-boundary", "reconciliation-exception");
            }
        }

        [Test]
        public void GapWarningAloneMakesFullYearPartialWithoutWaivingOtherYears()
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1), new DateTime(2025, 12, 31),
                [Point(2024, 1, 31, 110m), Point(2024, 12, 31, 120m),
                    .. Enumerable.Range(1, 12).Select(month => Point(2025, month, 20, 120m + month))]));
            var year = artifact.Annual.Rows[0];
            Assert.That(artifact.Annual.Rows[1].Return, Is.EqualTo(0.1m));
            Assert.That(artifact.Annual.Rows[1].Warnings, Is.Empty);
            Assert.That(year.IsPartial, Is.False);
            Assert.That(year.Return, Is.EqualTo(0.2m));
            AssertWarnings(year, "interior-gap", "reconciliation-exception");
            Assert.That(artifact.Annual.Availability, Is.EqualTo("partial"));

            var nextYear = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 1), new DateTime(2025, 2, 15),
                new[] { Point(2024, 1, 31, 110m), Point(2024, 12, 31, 3m),
                    Point(2025, 1, 31, 1e-26m), Point(2025, 2, 10, 1m) }));
            // The January growth factor rounds to 3.3e-27; February magnifies the error to 0.33 vs 1/3.
            AssertReconciliationFailed(nextYear);
        }

        [TestCase(110, 10000, true)]
        [TestCase(110, 10001, false)]
        [TestCase(400, 30000, true)]
        [TestCase(400, 30001, false)]
        public void PartialYearReconciliationUsesInclusiveScaledTolerance(int ending, int ticks, bool accepted)
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 1, 15), new DateTime(2024, 2, 25),
                new[] { Point(2024, 1, 31, 100m), Point(2024, 2, 20, ending) }));
            var months = artifact.Monthly.Rows.ToArray();
            months[1] = months[1] with { Return = months[1].Return + ticks * 1e-28m };
            var result = WLPeriodReturns.Reconcile(artifact with { Monthly = artifact.Monthly with { Rows = months } }, ending);

            if (accepted)
            {
                Assert.That(result.Monthly.Availability, Is.EqualTo("partial"));
                Assert.That(result.Annual.Availability, Is.EqualTo("partial"));
            }
            else
            {
                AssertReconciliationFailed(result);
            }
        }

        [Test]
        public void ReconciliationChecksEachYearAndOverallIndependently()
        {
            var artifact = WLPeriodReturns.Calculate(CreateInput(
                new DateTime(2024, 12, 1), new DateTime(2025, 1, 31),
                new[] { Point(2024, 12, 31, 125m), Point(2025, 1, 31, 150m) }));
            var years = artifact.Annual.Rows.ToArray();
            years[0] = years[0] with { Return = 0.2m };
            years[1] = years[1] with { Return = 0.25m };

            AssertReconciliationFailed(WLPeriodReturns.Reconcile(artifact with { Annual = artifact.Annual with { Rows = years } }, 150m));
            years[0] = artifact.Annual.Rows[0];
            AssertReconciliationFailed(WLPeriodReturns.Reconcile(artifact with { Annual = artifact.Annual with { Rows = years } }, 150m));
            AssertReconciliationFailed(WLPeriodReturns.Reconcile(artifact, 151m));
            Assert.That(WLPeriodReturns.Reconcile(artifact with { StartingEquity = 0m }, 150m).Annual.Availability, Is.EqualTo("partial"));
        }

        private static void AssertWarnings(WLPeriodReturnRow row, params string[] expected) =>
            Assert.That(row.Warnings, Is.EqualTo(expected));

        private static void AssertReconciliationFailed(WLPeriodArtifact artifact)
        {
            foreach (var series in new[] { artifact.Monthly, artifact.Annual })
            {
                Assert.That(series.Availability, Is.EqualTo("unavailable"));
                Assert.That(series.Reason, Is.EqualTo("reconciliation-failed"));
                Assert.That(series.Rows, Is.Empty);
            }
        }

        private static WLPeriodReturnInput CreateInput(
            DateTime configuredStart,
            DateTime configuredEnd,
            IReadOnlyList<WLScoreCardEquityPoint> points,
            DateTimeZone timeZone = null,
            decimal startingEquity = 100m,
            string enablementTimeZoneId = null,
            WLPeriodRatioOptions ratioOptions = null,
            DateTimeOffset? startingEquityTimeUtc = null,
            WLPeriodSamplingDiagnostics diagnostics = null)
        {
            timeZone ??= DateTimeZone.Utc;
            return new WLPeriodReturnInput(
                new WLPeriodRunMetadata(
                    "algorithm-id",
                    "studio-run-id",
                    configuredStart,
                    configuredEnd,
                    timeZone,
                    enablementTimeZoneId ?? timeZone.Id,
                    "test-tzdb",
                    diagnostics ?? new WLPeriodSamplingDiagnostics()),
                startingEquity,
                startingEquityTimeUtc ?? new DateTimeOffset(2024, 1, 15, 0, 0, 0, TimeSpan.Zero),
                points,
                ratioOptions ?? new WLPeriodRatioOptions(0m, new Dictionary<DateTime, decimal>()));
        }

        private static WLScoreCardEquityPoint Point(int year, int month, int day, decimal equity)
        {
            return PointAt(Utc(year, month, day), equity);
        }

        private static WLScoreCardEquityPoint PointAt(DateTime timeUtc, decimal equity)
        {
            return new WLScoreCardEquityPoint(timeUtc, equity, true);
        }

        private static DateTime Utc(int year, int month, int day)
        {
            return new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);
        }
    }
}
