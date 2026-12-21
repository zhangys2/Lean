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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Moq;
using NodaTime;
using NodaTime.TimeZones;
using NUnit.Framework;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Statistics;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture, NonParallelizable]
    public class WLPeriodArtifactTests
    {
        private const string Key = "wl-scorecard/period-returns.json";
        private static readonly DateTime StartUtc = new(2024, 1, 15, 8, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime AfterEndUtc = new(2024, 2, 21, 8, 0, 0, DateTimeKind.Utc);
        private static readonly string[] LegacyKeys =
            ["wl-scorecard/equity-drawdown.json", "wl-scorecard/closed-trades.json", "wl-scorecard/nsf-positions.json"];

        [TestCase(true)]
        [TestCase(false)]
        public void WinningEnablementCapturesCashClockZoneAndOptions(bool selfEnabled)
        {
            Config.Reset();
            var probe = new Probe();
            if (selfEnabled)
            {
                probe.Enable(new WLScoreCardOptions { MonthlyMinimumAcceptableReturn = 0.017m });
            }
            probe.SetTimeZone("America/New_York");
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioScoreCardKey] = "true",
                [WLStrategyBase.StudioCashKey] = "50000"
            });
            probe.PostInitialize();
            probe.SetAlgorithmId("engine-id");
            probe.Feed(StartUtc.AddDays(1), 51000m);
            probe.OnEndOfAlgorithm();

            var artifact = probe.Read();
            Assert.That(artifact.AlgorithmId, Is.EqualTo("engine-id"));
            Assert.That(artifact.StartingEquity, Is.EqualTo(selfEnabled ? 100m : 50000m));
            Assert.That(artifact.StartingEquityTimeUtc, Is.EqualTo(new DateTimeOffset(selfEnabled ? StartUtc : StartUtc.AddHours(-3))));
            Assert.That(artifact.EnablementTimeZoneId, Is.EqualTo(selfEnabled ? "America/Los_Angeles" : "America/New_York"));
            Assert.That(artifact.TimeZoneId, Is.EqualTo("America/New_York"));
            Assert.That(artifact.RatioOptions.MonthlyMinimumAcceptableReturn, Is.EqualTo(selfEnabled ? 0.017m : 0m));
            Assert.That(artifact.RatioOptions.MonthlyRiskFreeReturns, Is.Empty);
            Assert.That(probe.Report.NetProfit, Is.EqualTo(selfEnabled ? 50900m : 1000m));
        }

        [TestCase("run-2024-a")]
        [TestCase("")]
        [TestCase(null)]
        public void CustomPrefixRoundTripsIdentityWindowAndCapturedRatioOptions(string runId)
        {
            var previous = Environment.GetEnvironmentVariable("STUDIO_RUN_ID");
            try
            {
                Environment.SetEnvironmentVariable("STUDIO_RUN_ID", runId);
                var month = new DateTime(2024, 1, 1);
                var rates = new Dictionary<DateTime, decimal> { [month] = 0.001234567890123456789m, [month.AddMonths(1)] = -0.002m };
                var probe = new Probe();
                probe.SetStartDate(2024, 1, 1);
                probe.Enable(new WLScoreCardOptions
                {
                    ArtifactKeyPrefix = "custom/scores/",
                    MonthlyMinimumAcceptableReturn = 0.007m,
                    MonthlyRiskFreeReturns = rates
                });
                rates.Clear();
                probe.SetStartDate(2024, 1, 15);
                probe.SetFinishedWarmingUp();
                probe.Feed(StartUtc.AddTicks(-1), 99m);
                probe.Feed(StartUtc, 110m);
                probe.Feed(AfterEndUtc.AddTicks(-1), 121m);
                probe.Feed(AfterEndUtc, 150m);
                probe.OnEndOfAlgorithm();

                Assert.That(probe.Files.Keys.All(key => key.StartsWith("custom/scores/", StringComparison.Ordinal)), Is.True);
                var artifact = probe.Read("custom/scores/period-returns.json");
                Assert.That(artifact.SchemaVersion, Is.EqualTo(1));
                Assert.That(artifact.Provenance, Is.EqualTo("ScoreCard"));
                Assert.That(artifact.StudioRunId, Is.EqualTo(string.IsNullOrEmpty(runId) ? null : runId));
                Assert.That(artifact.TzdbVersion, Is.EqualTo(TzdbDateTimeZoneSource.Default.TzdbVersion));
                Assert.That(artifact.StartingEquityTimeUtc, Is.EqualTo(new DateTimeOffset(StartUtc.AddDays(-14))));
                Assert.That(artifact.ConfiguredStartLocal, Is.EqualTo(new DateTime(2024, 1, 15)));
                Assert.That(artifact.ConfiguredEndLocal, Is.EqualTo(new DateTime(2024, 2, 21).AddTicks(-1)));
                Assert.That(artifact.ConfiguredStartLocal.Kind, Is.EqualTo(DateTimeKind.Unspecified));
                Assert.That(artifact.ConfiguredEndLocal.Kind, Is.EqualTo(DateTimeKind.Unspecified));
                Assert.That(artifact.RatioOptions.MonthlyMinimumAcceptableReturn, Is.EqualTo(0.007m));
                Assert.That(artifact.RatioOptions.MonthlyRiskFreeReturns[month], Is.EqualTo(0.001234567890123456789m));
                Assert.That(artifact.RatioOptions.MonthlyRiskFreeReturns[month.AddMonths(1)], Is.EqualTo(-0.002m));
                Assert.That(artifact.Diagnostics.EligiblePointCount, Is.EqualTo(2));
                Assert.That(artifact.ObservedStartTimeUtc, Is.EqualTo(new DateTimeOffset(StartUtc)));
                Assert.That(artifact.ObservedEndTimeUtc, Is.EqualTo(new DateTimeOffset(AfterEndUtc.AddTicks(-1))));
                Assert.That(artifact.Monthly.Rows[1].Return, Is.EqualTo(0.1m));
                Assert.That(artifact.Annual.Rows.Single().Return, Is.EqualTo(0.21m));
                Assert.That(probe.Report.EquityAndDrawdownCurve.Count, Is.EqualTo(4));
                Assert.That(probe.Report.NetProfit, Is.EqualTo(50m));
            }
            finally
            {
                Environment.SetEnvironmentVariable("STUDIO_RUN_ID", previous);
            }
        }

        [Test]
        public void SamplingDiagnosticsFollowLegacyDiscardOrder()
        {
            var probe = new Probe();
            probe.Enable();
            probe.Feed(StartUtc, 101m);
            probe.SetFinishedWarmingUp();
            probe.Feed(StartUtc, 102m, missing: true);
            probe.Feed(StartUtc, 103m, fillForward: true);
            var accepted = StartUtc.AddDays(2);
            probe.Feed(accepted, 110m);
            probe.Feed(accepted, 111m);
            probe.Feed(StartUtc, 112m);
            probe.Feed(StartUtc.AddMonths(1), 99m);
            probe.OnEndOfAlgorithm();

            var artifact = probe.Read();
            var counts = artifact.Diagnostics;
            Assert.That(counts.EligiblePointCount, Is.EqualTo(2));
            Assert.That(counts.WarmupSliceCount, Is.EqualTo(1));
            Assert.That(counts.MissingBarSliceCount, Is.EqualTo(1));
            Assert.That(counts.FillForwardOnlySliceCount, Is.EqualTo(1));
            Assert.That(counts.NonIncreasingTimestampCount, Is.EqualTo(2));
            Assert.That(counts.RejectedTimestamps, Is.EqualTo(new[]
            {
                new WLPeriodRejectedTimestamp(accepted, "duplicate-timestamp"),
                new WLPeriodRejectedTimestamp(StartUtc, "out-of-order")
            }));
            Assert.That(counts.RejectedTimestamps.All(row => row.TimeUtc.Kind == DateTimeKind.Utc), Is.True);
            AssertUnavailable(artifact, "ambiguous-timestamps");
            Assert.That(probe.Report.EquityAndDrawdownCurve.Count, Is.EqualTo(2));
            Assert.That(probe.Report.SharpeRatio, Is.EqualTo(0m));
        }

        [Test]
        public void TimeZoneChangePreservesLegacyRatiosInFinalZone()
        {
            var probe = new Probe();
            probe.Enable();
            probe.SetTimeZone("America/New_York");
            probe.SetFinishedWarmingUp();
            probe.Feed(StartUtc, 110m);
            probe.Feed(new DateTime(2024, 2, 1, 6, 0, 0, DateTimeKind.Utc), 99m);
            probe.OnEndOfAlgorithm();

            AssertUnavailable(probe.Read(), "timezone-changed-after-enablement");
            Assert.That(probe.Report.SharpeRatio, Is.EqualTo(0m));
            Assert.That(probe.Report.SortinoRatio, Is.EqualTo(0m));
            Assert.That(probe.Summary["WL_SharpeRatio"], Is.EqualTo("0"));
        }

        [Test]
        public void NegativeEnablementFailsBeforePublication()
        {
            var probe = new Probe();
            probe.SetCash(-1m);
            probe.Enable();
            Assert.Throws<ArgumentOutOfRangeException>(probe.OnEndOfAlgorithm);
            Assert.That(probe.Files, Is.Empty);
            Assert.That(probe.Summary, Is.Empty);
        }

        [TestCase("null-store")]
        [TestCase("false")]
        [TestCase("io")]
        public void MissingStoreOrFourthWriteFailurePreservesSummaryAndLogsOnce(string failure)
        {
            var probe = new Probe(store: failure != "null-store", save: key =>
                key != Key || (failure == "io" ? throw new IOException("write failed") : false));
            probe.Enable();
            probe.SetFinishedWarmingUp();
            probe.Feed(StartUtc, 110m);
            probe.OnEndOfAlgorithm();
            probe.OnEndOfAlgorithm();

            Assert.That(probe.Files.Keys, Is.EqualTo(failure == "null-store" ? Array.Empty<string>() : LegacyKeys));
            Assert.That(decimal.Parse(probe.Summary["WL_NetProfit"], CultureInfo.InvariantCulture), Is.EqualTo(10m));
            Assert.That(probe.LogMessages.Count(message => message.Contains(Key, StringComparison.Ordinal)), Is.EqualTo(1));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void OtherFourthWriteFailuresPropagate(bool unauthorized)
        {
            Exception error = unauthorized ? new UnauthorizedAccessException() : new InvalidOperationException();
            var probe = new Probe(save: key => key == Key ? throw error : true);
            probe.Enable();
            Assert.That(Assert.Throws(error.GetType(), probe.OnEndOfAlgorithm), Is.SameAs(error));
            Assert.That(probe.Files.Keys, Is.EqualTo(LegacyKeys));
            Assert.That(probe.Summary, Is.Not.Empty);
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void OriginalArtifactFailuresStillAbort(int index)
        {
            var probe = new Probe(save: key => key != LegacyKeys[index]);
            probe.Enable();
            Assert.Throws<IOException>(probe.OnEndOfAlgorithm);
            Assert.That(probe.Files.Keys, Is.EqualTo(LegacyKeys.Take(index)));
            Assert.That(probe.Summary, Is.Not.Empty);
        }

        private static void AssertUnavailable(WLPeriodArtifact artifact, string reason)
        {
            foreach (var series in new[] { artifact.Monthly, artifact.Annual })
            {
                Assert.That(series.Availability, Is.EqualTo("unavailable"));
                Assert.That(series.Reason, Is.EqualTo(reason));
                Assert.That(series.Rows, Is.Empty);
            }
        }

        private sealed class Probe : WLStrategyBase
        {
            public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, string> Summary { get; } = new(StringComparer.Ordinal);
            public WLBacktestReport Report => WLBacktestReport;

            public Probe(bool store = true, Func<string, bool> save = null)
            {
                SetTimeZone("America/Los_Angeles");
                SetStartDate(2024, 1, 15);
                SetEndDate(2024, 2, 20);
                SetBenchmark(_ => 100m);
                SetCash(100m);
                SetAlgorithmId(nameof(Probe));
                var statistics = new Mock<IStatisticsService>();
                statistics.Setup(service => service.SetSummaryStatistic(It.IsAny<string>(), It.IsAny<string>()))
                    .Callback<string, string>((key, value) => Summary[key] = value);
                SetStatisticsService(statistics.Object);
                if (store)
                {
                    var storage = new Mock<IObjectStore>();
                    storage.Setup(value => value.SaveBytes(It.IsAny<string>(), It.IsAny<byte[]>())).Returns<string, byte[]>((key, bytes) =>
                    {
                        if (save?.Invoke(key) == false) return false;
                        Files.Add(key, bytes);
                        return true;
                    });
                    SetObjectStore(storage.Object);
                }
            }

            public void Enable(WLScoreCardOptions options = null) => EnableWLScoreCard(options ?? new WLScoreCardOptions());
            public WLPeriodArtifact Read(string key = Key) => JsonSerializer.Deserialize<WLPeriodArtifact>(Files[key]);

            public void Feed(DateTime utc, decimal cash, bool missing = false, bool fillForward = false)
            {
                SetCash(cash);
                SetDateTime(utc);
                var symbol = QuantConnect.Symbol.Create("SPY", SecurityType.Equity, QuantConnect.Market.USA);
                var bar = new TradeBar(Time, symbol, cash, cash, cash, cash, 100m, TimeSpan.FromMinutes(1));
                BaseData[] data = missing ? [] : [fillForward ? bar.Clone(true) : bar];
                AfterClosingScan(new Slice(Time, data, utc));
            }

            protected override void Initialize(BarHistory bars) { }
            protected override void Execute(BarHistory bars, int idx) { }
        }
    }
}
