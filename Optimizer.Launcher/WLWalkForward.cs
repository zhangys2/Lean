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
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QuantConnect.Configuration;
using QuantConnect.Logging;
using QuantConnect.Util;

namespace QuantConnect.Optimizer.Launcher
{
    public enum WLWalkForwardIsMode
    {
        Sliding,
        Expanding
    }

    /// <summary>
    /// Walk-forward planning options. Calendar windows use half-open <c>[start, end)</c> intervals.
    /// </summary>
    public sealed class WLWalkForwardOptions
    {
        public DateTime Start { get; init; }

        /// <summary>Exclusive end of the total walk-forward range.</summary>
        public DateTime EndExclusive { get; init; }

        public int InSampleDays { get; init; }

        public int OutOfSampleDays { get; init; }

        public int StrideDays { get; init; }

        public WLWalkForwardIsMode Mode { get; init; } = WLWalkForwardIsMode.Sliding;

        /// <summary>When set, the first OOS length is <c>max(1, floor(firstWindowDays * percent / 100))</c>.</summary>
        public int? FirstOutOfSamplePercent { get; init; }
    }

    public sealed class WLWalkForwardWindow
    {
        public int Index { get; init; }

        public DateTime InSampleStart { get; init; }

        public DateTime InSampleEndExclusive { get; init; }

        public DateTime OutOfSampleStart { get; init; }

        public DateTime OutOfSampleEndExclusive { get; init; }

        public DateTime LeanInSampleEndInclusive => InSampleEndExclusive.AddDays(-1);

        public DateTime LeanOutOfSampleEndInclusive => OutOfSampleEndExclusive.AddDays(-1);

        public IReadOnlyDictionary<string, string> SelectedParameters { get; init; }

        /// <summary>
        /// Set when the natively selected parameter set is a row the in-sample table marks failed.
        /// Reported for visibility only; it does not change the table's ranking.
        /// </summary>
        public string NativeSelectionWarning { get; init; }

        public decimal? InSampleAnnualReturn { get; init; }

        public decimal? OutOfSampleAnnualReturn { get; init; }

        public decimal? EfficiencyRatio
        {
            get
            {
                if (!InSampleAnnualReturn.HasValue || InSampleAnnualReturn.Value <= 0m || !OutOfSampleAnnualReturn.HasValue)
                {
                    return null;
                }

                return OutOfSampleAnnualReturn.Value / InSampleAnnualReturn.Value;
            }
        }
    }

    public sealed class WLWalkForwardFeasibilityResult
    {
        public bool Passed { get; init; }

        public string Reason { get; init; }
    }

    /// <summary>
    /// Proof captured from one isolated child run used by the feasibility gate.
    /// </summary>
    internal sealed class WLWalkForwardGateChildResult
    {
        public string Metric { get; init; }

        public string FirstTradeDate { get; init; }

        public bool WarmupObserved { get; init; }

        public DateTime? StartDate { get; init; }

        public DateTime? EndDate { get; init; }

        /// <summary>Process/IO failure, kept separate from a strategy that failed the date proof.</summary>
        public string FailureReason { get; init; }
    }

    /// <summary>
    /// Plans walk-forward windows and optionally validates date isolation using child Lean processes.
    /// </summary>
    public static class WLWalkForward
    {
        internal const string StartParameter = "wl-wf-start";
        internal const string EndParameter = "wl-wf-end";

        public static IReadOnlyList<WLWalkForwardWindow> Plan(WLWalkForwardOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.EndExclusive <= options.Start)
            {
                throw new ArgumentException("The walk-forward range must be positive.");
            }

            if (options.InSampleDays <= 0 || options.OutOfSampleDays <= 0 || options.StrideDays <= 0)
            {
                throw new ArgumentException("Walk-forward day counts must be positive.");
            }

            if (!Enum.IsDefined(options.Mode))
            {
                throw new ArgumentOutOfRangeException(nameof(options.Mode), options.Mode, "Unknown walk-forward mode.");
            }

            var windows = new List<WLWalkForwardWindow>();
            var index = 0;
            var isStart = options.Start;
            var fixedIsStart = options.Start;

