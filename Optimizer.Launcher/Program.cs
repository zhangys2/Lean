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

using Newtonsoft.Json;
using QuantConnect.Configuration;
using QuantConnect.Logging;
using QuantConnect.Optimizer;
using QuantConnect.Optimizer.Objectives;
using QuantConnect.Optimizer.Parameters;
using QuantConnect.Optimizer.Strategies;
using QuantConnect.Util;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace QuantConnect.Optimizer.Launcher
{
    /// <summary>
    /// Outcome of one out-of-sample child process: either the result JSON or a specific failure reason.
    /// </summary>
    internal sealed class WLSingleBacktestResult
    {
        public string Json { get; init; }

        /// <summary>The child's own log, carrying the native STATISTICS:: OrderListHash line.</summary>
        public string LogText { get; init; }

        public string FailureReason { get; init; }
    }

    public class Program
    {
        public static int Main(string[] args)
        {
            ClearActiveWalkForwardWindow();

            // Parse report arguments and merge with config to use in the optimizer
            if (args.Length > 0)
            {
                var cliArguments = OptimizerArgumentParser.ParseArguments(args);
                // Unknown arguments throw, so arguments that parse to no options only requested help or version, already shown
                if (cliArguments.Count == 0)
                {
                    return 0;
                }
                Config.MergeCommandLineArgumentsWithConfiguration(cliArguments);
            }

            using var endedEvent = new ManualResetEvent(false);
            LeanOptimizer optimizer = null;

            try
            {
                Log.DebuggingEnabled = Config.GetBool("debug-mode");
                Log.FilePath = Path.Combine(Config.Get("results-destination-folder"), "log.txt");
                Log.LogHandler = Composer.Instance.GetExportedValueByTypeName<ILogHandler>(Config.Get("log-handler", "CompositeLogHandler"));

                // TODO(P4-T6): merge WLParameterExport snapshots into walk-forward summaries when export lands.
                var packet = BuildOptimizationPacket();
                var optimizerType = Config.Get("optimization-launcher", typeof(ConsoleLeanOptimizer).Name);
                optimizer = (LeanOptimizer)Activator.CreateInstance(Composer.Instance.GetExportedTypes<LeanOptimizer>().Single(x => x.Name == optimizerType), packet);

                if (Config.GetBool("estimate", false))
                {
                    var backtestsCount = optimizer.GetCurrentEstimate();
                    Log.Trace($"Optimization estimate: {backtestsCount}");

                    optimizer.DisposeSafely();
                    endedEvent.Set();
                }
                else if (Config.GetBool("wl-walk-forward", false))
                {
                    RunWalkForward(optimizer, packet, endedEvent);
                }
                else
                {
                    optimizer.Start();

                    optimizer.Ended += (s, e) =>
                    {
                        WriteOutputs(optimizer);
                        optimizer.DisposeSafely();
                        endedEvent.Set();
                    };
                }
            }
            catch (Exception e)
            {
                Log.Error(e);
                optimizer?.DisposeSafely();
                return 1;
            }

            // Wait until the optimizer has stopped running before exiting
            endedEvent.WaitOne();
            return 0;
        }

        internal static OptimizationNodePacket BuildOptimizationPacket()
        {
            var wlOptimizationEnabled = Config.GetBool("wl-optimization-table", false)
                || Config.GetBool("wl-walk-forward", false);
            var optimizationStrategyName = ResolveOptimizationStrategy(
                Config.Get("optimization-strategy", string.Empty),
                wlOptimizationEnabled);
            var channel = Config.Get("data-channel");
            var optimizationId = Config.Get("optimization-id", Guid.NewGuid().ToString());
            var defaultCriterion = ResolveDefaultCriterion(wlOptimizationEnabled);
            var packet = new OptimizationNodePacket
            {
                OptimizationId = optimizationId,
                OptimizationStrategy = optimizationStrategyName,
                OptimizationStrategySettings = (OptimizationStrategySettings)JsonConvert.DeserializeObject(Config.Get(
                    "optimization-strategy-settings",
                    "{\"$type\":\"QuantConnect.Optimizer.Strategies.OptimizationStrategySettings, QuantConnect.Optimizer\"}"), new JsonSerializerSettings() { TypeNameHandling = TypeNameHandling.All }),
                Criterion = JsonConvert.DeserializeObject<Target>(Config.Get("optimization-criterion", defaultCriterion)),
                Constraints = JsonConvert.DeserializeObject<List<Constraint>>(Config.Get("constraints", "[]")).AsReadOnly(),
                OptimizationParameters = JsonConvert.DeserializeObject<HashSet<OptimizationParameter>>(Config.Get("parameters", "[]")),
                MaximumConcurrentBacktests = Config.GetInt("maximum-concurrent-backtests", Math.Max(1, Environment.ProcessorCount / 2)),
                Channel = channel,
            };

            var outOfSampleMaxEndDate = Config.Get("out-of-sample-max-end-date");
            if (!string.IsNullOrEmpty(outOfSampleMaxEndDate))
            {
                packet.OutOfSampleMaxEndDate = Time.ParseDate(outOfSampleMaxEndDate);
            }

            packet.OutOfSampleDays = Config.GetInt("out-of-sample-days");
            return packet;
        }

        internal static string ResolveDefaultCriterion(bool wlOptimizationEnabled)
        {
            return wlOptimizationEnabled
                ? $"{{\"target\":\"{WLTableConfig.DefaultObjectiveColumn}\", \"extremum\":\"max\"}}"
                : "{\"target\":\"Statistics.TotalProfit\", \"extremum\":\"max\"}";
        }

        internal static string ResolveOptimizationStrategy(string configuredName, bool wlOptimizationEnabled)
        {
            if (!string.IsNullOrWhiteSpace(configuredName))
            {
                return configuredName;
            }

            return wlOptimizationEnabled
                ? typeof(GridSearchOptimizationStrategy).FullName
                : new OptimizationNodePacket().OptimizationStrategy;
        }

        private static void RunWalkForward(LeanOptimizer optimizerPrototype, OptimizationNodePacket packet, ManualResetEvent endedEvent)
        {
            ClearActiveWalkForwardWindow();
            try
            {
                var options = WLWalkForward.ParseFromConfig();
                var windows = PlanWalkForward(options);
                var leanLocation = Config.Get("lean-binaries-location",
                    Path.Combine(Directory.GetCurrentDirectory(), "../../../Launcher/bin/Debug/QuantConnect.Lean.Launcher.dll"));
                // The gate child appends --close-automatically true itself (WLWalkForward.
                // BuildGateChildArguments); callers must not pass the option, so it is left out here.
                var feasibility = WLWalkForward.TryFeasibilityGate(leanLocation,
                    BuildLeanAlgorithmArguments(includeCloseAutomatically: false), options);
                if (!feasibility.Passed)
                {
                    throw new InvalidOperationException($"WL walk-forward blocked: {feasibility.Reason}");
                }

                var resultRoot = Config.Get("results-destination-folder", Directory.GetCurrentDirectory());
                var completed = new List<WLWalkForwardWindow>();

                foreach (var window in windows)
                {
                    LeanOptimizer windowOptimizer = null;
                    try
                    {
                        Config.Set("wl-active-wf-start", window.InSampleStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                        Config.Set("wl-active-wf-end", window.InSampleEndExclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

                        windowOptimizer = CreateOptimizer(CreateWindowPacket(packet));
                        var windowResult = WaitForOptimization(windowOptimizer, writeOutputs: false);
                        var parameterSet = windowResult?.ParameterSet?.Value;
                        if (parameterSet == null)
                        {
                            throw new InvalidOperationException($"WL walk-forward window {window.Index} produced no winning parameter set.");
                        }

                        var selected = parameterSet.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

                        Config.Set("wl-active-wf-start", window.OutOfSampleStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                        Config.Set("wl-active-wf-end", window.OutOfSampleEndExclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

                        var oosResult = RunSingleBacktest(leanLocation, selected);
                        if (!string.IsNullOrEmpty(oosResult.FailureReason))
                        {
                            throw new InvalidOperationException(
                                $"WL walk-forward window {window.Index} out-of-sample backtest failed: {oosResult.FailureReason}");
                        }

                        var oosJson = oosResult.Json;
                        var inSampleRows = (windowOptimizer as ConsoleLeanOptimizer)?.CapturedRunRows?.ToList()
                            ?? new List<WLRunRow>();
                        WriteWalkForwardWindowTable(resultRoot, window.Index, inSampleRows, selected, oosJson,
                            oosResult.LogText, windowResult?.BacktestId);
                        var oosApr = TryReadStatistic(oosJson, "Compounding Annual Return");
                        var isApr = TryReadStatistic(windowResult?.JsonBacktestResult, "Compounding Annual Return");
                        // Report, never re-rank: the window's native selection may be a row the table marks failed.
                        var nativeWarning = WLNativeSelectionWarning.Create(selected, inSampleRows, windowResult?.BacktestId);
                        completed.Add(new WLWalkForwardWindow
                        {
                            Index = window.Index,
                            NativeSelectionWarning = nativeWarning?.Message,
                            InSampleStart = window.InSampleStart,
                            InSampleEndExclusive = window.InSampleEndExclusive,
                            OutOfSampleStart = window.OutOfSampleStart,
                            OutOfSampleEndExclusive = window.OutOfSampleEndExclusive,
                            SelectedParameters = selected,
                            InSampleAnnualReturn = isApr,
                            OutOfSampleAnnualReturn = oosApr
                        });
                    }
                    finally
                    {
                        windowOptimizer?.DisposeSafely();
                    }
                }

                WLWalkForward.WriteSummary(resultRoot, completed);
                optimizerPrototype.DisposeSafely();
                endedEvent.Set();
            }
            finally
            {
                ClearActiveWalkForwardWindow();
            }
        }

        internal static IReadOnlyList<WLWalkForwardWindow> PlanWalkForward(WLWalkForwardOptions options)
        {
            var windows = WLWalkForward.Plan(options);
            if (windows.Count == 0)
            {
                throw new InvalidOperationException("WL walk-forward produced no windows for the configured range.");
            }

            if (windows.Count < 2)
            {
                throw new InvalidOperationException(
                    $"WL walk-forward requires at least two windows for the configured range {options.Start:yyyy-MM-dd} (inclusive) to {options.EndExclusive:yyyy-MM-dd} (exclusive); " +
                    $"got {windows.Count}. Two windows are required for the distinct-window feasibility proof.");
            }

            return windows;
        }

        internal static void WriteWalkForwardWindowTable(
            string resultRoot,
            int windowIndex,
            IReadOnlyList<WLRunRow> inSampleRows,
            IReadOnlyDictionary<string, string> selectedParameters,
            string oosJson,
            string oosLog = null,
            string nativeSelectedRunId = null)
        {
            if (!Config.GetBool("wl-optimization-table", false))
            {
                return;
            }

            var options = WLTableConfig.ParseFromConfig().WithWalkForwardTies();
            // Only in-sample candidates are ranked: the holdout is a sample, not a selection input.
            var rows = WLOptimizationTable.RankRows(options, inSampleRows).ToList();
            var parsedHoldout = WLRunRow.FromBacktestResult(
                $"oos-{windowIndex:00}",
                new ParameterSet(0, selectedParameters.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)),
                oosJson,
                options);
            rows.Add(new WLRunRow
            {
                Rank = 0,
                RunId = parsedHoldout.RunId,
                Parameters = parsedHoldout.Parameters,
                ProcessStatus = "out-of-sample",
                OrderListHash = parsedHoldout.OrderListHash,
                Metrics = parsedHoldout.Metrics,
                ObjectiveValue = parsedHoldout.ObjectiveValue
            });

            var windowDirectory = Path.Combine(resultRoot, $"wl-window-{windowIndex:00}");
            // The holdout child runs in a temp folder that is deleted after parsing. Keep its
            // result alongside the published table so the oos-* row hash can be re-checked.
            Directory.CreateDirectory(windowDirectory);
            File.WriteAllText(Path.Combine(windowDirectory, $"oos-{windowIndex:00}.json"), oosJson);
            if (oosLog != null)
            {
                File.WriteAllText(Path.Combine(windowDirectory, $"oos-{windowIndex:00}-log.txt"), oosLog);
            }
            WLOptimizationTable.WritePreRanked(windowDirectory, options, rows, selectedParameters, nativeSelectedRunId);
        }

        private static void RunStandardOptimization(LeanOptimizer optimizer, ManualResetEvent endedEvent)
        {
            optimizer.Start();
            optimizer.Ended += (s, e) =>
            {
                WriteOutputs(optimizer);
                optimizer.DisposeSafely();
                endedEvent.Set();
            };
        }

        private static OptimizationNodePacket CreateWindowPacket(OptimizationNodePacket template)
        {
            var wlOptimizationEnabled = Config.GetBool("wl-optimization-table", false)
                || Config.GetBool("wl-walk-forward", false);
            var criterionText = Config.Get("optimization-criterion", ResolveDefaultCriterion(wlOptimizationEnabled));
            return new OptimizationNodePacket
            {
                OptimizationId = template.OptimizationId,
                OptimizationStrategy = template.OptimizationStrategy,
                OptimizationStrategySettings = template.OptimizationStrategySettings,
                // The Target carries mutable Current state; each window must get a fresh one.
                Criterion = JsonConvert.DeserializeObject<Target>(criterionText),
                Constraints = template.Constraints,
                OptimizationParameters = template.OptimizationParameters,
                MaximumConcurrentBacktests = template.MaximumConcurrentBacktests,
                Channel = template.Channel,
                OutOfSampleMaxEndDate = template.OutOfSampleMaxEndDate,
                OutOfSampleDays = template.OutOfSampleDays
            };
        }

        private static LeanOptimizer CreateOptimizer(OptimizationNodePacket packet)
        {
            var optimizerType = Config.Get("optimization-launcher", typeof(ConsoleLeanOptimizer).Name);
            return (LeanOptimizer)Activator.CreateInstance(Composer.Instance.GetExportedTypes<LeanOptimizer>().Single(x => x.Name == optimizerType), packet);
        }

        private static OptimizationResult WaitForOptimization(LeanOptimizer optimizer, bool writeOutputs = true)
        {
            OptimizationResult result = null;
            using var finished = new ManualResetEvent(false);
            var signaled = 0;
            EventHandler<OptimizationResult> handler = (s, e) =>
            {
                result = e;
                if (Interlocked.Exchange(ref signaled, 1) != 0)
                {
                    return;
                }

                if (writeOutputs)
                {
                    WriteOutputs(optimizer);
                }

                try
                {
                    finished.Set();
                }
                catch (ObjectDisposedException)
                {
                    // the wait has already completed and the event was disposed
                }
            };
            optimizer.Ended += handler;
            try
            {
                optimizer.Start();
                if (!finished.WaitOne(TimeSpan.FromHours(6)))
                {
                    throw new TimeoutException("The walk-forward in-sample optimizer timed out.");
                }
            }
            finally
            {
                optimizer.Ended -= handler;
            }

            if (result == null)
            {
                throw new InvalidOperationException("The walk-forward in-sample optimizer returned no result.");
            }

            return result;
        }

        internal static WLSingleBacktestResult RunSingleBacktest(
            string leanLocation,
            IReadOnlyDictionary<string, string> parameters)
        {
            return RunSingleBacktest(leanLocation, parameters, TimeSpan.FromMinutes(30), null);
        }

        internal static WLSingleBacktestResult RunSingleBacktest(
            string leanLocation,
            IReadOnlyDictionary<string, string> parameters,
            TimeSpan timeout,
            Func<ProcessStartInfo, Process> processStarter)
        {
            if (string.IsNullOrWhiteSpace(leanLocation) || !File.Exists(leanLocation))
            {
                return FailedSingleBacktest("Lean launcher binaries are not available for the out-of-sample backtest.");
            }

            var root = Path.Combine(Path.GetTempPath(), $"wl-oos-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            Process process = null;
            try
            {
                var parameterParts = parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => $"{pair.Key}:{pair.Value}")
                    .ToList();
                var activeStart = Config.Get("wl-active-wf-start");
                var activeEnd = Config.Get("wl-active-wf-end");
                if (!string.IsNullOrEmpty(activeStart) && !string.IsNullOrEmpty(activeEnd))
                {
                    parameterParts.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{WLWalkForward.StartParameter}:{DateTime.Parse(activeStart, CultureInfo.InvariantCulture):yyyyMMdd}"));
                    parameterParts.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{WLWalkForward.EndParameter}:{DateTime.Parse(activeEnd, CultureInfo.InvariantCulture):yyyyMMdd}"));
                }

                var arguments = $"--results-destination-folder \"{root}\" --algorithm-id \"oos\" {BuildLeanAlgorithmArguments()} --parameters {string.Join(',', parameterParts)}";
                process = (processStarter ?? (startInfo => Process.Start(startInfo)))
                    (ConsoleLeanOptimizer.CreateLeanStartInfo(leanLocation, arguments));
                if (process == null)
                {
                    return FailedSingleBacktest("out-of-sample Lean process could not be started.");
                }

                if (!WaitForBacktestExit(process, timeout))
                {
                    return FailedSingleBacktest($"out-of-sample backtest timed out after {timeout}.");
                }

                if (process.ExitCode != 0)
                {
                    return FailedSingleBacktest($"out-of-sample backtest exited with code {process.ExitCode}.");
                }

                var jsonPath = Path.Combine(root, "oos.json");
                if (!File.Exists(jsonPath))
                {
                    return FailedSingleBacktest("out-of-sample backtest did not write oos.json.");
                }

                var json = File.ReadAllText(jsonPath);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return FailedSingleBacktest("out-of-sample result JSON was empty.");
                }

                // The holdout result folder is deleted below; keep its native log so the
                // published holdout row can be checked against the child's own hash line.
                var logPath = Path.Combine(root, "log.txt");
                return new WLSingleBacktestResult
                {
                    Json = json,
                    LogText = File.Exists(logPath) ? File.ReadAllText(logPath) : null
                };
            }
            catch (Exception exception)
            {
                KillProcessTree(process);
                return FailedSingleBacktest($"out-of-sample backtest failed: {exception.Message}");
            }
            finally
            {
                process?.Dispose();
                try
                {
                    Directory.Delete(root, recursive: true);
                }
                catch
                {
                }
            }
        }

        private static WLSingleBacktestResult FailedSingleBacktest(string reason)
        {
            return new WLSingleBacktestResult { FailureReason = reason };
        }

        internal static bool WaitForBacktestExit(Process process, TimeSpan timeout)
        {
            if (process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                return true;
            }

            KillProcessTree(process);
            return false;
        }

        private static void KillProcessTree(Process process)
        {
            try
            {
                if (process != null && !process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit((int)TimeSpan.FromSeconds(30).TotalMilliseconds);
                }
            }
            catch
            {
                // best-effort cleanup of a child that could not be stopped
            }
        }

        /// <summary>
        /// The algorithm arguments shared by the walk-forward children. The gate child is built
        /// without the close option (<paramref name="includeCloseAutomatically"/> false): it
        /// appends <c>--close-automatically true</c> itself and callers must not pass the option.
        /// The out-of-sample child keeps the option from optimizer-close-automatically.
        /// </summary>
        internal static string BuildLeanAlgorithmArguments(bool includeCloseAutomatically = true)
        {
            var arguments = string.Empty;
            var algorithmTypeName = Config.Get("algorithm-type-name");
            if (!string.IsNullOrEmpty(algorithmTypeName))
            {
                arguments += $" --algorithm-type-name \"{algorithmTypeName}\"";
            }

            var algorithmLanguage = Config.Get("algorithm-language");
            if (!string.IsNullOrEmpty(algorithmLanguage))
            {
                arguments += $" --algorithm-language \"{algorithmLanguage}\"";
            }

            var algorithmLocation = Config.Get("algorithm-location");
            if (!string.IsNullOrEmpty(algorithmLocation))
            {
                arguments += $" --algorithm-location \"{algorithmLocation}\"";
            }

            if (includeCloseAutomatically)
            {
                var closeLeanAutomatically = Config.GetBool("optimizer-close-automatically", true);
                arguments += $" --close-automatically {closeLeanAutomatically}";
            }
            return arguments;
        }

        private static decimal? TryReadStatistic(string json, string name)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var token = Newtonsoft.Json.Linq.JObject.Parse(json);
            if (!token.TryGetValue("Statistics", StringComparison.OrdinalIgnoreCase, out var statisticsToken)
                || statisticsToken is not Newtonsoft.Json.Linq.JObject statistics
                || !statistics.TryGetValue(name, StringComparison.OrdinalIgnoreCase, out var valueToken))
            {
                return null;
            }

            var text = valueToken.ToString().Replace("%", string.Empty, StringComparison.Ordinal).Trim();
            return decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : null;
        }

        private static void WriteOutputs(LeanOptimizer optimizer)
        {
            if (optimizer is ConsoleLeanOptimizer consoleOptimizer)
            {
                consoleOptimizer.WriteOptimizationTableIfEnabled();
            }
        }

        internal static void ClearActiveWalkForwardWindow()
        {
            Config.Set("wl-active-wf-start", string.Empty);
            Config.Set("wl-active-wf-end", string.Empty);
        }
    }
}