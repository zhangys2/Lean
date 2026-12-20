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

#nullable enable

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

    public sealed record WLPeriodArtifact(
        int SchemaVersion,
        string AlgorithmId,
        string? StudioRunId,
        string Provenance,
        string TimeZoneId,
        string EnablementTimeZoneId,
        string TzdbVersion,
        DateTime ConfiguredStartLocal,
        DateTime ConfiguredEndLocal,
        decimal StartingEquity,
        DateTimeOffset StartingEquityTimeUtc,
        DateTimeOffset? ObservedStartTimeUtc,
        DateTimeOffset? ObservedEndTimeUtc,
        WLPeriodRatioOptions RatioOptions,
        WLPeriodSamplingDiagnostics Diagnostics,
        WLPeriodSeries Monthly);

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
                    var local = ToAlgorithmLocal(point.TimeUtc, input.Run.TimeZone);
                    closes[(local.Year, local.Month)] = point;
                }
                for (var month = firstMonth; month <= lastMonth; month = month.AddMonths(1))
                {
                    closes.TryGetValue((month.Year, month.Month), out var close);
                    DateTimeOffset? closeTime = close == null ? null : AsDateTimeOffset(close.TimeUtc);
                    decimal? closeEquity = close?.Equity;
                    decimal? periodReturn = null;
                    string? reason;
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
                        try
                        {
                            periodReturn = close.Equity / previousEquity.Value - 1m;
                        }
                        catch (OverflowException)
                        {
                            throw new ArgumentOutOfRangeException(nameof(input), close.Equity, "Period return is outside the decimal range.");
                        }
                        reason = null;
                    }
                    rows.Add(new WLPeriodReturnRow(
                        month,
                        new DateOnly(month.Year, month.Month, DateTime.DaysInMonth(month.Year, month.Month)),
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
                    if (month == lastMonth)
                    {
                        break;
                    }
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

            return new WLPeriodArtifact(
                1,
                input.Run.AlgorithmId,
                input.Run.StudioRunId,
                "ScoreCard",
                input.Run.TimeZone.Id,
                input.Run.EnablementTimeZoneId,
                input.Run.TzdbVersion,
                input.Run.ConfiguredStartLocal,
                input.Run.ConfiguredEndLocal,
                input.StartingEquity,
                input.StartingEquityTimeUtc,
                input.EquityPoints.Count == 0 || unavailableReason == "ambiguous-timestamps" ? null : AsDateTimeOffset(input.EquityPoints[0].TimeUtc),
                input.EquityPoints.Count == 0 || unavailableReason == "ambiguous-timestamps" ? null : AsDateTimeOffset(input.EquityPoints[input.EquityPoints.Count - 1].TimeUtc),
                input.RatioOptions,
                input.Run.Diagnostics,
                new WLPeriodSeries(availability, seriesReason, "fraction", rows));
        }

        private static void ValidateInput(WLPeriodReturnInput input)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(input.Run);
            ArgumentNullException.ThrowIfNull(input.EquityPoints);
            ArgumentNullException.ThrowIfNull(input.RatioOptions);
            ArgumentException.ThrowIfNullOrWhiteSpace(input.Run.AlgorithmId);
            ArgumentNullException.ThrowIfNull(input.Run.TimeZone);
            ArgumentException.ThrowIfNullOrWhiteSpace(input.Run.EnablementTimeZoneId);
            ArgumentException.ThrowIfNullOrWhiteSpace(input.Run.TzdbVersion);
            ArgumentNullException.ThrowIfNull(input.RatioOptions.MonthlyRiskFreeReturns);
            var diagnostics = input.Run.Diagnostics;
            ArgumentNullException.ThrowIfNull(diagnostics);
            ArgumentNullException.ThrowIfNull(diagnostics.RejectedTimestamps);
            ArgumentOutOfRangeException.ThrowIfNegative(diagnostics.EligiblePointCount);
            ArgumentOutOfRangeException.ThrowIfNegative(diagnostics.WarmupSliceCount);
            ArgumentOutOfRangeException.ThrowIfNegative(diagnostics.MissingBarSliceCount);
            ArgumentOutOfRangeException.ThrowIfNegative(diagnostics.FillForwardOnlySliceCount);
            ArgumentOutOfRangeException.ThrowIfNegative(diagnostics.NonIncreasingTimestampCount);
            if (input.EquityPoints.Any(point => point == null))
            {
                throw new ArgumentException("Equity points must be non-null.", nameof(input));
            }
            if (diagnostics.RejectedTimestamps.Any(row =>
                row == null || row.TimeUtc.Kind != DateTimeKind.Utc || string.IsNullOrWhiteSpace(row.Reason)))
            {
                throw new ArgumentException("Each rejected timestamp requires a UTC time and a non-blank reason.", nameof(input));
            }
            if (input.StartingEquityTimeUtc.Offset != TimeSpan.Zero)
            {
                throw new ArgumentException("Starting equity time must have a zero UTC offset.", nameof(input));
            }
            if (input.EquityPoints.Any(point => point.TimeUtc.Kind != DateTimeKind.Utc))
            {
                throw new ArgumentException("Equity point timestamps must have DateTimeKind.Utc.", nameof(input));
            }
            if (input.EquityPoints.Count > 0 && input.StartingEquityTimeUtc > AsDateTimeOffset(input.EquityPoints[0].TimeUtc))
            {
                throw new ArgumentException("Starting equity time must not be after the first observation.", nameof(input));
            }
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

        private static string? GetUnavailableReason(WLPeriodReturnInput input)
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
            if (input.Run.Diagnostics.NonIncreasingTimestampCount > 0 || input.Run.Diagnostics.RejectedTimestamps.Count > 0)
            {
                return "ambiguous-timestamps";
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
            return timeZone.MapLocal(LocalDateTime.FromDateTime(local)).Count != 1;
        }

        private static LocalDateTime ToAlgorithmLocal(DateTime timeUtc, DateTimeZone timeZone)
        {
            return Instant.FromDateTimeUtc(DateTime.SpecifyKind(timeUtc, DateTimeKind.Utc)).InZone(timeZone).LocalDateTime;
        }

        private static DateTimeOffset AsDateTimeOffset(DateTime timeUtc)
        {
            return new DateTimeOffset(DateTime.SpecifyKind(timeUtc, DateTimeKind.Utc));
        }
    }
}