            while (true)
            {
                DateTime isEndExclusive;
                if (options.Mode == WLWalkForwardIsMode.Expanding)
                {
                    isEndExclusive = options.Start.AddDays(options.InSampleDays + index * options.StrideDays);
                }
                else
                {
                    isEndExclusive = isStart.AddDays(options.InSampleDays);
                }

                var oosStart = isEndExclusive;
                var oosDays = index == 0
                    ? ResolveFirstOutOfSampleDays(options)
                    : options.OutOfSampleDays;
                var oosEndExclusive = oosStart.AddDays(oosDays);
                if (oosEndExclusive > options.EndExclusive)
                {
                    break;
                }

                windows.Add(new WLWalkForwardWindow
                {
                    Index = index,
                    InSampleStart = options.Mode == WLWalkForwardIsMode.Expanding ? fixedIsStart : isStart,
                    InSampleEndExclusive = isEndExclusive,
                    OutOfSampleStart = oosStart,
                    OutOfSampleEndExclusive = oosEndExclusive
                });

                index++;
                isStart = isStart.AddDays(options.StrideDays);
                // index has already advanced: the next window always uses the configured OOS length,
                // not the (possibly longer) first OOS length of the window just added.
                if (options.Mode == WLWalkForwardIsMode.Sliding)
                {
                    if (isStart.AddDays(options.InSampleDays + options.OutOfSampleDays) > options.EndExclusive)
                    {
                        break;
                    }
                }
                else if (fixedIsStart.AddDays(options.InSampleDays + index * options.StrideDays + options.OutOfSampleDays) > options.EndExclusive)
                {
                    break;
                }
            }

            return windows;
        }

        /// <summary>
        /// Runs the walk-forward feasibility gate. <paramref name="algorithmArguments"/> must not
        /// contain <c>--close-automatically</c> (any form): the gate child is always started with
        /// that option appended once, with value true, and a caller-passed occurrence would reach
        /// the child twice. Program builds the gate's arguments without the option.
        /// </summary>
        public static WLWalkForwardFeasibilityResult TryFeasibilityGate(string leanLocation, string algorithmArguments)
        {
            return TryFeasibilityGate(leanLocation, algorithmArguments, ParseFromConfig());
        }

        /// <summary>
        /// Runs the walk-forward feasibility gate. <paramref name="algorithmArguments"/> must not
        /// contain <c>--close-automatically</c> (any form): the gate child is always started with
        /// that option appended once, with value true, and a caller-passed occurrence would reach
        /// the child twice. Program builds the gate's arguments without the option.
        /// </summary>
        public static WLWalkForwardFeasibilityResult TryFeasibilityGate(
            string leanLocation,
            string algorithmArguments,
            WLWalkForwardOptions options)
        {
            return TryFeasibilityGateCore(leanLocation, algorithmArguments, options, null);
        }

        /// <summary>
        /// Gate core. <paramref name="algorithmArguments"/> must not contain
        /// <c>--close-automatically</c>; the gate child appends the option itself, once, with true.
        /// </summary>
        internal static WLWalkForwardFeasibilityResult TryFeasibilityGateCore(
            string leanLocation,
            string algorithmArguments,
            WLWalkForwardOptions options,
            Func<DateTime, DateTime, WLWalkForwardGateChildResult> runChild)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (string.IsNullOrWhiteSpace(leanLocation) || !File.Exists(leanLocation))
            {
                return new WLWalkForwardFeasibilityResult
                {
                    Passed = false,
                    Reason = "Lean launcher binaries are not available to validate walk-forward date isolation."
                };
            }

            var plan = Plan(options);
            if (plan.Count < 2)
            {
                return new WLWalkForwardFeasibilityResult
                {
                    Passed = false,
                    Reason = $"The configured range {options.Start:yyyy-MM-dd} (inclusive) to {options.EndExclusive:yyyy-MM-dd} (exclusive) produced {plan.Count} window(s); two windows are required for the distinct-window feasibility proof."
                };
            }

            var runner = runChild ?? ((start, endExclusive) => RunIsolatedChild(leanLocation, algorithmArguments, start, endExclusive));
            var requestedRanges = new List<(DateTime Start, DateTime End)>();
            var observedRanges = new List<(DateTime Start, DateTime End)>();
            foreach (var window in plan.Take(2))
            {
                requestedRanges.Add((window.InSampleStart, window.InSampleEndExclusive));
                var result = runner(window.InSampleStart, window.InSampleEndExclusive);
                if (result == null || !string.IsNullOrEmpty(result.FailureReason))
                {
                    return Failed(result?.FailureReason ?? $"Walk-forward child {window.Index} produced no result.");
                }

                if (!ProvesIsolation(result, window.InSampleStart, window.InSampleEndExclusive))
                {
                    return new WLWalkForwardFeasibilityResult
                    {
                        Passed = false,
                        Reason = $"Walk-forward child {window.Index} did not prove isolated dates, an in-window first trade, and fresh warmup. The strategy must call UseWLWalkForwardDates and publish WL_GateMetric/WL_GateFirstTrade/WL_GateWarmupObserved."
                    };
                }

                observedRanges.Add((result.StartDate.Value.Date, result.EndDate.Value.Date));
            }

