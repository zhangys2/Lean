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
using NodaTime;

namespace QuantConnect.Algorithm.WLStyle
{
    public sealed record WLPeriodReturnInput(
        WLPeriodRunMetadata Run,
        decimal StartingEquity,
        DateTimeOffset StartingEquityTimeUtc,
        IReadOnlyList<WLScoreCardEquityPoint> EquityPoints,
        WLPeriodRatioOptions RatioOptions);

    public sealed record WLPeriodRunMetadata(
        string AlgorithmId,
        string? StudioRunId,
        DateTime ConfiguredStartLocal,
        DateTime ConfiguredEndLocal,
        DateTimeZone TimeZone,
        string EnablementTimeZoneId,
        string TzdbVersion,
        WLPeriodSamplingDiagnostics Diagnostics);

    public sealed record WLPeriodRatioOptions(
        decimal MonthlyMinimumAcceptableReturn,
        IReadOnlyDictionary<DateTime, decimal> MonthlyRiskFreeReturns);

    public sealed record WLPeriodRejectedTimestamp(DateTime TimeUtc, string Reason);

    public sealed record WLPeriodSamplingDiagnostics
    {
        public int EligiblePointCount { get; init; }
        public int WarmupSliceCount { get; init; }
        public int MissingBarSliceCount { get; init; }
        public int FillForwardOnlySliceCount { get; init; }
        public int NonIncreasingTimestampCount { get; init; }
        public IReadOnlyList<WLPeriodRejectedTimestamp> RejectedTimestamps { get; init; } = Array.Empty<WLPeriodRejectedTimestamp>();
    }

    public sealed record WLPeriodReturnRow(
        DateOnly PeriodStart,
        DateOnly PeriodEnd,
        decimal? Return,
        string? Reason,
        DateTimeOffset? PreviousCloseTimeUtc,
        decimal? PreviousCloseEquity,
        DateTimeOffset? CloseTimeUtc,
        decimal? CloseEquity,
        bool IsPartial,
        IReadOnlyList<string> Warnings);

    public sealed record WLPeriodSeries(
        string Availability,
        string? Reason,
        string Unit,
        IReadOnlyList<WLPeriodReturnRow> Rows);

    public sealed record WLPeriodArtifact
    {
        public int SchemaVersion { get; init; } = 1;
        public string AlgorithmId { get; init; }
        public string? StudioRunId { get; init; }
        public string Provenance { get; init; } = "ScoreCard";
        public string TimeZoneId { get; init; }
        public string EnablementTimeZoneId { get; init; }
        public string TzdbVersion { get; init; }
        public DateTime ConfiguredStartLocal { get; init; }
        public DateTime ConfiguredEndLocal { get; init; }
        public decimal StartingEquity { get; init; }
        public DateTimeOffset StartingEquityTimeUtc { get; init; }
        public DateTimeOffset? ObservedStartTimeUtc { get; init; }
        public DateTimeOffset? ObservedEndTimeUtc { get; init; }
        public WLPeriodRatioOptions RatioOptions { get; init; }
        public WLPeriodSamplingDiagnostics Diagnostics { get; init; }
        public WLPeriodSeries Monthly { get; init; }
    }

