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

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("QuantConnect.Tests")]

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
        WLPeriodSeries Monthly,
        WLPeriodSeries Annual);

    /// <summary>Calculates strict algorithm-local period returns without changing legacy ScoreCard ratios.</summary>
    public static class WLPeriodReturns
    {
        public static WLPeriodArtifact Calculate(WLPeriodReturnInput input)
        {
            ValidateInput(input);
            var unavailableReason = GetUnavailableReason(input);
            var months = new List<WLPeriodReturnRow>();
            var years = new List<WLPeriodReturnRow>();
            var start = DateOnly.FromDateTime(input.Run.ConfiguredStartLocal);
            var end = DateOnly.FromDateTime(input.Run.ConfiguredEndLocal);
            decimal? endingEquity = null;
            if (unavailableReason == null)
            {
                var monthlyCloses = new Dictionary<(int Year, int Month), WLScoreCardEquityPoint>();
                var annualCloses = new Dictionary<int, WLScoreCardEquityPoint>();
                LocalDate? previousDate = null;
                foreach (var point in input.EquityPoints)
                {
                    var local = ToAlgorithmLocal(point.TimeUtc, input.Run.TimeZone);
                    if (local.Date < previousDate)
                    {
                        unavailableReason = "ambiguous-timestamps";
                        break;
                    }
                    previousDate = local.Date;
                    monthlyCloses[(local.Year, local.Month)] = point;
                    annualCloses[local.Year] = point;
                }

                for (var year = start.Year; unavailableReason == null && year <= end.Year; year++)
                {
                    var firstIndex = months.Count;
                    var firstMonth = year == start.Year ? start.Month : 1;
                    var lastMonth = year == end.Year ? end.Month : 12;
                    for (var month = firstMonth; month <= lastMonth; month++)
                    {
                        monthlyCloses.TryGetValue((year, month), out var close);
                        endingEquity = close?.Equity ?? endingEquity;
                        AddRow(months, new DateOnly(year, month, 1),
                            new DateOnly(year, month, DateTime.DaysInMonth(year, month)), close);
                    }
                    annualCloses.TryGetValue(year, out var annualClose);
                    AddRow(years, new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), annualClose,
                        AnnualWarnings(months, firstIndex, months.Count - 1, annualClose));
                }
            }
            var observed = input.EquityPoints.Count > 0 && unavailableReason != "ambiguous-timestamps";

            var artifact = new WLPeriodArtifact(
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
                observed ? AsDateTimeOffset(input.EquityPoints[0].TimeUtc) : null,
                observed ? AsDateTimeOffset(input.EquityPoints[^1].TimeUtc) : null,
                input.RatioOptions,
                input.Run.Diagnostics,
                Series(months),
                Series(years));
            return endingEquity.HasValue ? Reconcile(artifact, endingEquity.Value) : artifact;

            void AddRow(List<WLPeriodReturnRow> rows, DateOnly periodStart, DateOnly periodEnd,
                WLScoreCardEquityPoint? close, IReadOnlyList<string>? warnings = null)
            {
                var previousTime = rows.Count == 0 ? input.StartingEquityTimeUtc : rows[^1].CloseTimeUtc;
                var previousEquity = rows.Count == 0 ? input.StartingEquity : rows[^1].CloseEquity;
                var reason = close == null ? "missing-current-close"
                    : previousEquity == null ? "missing-previous-close"
                    : previousEquity <= 0m ? "non-positive-previous-equity" : null;
                decimal? periodReturn = null;
                if (reason == null)
                {
                    try
                    {
                        periodReturn = close?.Equity / previousEquity - 1m;
                    }
                    catch (OverflowException)
                    {
                        throw new ArgumentOutOfRangeException(nameof(input), close?.Equity, "Period return is outside the decimal range.");
                    }
                }
                rows.Add(new WLPeriodReturnRow(periodStart, periodEnd, periodReturn, reason, previousTime, previousEquity,
                    close == null ? null : AsDateTimeOffset(close.TimeUtc), close?.Equity,
                    start > periodStart || end < periodEnd, warnings ?? (reason == null ? [] : ["reconciliation-exception"])));
            }

            WLPeriodSeries Series(List<WLPeriodReturnRow> rows)
            {
                if (unavailableReason != null || !rows.Any(row => row.Return.HasValue))
                {
                    var reason = input.EquityPoints.Count == 0 ? "no-eligible-observations" : "no-numeric-period-returns";
                    return new WLPeriodSeries("unavailable", unavailableReason ?? reason, "fraction", rows);
                }
                var partial = rows.Any(row => !row.Return.HasValue || row.IsPartial || row.Warnings.Count != 0);
                return new WLPeriodSeries(partial ? "partial" : "available", null, "fraction", rows);
            }
        }

        private static List<string> AnnualWarnings(List<WLPeriodReturnRow> months, int first, int endIndex, WLScoreCardEquityPoint? annualClose)
        {
            var missingBoundary = months[first].PreviousCloseEquity == null || months[first].CloseEquity == null ||
                months[endIndex].CloseTimeUtc == null || months[endIndex].CloseTimeUtc?.UtcDateTime != annualClose?.TimeUtc;
            var gap = false;
            var nonPositive = false;
            for (var i = first; i <= endIndex; i++)
            {
                gap |= i > first && i < endIndex && months[i].CloseEquity == null;
                nonPositive |= months[i].PreviousCloseEquity <= 0m;
            }
            if (!missingBoundary && !gap && !nonPositive)
            {
                return [];
            }
            var warnings = new List<string>();
            if (missingBoundary)
            {
                warnings.Add("missing-monthly-boundary");
            }
            if (gap)
            {
                warnings.Add("interior-gap");
            }
            if (nonPositive)
            {
                warnings.Add("non-positive-monthly-denominator");
            }
            warnings.Add("reconciliation-exception");
            return warnings;
        }

        internal static WLPeriodArtifact Reconcile(WLPeriodArtifact artifact, decimal endingEquity)
        {
            var months = artifact.Monthly.Rows;
            if (months.Count == 0)
            {
                return artifact;
            }
            var index = 0;
            decimal? overallGrowth = artifact.StartingEquity > 0m ? 1m : null;
            try
            {
                foreach (var year in artifact.Annual.Rows)
                {
                    decimal? yearGrowth = 1m;
                    while (index < months.Count && months[index].PeriodStart.Year == year.PeriodStart.Year)
                    {
                        var growth = 1m + months[index++].Return;
                        yearGrowth *= growth;
                        overallGrowth *= growth;
                    }
                    // A partial year can close in a later calendar month than the last generated month.
                    if (yearGrowth.HasValue && year.Return.HasValue && index > 0 &&
                        months[index - 1].CloseTimeUtc == year.CloseTimeUtc && !Matches(yearGrowth.Value - 1m, year.Return.Value))
                    {
                        return Failed();
                    }
                }
                return overallGrowth.HasValue && !Matches(overallGrowth.Value - 1m, endingEquity / artifact.StartingEquity - 1m)
                    ? Failed() : artifact;
            }
            catch (OverflowException)
            {
                return Failed();
            }

            static bool Matches(decimal actual, decimal expected) =>
                Math.Abs(actual - expected) <= 1e-24m * Math.Max(1m, Math.Abs(expected));

            WLPeriodArtifact Failed()
            {
                var failed = new WLPeriodSeries("unavailable", "reconciliation-failed", "fraction", []);
                return artifact with { Monthly = failed, Annual = failed };
            }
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