            var firstWindow = plan[0];
            requestedRanges.Add((firstWindow.OutOfSampleStart, firstWindow.OutOfSampleEndExclusive));
            var oosResult = runner(firstWindow.OutOfSampleStart, firstWindow.OutOfSampleEndExclusive);
            if (oosResult == null || !string.IsNullOrEmpty(oosResult.FailureReason))
            {
                return Failed(oosResult?.FailureReason ?? "The out-of-sample gate child produced no result.");
            }

            if (!ProvesIsolation(oosResult, firstWindow.OutOfSampleStart, firstWindow.OutOfSampleEndExclusive))
            {
                return new WLWalkForwardFeasibilityResult
                {
                    Passed = false,
                    Reason = "The out-of-sample child did not prove its isolated dates, in-window first trade, and fresh warmup. The strategy must call UseWLWalkForwardDates and publish WL_GateMetric/WL_GateFirstTrade/WL_GateWarmupObserved."
                };
            }

            observedRanges.Add((oosResult.StartDate.Value.Date, oosResult.EndDate.Value.Date));
            // Each child already proved its own requested range, in-window first trade and warmup.
            // Repeated ranges are legitimate: with stride == in-sample length, window 1's IS range is
            // window 0's OOS range. Prove distinctness against the distinct *requested* windows instead
            // of requiring all three children to occupy different ranges.
            var distinctRequested = requestedRanges.Distinct().Count();
            if (distinctRequested < 2 || observedRanges.Distinct().Count() != distinctRequested)
            {
                return new WLWalkForwardFeasibilityResult
                {
                    Passed = false,
                    Reason = "Walk-forward children did not demonstrate the distinct requested date windows."
                };
            }