    /// <summary>Calculates strict algorithm-local period returns without changing legacy ScoreCard ratios.</summary>
    public static class WLPeriodReturns
    {
        public static WLPeriodArtifact Calculate(WLPeriodReturnInput input)
        {
            ValidateInput(input);
            var unavailableReason = GetUnavailableReason(input);
            var firstMonth = new DateOnly(input.Run.ConfiguredStartLocal.Year, input.Run.ConfiguredStartLocal.Month, 1);
            var lastMonth = new DateOnly(input.Run.ConfiguredEndLocal.Year, input.Run.ConfiguredEndLocal.Month, 1);
            var rows = new List<WLPeriodReturnRow>();
            DateTimeOffset? previousTime = input.StartingEquityTimeUtc;
            decimal? previousEquity = input.StartingEquity;

            if (unavailableReason == null)
            {
                var closes = new Dictionary<(int Year, int Month), WLScoreCardEquityPoint>();
                foreach (var point in input.EquityPoints)
                {
                    var local = LocalDateTime(point.TimeUtc, input.Run.TimeZone);
                    closes[(local.Year, local.Month)] = point;
                }
                for (var month = firstMonth; month <= lastMonth; month = month.AddMonths(1))
                {
                    closes.TryGetValue((month.Year, month.Month), out var close);
                    DateTimeOffset? closeTime = close == null ? null : AsDateTimeOffset(close.TimeUtc);
                    decimal? closeEquity = close?.Equity;
                    decimal? periodReturn = null;
                    string reason;
                    if (close == null)
                    {
                        reason = "missing-current-close";
                    }
                    else if (!previousEquity.HasValue)
                    {
                        reason = "missing-previous-close";
                    }
                    else if (previousEquity.Value <= 0m)
                    {
                        reason = "non-positive-previous-equity";
                    }
                    else
                    {
                        periodReturn = close.Equity / previousEquity.Value - 1m;
                        reason = null;
                    }
                    rows.Add(new WLPeriodReturnRow(
                        month,
                        month.AddMonths(1).AddDays(-1),
                        periodReturn,
                        reason,
                        previousTime,
                        previousEquity,
                        closeTime,
                        closeEquity,
                        false,
                        Array.Empty<string>()));
                    previousTime = closeTime;
                    previousEquity = closeEquity;
                }
            }

            var numericRows = rows.Count(row => row.Return.HasValue);
            var seriesReason = unavailableReason;
            if (seriesReason == null && numericRows == 0)
            {
                seriesReason = input.EquityPoints.Count == 0 ? "no-eligible-observations" : "no-numeric-period-returns";
            }
            var availability = seriesReason != null
                ? "unavailable"
                : numericRows == rows.Count ? "available" : "partial";

            return new WLPeriodArtifact
            {
                AlgorithmId = input.Run.AlgorithmId,
                StudioRunId = input.Run.StudioRunId,
                TimeZoneId = input.Run.TimeZone.Id,
                EnablementTimeZoneId = input.Run.EnablementTimeZoneId,
                TzdbVersion = input.Run.TzdbVersion,
                ConfiguredStartLocal = input.Run.ConfiguredStartLocal,
                ConfiguredEndLocal = input.Run.ConfiguredEndLocal,
                StartingEquity = input.StartingEquity,
                StartingEquityTimeUtc = input.StartingEquityTimeUtc,
                ObservedStartTimeUtc = input.EquityPoints.Count == 0 ? null : AsDateTimeOffset(input.EquityPoints[0].TimeUtc),
                ObservedEndTimeUtc = input.EquityPoints.Count == 0 ? null : AsDateTimeOffset(input.EquityPoints[input.EquityPoints.Count - 1].TimeUtc),
                RatioOptions = input.RatioOptions,
                Diagnostics = input.Run.Diagnostics,
                Monthly = new WLPeriodSeries(availability, seriesReason, "fraction", rows)
            };
        }

        private static void ValidateInput(WLPeriodReturnInput input)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(input.Run);
            ArgumentNullException.ThrowIfNull(input.EquityPoints);
            ArgumentNullException.ThrowIfNull(input.RatioOptions);
            ArgumentNullException.ThrowIfNull(input.Run.AlgorithmId);
            ArgumentNullException.ThrowIfNull(input.Run.TimeZone);
            ArgumentNullException.ThrowIfNull(input.Run.EnablementTimeZoneId);
            ArgumentNullException.ThrowIfNull(input.Run.TzdbVersion);
            ArgumentNullException.ThrowIfNull(input.Run.Diagnostics);
            ArgumentNullException.ThrowIfNull(input.RatioOptions.MonthlyRiskFreeReturns);
            if (input.StartingEquity < 0m)
            {
                throw new ArgumentOutOfRangeException(nameof(input), "Starting equity cannot be negative.");
            }
            if (input.Run.ConfiguredStartLocal.Kind != DateTimeKind.Unspecified ||
                input.Run.ConfiguredEndLocal.Kind != DateTimeKind.Unspecified)
            {
                throw new ArgumentException("Configured bounds must be timezone-less local DateTime values.", nameof(input));
            }
            if (input.Run.ConfiguredStartLocal > input.Run.ConfiguredEndLocal)
            {
                throw new ArgumentException("Configured start must not be after configured end.", nameof(input));
            }
        }

        private static string GetUnavailableReason(WLPeriodReturnInput input)
        {
            if (input.Run.TimeZone.Id != input.Run.EnablementTimeZoneId)
            {
                return "timezone-changed-after-enablement";
            }
            if (HasAmbiguousBoundary(input.Run.ConfiguredStartLocal, input.Run.TimeZone) ||
                HasAmbiguousBoundary(input.Run.ConfiguredEndLocal, input.Run.TimeZone))
            {
                return "ambiguous-configured-boundary";
            }
            for (var index = 1; index < input.EquityPoints.Count; index++)
            {
                if (input.EquityPoints[index].TimeUtc <= input.EquityPoints[index - 1].TimeUtc)
                {
                    return "ambiguous-timestamps";
                }
            }
            return null;
        }

        private static bool HasAmbiguousBoundary(DateTime local, DateTimeZone timeZone)
        {
            return timeZone.MapLocal(NodaTime.LocalDateTime.FromDateTime(local)).Count != 1;
        }

        private static LocalDateTime LocalDateTime(DateTime timeUtc, DateTimeZone timeZone)
        {
            return Instant.FromDateTimeUtc(DateTime.SpecifyKind(timeUtc, DateTimeKind.Utc)).InZone(timeZone).LocalDateTime;
        }

        private static DateTimeOffset AsDateTimeOffset(DateTime timeUtc)
        {
            return new DateTimeOffset(DateTime.SpecifyKind(timeUtc, DateTimeKind.Utc));
        }
    }
}