            return new WLWalkForwardFeasibilityResult { Passed = true };
        }

        private static WLWalkForwardFeasibilityResult Failed(string reason)
        {
            return new WLWalkForwardFeasibilityResult { Passed = false, Reason = reason };
        }

        private static bool ProvesIsolation(WLWalkForwardGateChildResult result, DateTime start, DateTime endExclusive)
        {
            return result != null
                && string.Equals(result.Metric, start.ToString("yyyyMMdd", CultureInfo.InvariantCulture), StringComparison.Ordinal)
                && IsValidFirstTrade(result.FirstTradeDate, start, endExclusive)
                && result.WarmupObserved
                && result.StartDate.HasValue
                && result.StartDate.Value.Date == start.Date
                && result.EndDate.HasValue
                && result.EndDate.Value.Date == endExclusive.AddDays(-1).Date;
        }

        private static bool IsValidFirstTrade(string firstTradeDate, DateTime start, DateTime endExclusive)
        {
            return DateTime.TryParseExact(firstTradeDate, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var firstTrade)
                && firstTrade >= start.Date
                && firstTrade < endExclusive.Date;
        }

        private static int ResolveFirstOutOfSampleDays(WLWalkForwardOptions options)
        {
            if (!options.FirstOutOfSamplePercent.HasValue)
            {
                return options.OutOfSampleDays;
            }

            var firstWindowDays = options.InSampleDays + options.OutOfSampleDays;
            var scaled = (int)Math.Floor(firstWindowDays * options.FirstOutOfSamplePercent.Value / 100m);
            return Math.Max(1, scaled);
        }

        internal static readonly TimeSpan GateChildTimeout = TimeSpan.FromMinutes(5);

        /// <summary>
        /// The exact argument string the gate child is started with: the caller's algorithm
        /// arguments untouched, with <c>--close-automatically true</c> appended once. Lean waits
        /// at "Press any key to continue" (Queues/JobQueue.cs) when the option is false and stdin
        /// is open, which hangs the check until the timeout although the backtest finished. The
        /// caller's text is never rewritten — a quote-unaware rewrite drops quoted words and
        /// misses the '--close-automatically:false' form — so callers must not pass the option
        /// themselves (see TryFeasibilityGate); it is appended here, exactly once, with value true.
        /// </summary>
        internal static string BuildGateChildArguments(string root, string parameters, string algorithmArguments) =>
            $"--results-destination-folder \"{root}\" --algorithm-id \"gate\" --parameters {parameters} "
            + algorithmArguments + " --close-automatically true";

        private static WLWalkForwardGateChildResult FailedChild(string reason)
        {
            return new WLWalkForwardGateChildResult { FailureReason = reason };
        }

        private static WLWalkForwardGateChildResult RunIsolatedChild(
            string leanLocation,
            string algorithmArguments,
            DateTime start,
            DateTime endExclusive)
        {
            var windowText = $"{start:yyyy-MM-dd} (inclusive) to {endExclusive:yyyy-MM-dd} (exclusive)";
            var root = Path.Combine(Path.GetTempPath(), $"wl-wfo-gate-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var parameters = string.Join(',', new[]
                {
                    $"{StartParameter}:{start:yyyyMMdd}",
                    $"{EndParameter}:{endExclusive:yyyyMMdd}"
                });

                var startInfo = ConsoleLeanOptimizer.CreateLeanStartInfo(
                    leanLocation,
                    BuildGateChildArguments(root, parameters, algorithmArguments));

                using var process = Process.Start(startInfo);
                if (process == null)
                {
                    return FailedChild($"WL walk-forward gate child could not be started for window {windowText}.");
                }

                if (!WaitForGateChild(process, GateChildTimeout))
                {
                    return FailedChild($"WL walk-forward gate child timed out after {GateChildTimeout.TotalMinutes:0} minutes for window {windowText}.");
                }

                if (process.ExitCode != 0)
                {
                    return FailedChild($"WL walk-forward gate child exited with code {process.ExitCode} for window {windowText}.");
                }

                var jsonPath = Path.Combine(root, "gate.json");
                if (!File.Exists(jsonPath))
                {
                    return FailedChild($"WL walk-forward gate child did not write a result for window {windowText}.");
                }

                var parsed = JObject.Parse(File.ReadAllText(jsonPath));
                parsed.TryGetValue("Statistics", StringComparison.OrdinalIgnoreCase, out var statisticsToken);
                if (statisticsToken is not JObject)
                {
                    return FailedChild($"WL walk-forward gate child result for window {windowText} has no statistics.");
                }

                if (!parsed.TryGetValue("RuntimeStatistics", StringComparison.OrdinalIgnoreCase, out var runtimeToken)
                        || runtimeToken is not JObject runtimeStatistics)
                {
                    return FailedChild($"WL walk-forward gate child result for window {windowText} has no runtime statistics.");
                }

                runtimeStatistics.TryGetValue("WL_GateMetric", StringComparison.OrdinalIgnoreCase, out var metricToken);
                runtimeStatistics.TryGetValue("WL_GateFirstTrade", StringComparison.OrdinalIgnoreCase, out var firstTradeToken);
                runtimeStatistics.TryGetValue("WL_GateWarmupObserved", StringComparison.OrdinalIgnoreCase, out var warmupToken);
                parsed.TryGetValue("AlgorithmConfiguration", StringComparison.OrdinalIgnoreCase, out var configurationToken);
                return new WLWalkForwardGateChildResult
                {
                    Metric = metricToken?.ToString(),
                    FirstTradeDate = firstTradeToken?.ToString(),
                    WarmupObserved = string.Equals(warmupToken?.ToString(), bool.TrueString, StringComparison.OrdinalIgnoreCase),
                    StartDate = TryReadConfiguredDate(configurationToken as JObject, "StartDate"),
                    EndDate = TryReadConfiguredDate(configurationToken as JObject, "EndDate")
                };
            }
            catch (Exception exception)
            {
                Log.Error(exception, "WLWalkForward.TryFeasibilityGate(): child process failed");
                return FailedChild($"WL walk-forward gate child failed for window {windowText}: {exception.Message}");
            }
            finally
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                }
                catch
                {
                    // ignore cleanup failures in the gate
                }
            }
        }

        internal static bool WaitForGateChild(Process process, TimeSpan timeout)
        {
            if (process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                return true;
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit((int)TimeSpan.FromSeconds(30).TotalMilliseconds);
                }
            }
            catch
            {
                // best-effort cleanup of a child that could not be stopped
            }

            return false;
        }

        private static readonly string[] ConfigurationDateFormats =
        {
            // Quote the Z literal: an unquoted Z makes DateTime.TryParseExact convert to local time.
            "yyyy-MM-ddTHH:mm:ss'Z'",
            "yyyy-MM-dd"
        };

        internal static DateTime? TryReadConfiguredDate(JObject configuration, string name)
        {
            if (configuration == null
                    || !configuration.TryGetValue(name, StringComparison.OrdinalIgnoreCase, out var token)
                    || token == null
                    || token.Type == JTokenType.Null)
            {
                return null;
            }

            // JObject.Parse produces a Date token for Lean's ISO timestamps. Reading its value
            // avoids a culture-sensitive ToString() round-trip; .Date drops the inclusive end's time.
            if (token.Type == JTokenType.Date)
            {
                var value = token.Value<DateTime>();
                // Lean writes ISO timestamps with a trailing 'Z'. Depending on reader settings the
                // token can be UTC or converted to local time; recover the UTC calendar date either way.
                return (value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value).Date;
            }

            var text = token.Type == JTokenType.String ? token.Value<string>() : token.ToString(Formatting.None);
            return DateTime.TryParseExact(text, ConfigurationDateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date)
                ? date.Date
                : null;
        }

        public static void WriteSummary(string directory, IReadOnlyList<WLWalkForwardWindow> windows)
        {
            ArgumentException.ThrowIfNullOrEmpty(directory);
            ArgumentNullException.ThrowIfNull(windows);
            Directory.CreateDirectory(directory);
            var payload = windows.Select(window => new
            {
                window.Index,
                inSample = new
                {
                    start = window.InSampleStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    endExclusive = window.InSampleEndExclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    leanEnd = window.LeanInSampleEndInclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                },
                outOfSample = new
                {
                    start = window.OutOfSampleStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    endExclusive = window.OutOfSampleEndExclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    leanEnd = window.LeanOutOfSampleEndInclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                },
                selectedParameters = window.SelectedParameters,
                nativeSelectionWarning = window.NativeSelectionWarning,
                inSampleAnnualReturn = window.InSampleAnnualReturn,
                outOfSampleAnnualReturn = window.OutOfSampleAnnualReturn,
                efficiencyRatio = window.EfficiencyRatio
            });
            File.WriteAllText(
                Path.Combine(directory, "wl-walk-forward-summary.json"),
                Newtonsoft.Json.JsonConvert.SerializeObject(payload, Newtonsoft.Json.Formatting.Indented));
        }

        internal static WLWalkForwardOptions CreateDefaultOptions()
        {
            return new WLWalkForwardOptions
            {
                Start = new DateTime(2013, 10, 7),
                EndExclusive = new DateTime(2013, 10, 11),
                InSampleDays = 2,
                OutOfSampleDays = 1,
                StrideDays = 1
            };
        }

        public static WLWalkForwardOptions ParseFromConfig()
        {
            var defaults = CreateDefaultOptions();
            var start = Time.ParseDate(Config.Get("wl-walk-forward-start", defaults.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            var endExclusive = Time.ParseDate(Config.Get("wl-walk-forward-end-exclusive", defaults.EndExclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            var modeText = Config.Get("wl-walk-forward-mode", "sliding");
            if (!Enum.TryParse<WLWalkForwardIsMode>(modeText, ignoreCase: true, out var mode) || !Enum.IsDefined(mode))
            {
                throw new ArgumentException($"Unknown walk-forward mode '{modeText}'.", nameof(modeText));
            }

            int? firstOosPercent = null;
            var percentText = Config.Get("wl-walk-forward-first-oos-percent");
            if (!string.IsNullOrEmpty(percentText) && int.TryParse(percentText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent))
            {
                firstOosPercent = percent;
            }

            return new WLWalkForwardOptions
            {
                Start = start,
                EndExclusive = endExclusive,
                InSampleDays = Config.GetInt("wl-walk-forward-in-sample-days", defaults.InSampleDays),
                OutOfSampleDays = Config.GetInt("wl-walk-forward-out-of-sample-days", defaults.OutOfSampleDays),
                StrideDays = Config.GetInt("wl-walk-forward-stride-days", defaults.StrideDays),
                Mode = mode,
                FirstOutOfSamplePercent = firstOosPercent
            };
        }
    }
}