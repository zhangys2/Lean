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
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QuantConnect;
using QuantConnect.Configuration;
using QuantConnect.Logging;
using QuantConnect.Optimizer.Objectives;
using QuantConnect.Optimizer.Parameters;

namespace QuantConnect.Optimizer.Launcher
{
    internal static class WLTableConfig
    {
        internal const string DefaultObjectiveColumn = "Statistics.Sharpe Ratio";

        public static WLTableOptions ParseFromConfig()
        {
            var metricColumns = SplitConfigList(Config.Get("wl-optimization-table-metrics", string.Empty));
            var tieOrder = SplitConfigList(Config.Get("wl-optimization-table-parameter-tie-order", string.Empty));

            var defaultCriterion = $"{{\"target\":\"{DefaultObjectiveColumn}\", \"extremum\":\"max\"}}";
            var configuredCriterion = Config.Get("optimization-criterion", defaultCriterion);
            var objective = string.IsNullOrWhiteSpace(configuredCriterion) ? defaultCriterion : configuredCriterion;
            var objectiveJson = JObject.Parse(objective);
            var objectiveColumn = objectiveJson["target"]?.Value<string>() ?? DefaultObjectiveColumn;
            var target = Newtonsoft.Json.JsonConvert.DeserializeObject<Target>(objective);
            var maximize = target?.Extremum is not Minimization;

            var constraintsText = Config.Get("constraints", "[]");
            var constraints = string.IsNullOrWhiteSpace(constraintsText)
                ? new List<Constraint>()
                : JsonConvert.DeserializeObject<List<Constraint>>(constraintsText) ?? new List<Constraint>();

            return new WLTableOptions
            {
                MetricColumns = metricColumns,
                ObjectiveColumn = objectiveColumn,
                MaximizeObjective = maximize,
                ParameterTieOrder = tieOrder.Count == 0 ? null : tieOrder,
                Constraints = constraints,
                // Target.MoveAhead keeps the first completion on an equal objective. Standard
                // tables must rank ties the same way as the optimizer, not by parameter text.
                TieByCompletionOrder = true
            };
        }

        private static List<string> SplitConfigList(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return new List<string>();
            }

            return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }
    }
    /// <summary>
    /// Configuration for writing WL optimization run tables. Numeric objective and metric values
    /// use invariant decimal formatting; a percent sign is removed without scaling, so 12% is
    /// represented as 12 percentage points. A leading currency symbol is stripped before numeric
    /// parsing while the amount remains in the statistic's native currency unit. Non-numeric values are preserved.
    /// </summary>
    public sealed class WLTableOptions
    {
        public IReadOnlyList<string> MetricColumns { get; init; } = Array.Empty<string>();

        public string ObjectiveColumn { get; init; } = WLTableConfig.DefaultObjectiveColumn;

        public bool MaximizeObjective { get; init; } = true;

        /// <summary>
        /// Parameter names in tie-break order. When null, ordinal parameter name order is used.
        /// </summary>
        public IReadOnlyList<string> ParameterTieOrder { get; init; }

        /// <summary>Packet constraints used by the optimizer to reject candidate parameter sets.</summary>
        internal IReadOnlyList<Constraint> Constraints { get; init; } = Array.Empty<Constraint>();

        /// <summary>
        /// Walk-forward tables keep completion order on objective ties so rank one is the set
        /// StepBaseOptimizationStrategy actually selected; standard tables keep parameter tie-breaks.
        /// </summary>
        internal bool TieByCompletionOrder { get; init; }

        internal WLTableOptions WithWalkForwardTies()
        {
            return new WLTableOptions
            {
                MetricColumns = MetricColumns,
                ObjectiveColumn = ObjectiveColumn,
                MaximizeObjective = MaximizeObjective,
                ParameterTieOrder = ParameterTieOrder,
                Constraints = Constraints,
                TieByCompletionOrder = true
            };
        }
    }

    /// <summary>
    /// One row in the WL optimization table; JSON is never retained on the row beyond parsed scalars.
    /// </summary>
    public sealed class WLRunRow
    {
        public string RunId { get; init; }

        public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

        public string ProcessStatus { get; init; }

        public string OrderListHash { get; init; }

        public IReadOnlyDictionary<string, string> Metrics { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// Parsed objective scalar in the statistic's native unit (percentage points for percent-formatted values).
        /// </summary>
        public decimal? ObjectiveValue { get; init; }

        /// <summary>
        /// Objective parsed with Lean's own <see cref="Extensions.ToNormalizedDecimal"/> semantics so
        /// ranking agrees with the optimizer's winner. Displayed objective stays in the spec's units.
        /// </summary>
        internal decimal? RankValue { get; init; }

        /// <summary>True when the child completed and satisfies every packet constraint.</summary>
        internal bool IsFeasible { get; init; } = true;

        /// <summary>True when the child produced no usable result.</summary>
        internal bool IsFailed => string.Equals(ProcessStatus, "failed", StringComparison.Ordinal);

        /// <summary>State.Status read from the child's result document; null when there was no usable result.</summary>
        internal string StateStatus { get; init; }

        /// <summary>The child's observed process exit code; null when no process exit was observed.</summary>
        internal int? ExitCode { get; init; }

        public int Rank { get; set; }

        /// <summary>
        /// Builds a table row from a child result. A child is accepted only when its result status is
        /// Completed and its process exited cleanly; any other status (including a missing status,
        /// for example "RuntimeError") or nonzero exit code produces a failed, infeasible row.
        /// </summary>
        public static WLRunRow FromBacktestResult(
            string runId,
            ParameterSet parameterSet,
            string jsonBacktestResult,
            WLTableOptions options,
            int? exitCode = null)
        {
            var parameters = ParseParameters(parameterSet);
            if (string.IsNullOrEmpty(jsonBacktestResult))
            {
                return FailedRow(runId, parameters, null, exitCode);
            }

            JObject parsed;
            try
            {
                parsed = JObject.Parse(jsonBacktestResult);
            }
            catch (JsonException)
            {
                return FailedRow(runId, parameters, null, exitCode);
            }

            // BaseResultsHandler writes State.Status = "RuntimeError" on a failed child while still
            // saving a valid result document. A nonzero exit is equally fatal, even with a result file.
            var status = TryReadPath(parsed, "State.Status");
            var cleanExit = !exitCode.HasValue || exitCode.Value == 0;
            var completed = cleanExit
                && string.Equals(status, nameof(AlgorithmStatus.Completed), StringComparison.OrdinalIgnoreCase);
            if (!completed)
            {
                return FailedRow(runId, parameters, status, exitCode);
            }

            var metrics = ExtractMetrics(parsed, options?.MetricColumns);
            var objective = TryParseMetric(parsed, options?.ObjectiveColumn);
            var objectiveText = TryReadPath(parsed, options?.ObjectiveColumn);
            decimal? rankValue = null;
            if (objective.HasValue && !string.IsNullOrWhiteSpace(objectiveText))
            {
                try
                {
                    rankValue = objectiveText.ToNormalizedDecimal();
                }
                catch (Exception exception)
                {
                    Log.Debug($"WLRunRow.FromBacktestResult(): objective rank parse failed: {exception.Message}");
                    rankValue = objective;
                }
            }

            var feasible = MeetsConstraints(jsonBacktestResult, options?.Constraints);

            // Lean appends OrderListHash to the final result packet after the result JSON was stored,
            // so real child files usually lack it. Recompute the native hash from the saved orders.
            var hash = TryReadStatistic(parsed, "OrderListHash") ?? TryComputeOrderHash(jsonBacktestResult);

            return new WLRunRow
            {
                RunId = runId,
                Parameters = parameters,
                ProcessStatus = "completed",
                OrderListHash = hash,
                Metrics = metrics,
                ObjectiveValue = objective,
                RankValue = rankValue,
                IsFeasible = feasible,
                StateStatus = status,
                ExitCode = exitCode
            };
        }

        private static WLRunRow FailedRow(string runId, Dictionary<string, string> parameters, string stateStatus, int? exitCode)
        {
            return new WLRunRow
            {
                RunId = runId,
                Parameters = parameters,
                ProcessStatus = "failed",
                IsFeasible = false,
                StateStatus = stateStatus,
                ExitCode = exitCode,
                Metrics = new Dictionary<string, string>(StringComparer.Ordinal)
            };
        }

        private static Dictionary<string, string> ParseParameters(ParameterSet parameterSet)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (parameterSet?.Value == null)
            {
                return result;
            }

            foreach (var pair in parameterSet.Value.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                result[pair.Key] = pair.Value;
            }

            return result;
        }

        private static Dictionary<string, string> ExtractMetrics(JObject parsed, IReadOnlyList<string> metricColumns)
        {
            var metrics = new Dictionary<string, string>(StringComparer.Ordinal);
            if (metricColumns == null || metricColumns.Count == 0)
            {
                return metrics;
            }

            foreach (var column in metricColumns)
            {
                if (string.IsNullOrWhiteSpace(column))
                {
                    continue;
                }

                var text = TryReadPath(parsed, column);
                if (text == null)
                {
                    metrics[column] = null;
                }
                else
                {
                    var numericValue = TryParseMetric(parsed, column);
                    metrics[column] = numericValue.HasValue
                        ? numericValue.Value.ToString(CultureInfo.InvariantCulture)
                        : text;
                }
            }

            return metrics;
        }

        private static decimal? TryParseMetric(JObject parsed, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var token = ResolveToken(parsed, path);
            if (token == null || token.Type == JTokenType.Null)
            {
                return null;
            }

            var text = token.Type == JTokenType.String
                ? token.Value<string>()
                : token.ToString(Formatting.None);

            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            text = StripCurrencySymbol(text.Replace("%", string.Empty, StringComparison.Ordinal).Trim());
            if (!decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value))
            {
                return null;
            }

            return value;
        }

        // Longest first so composite prefixes such as NT$ and R$ win over a trailing $.
        private static readonly string[] CurrencySymbols = Currencies.CurrencySymbols.Values
            .Where(symbol => !string.IsNullOrEmpty(symbol))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(symbol => symbol.Length)
            .ThenBy(symbol => symbol, StringComparer.Ordinal)
            .ToArray();

        private static string StripCurrencySymbol(string text)
        {
            foreach (var symbol in CurrencySymbols)
            {
                if (text.StartsWith(symbol, StringComparison.Ordinal))
                {
                    return text[symbol.Length..].TrimStart();
                }

                if (text.Length > symbol.Length
                    && (text[0] == '-' || text[0] == '+')
                    && text[1..].StartsWith(symbol, StringComparison.Ordinal))
                {
                    return text[0] + text[(1 + symbol.Length)..].TrimStart();
                }
            }

            return text;
        }

        private static bool MeetsConstraints(string jsonBacktestResult, IReadOnlyList<Constraint> constraints)
        {
            if (constraints == null || constraints.Count == 0)
            {
                return true;
            }

            try
            {
                return constraints.All(constraint => constraint.IsMet(jsonBacktestResult));
            }
            catch (Exception exception)
            {
                Log.Debug($"WLRunRow.FromBacktestResult(): constraint check failed: {exception.Message}");
                return false;
            }
        }

        /// <summary>
        /// Recomputes the hash Messaging.Messaging adds to the final packet from the orders saved in
        /// the child result. Decimal scale is preserved by reading numbers as decimals; result-file
        /// camelCase keys are restored to the names default serialization uses in GetHash.
        /// </summary>
        private static string TryComputeOrderHash(string jsonBacktestResult)
        {
            try
            {
                JObject parsed;
                using (var reader = new JsonTextReader(new StringReader(jsonBacktestResult))
                {
                    FloatParseHandling = FloatParseHandling.Decimal
                })
                {
                    parsed = JObject.Load(reader);
                }

                if (!parsed.TryGetValue("orders", StringComparison.OrdinalIgnoreCase, out var ordersToken)
                        || ordersToken is not JObject orders)
                {
                    return null;
                }

                // GetHash MD5s the empty join, which is the native hash for a no-order backtest.
                var joinedOrders = string.Join(",", orders.Properties()
                    .OrderBy(property => int.Parse(property.Name, CultureInfo.InvariantCulture))
                    .Select(property => SerializeOrderForHash(property.Value as JObject)));
                return joinedOrders.ToMD5();
            }
            catch (Exception exception)
            {
                Log.Debug($"WLRunRow.TryComputeOrderHash(): {exception.Message}");
                return null;
            }
        }

        private static string SerializeOrderForHash(JObject source)
        {
            JObject order;
            using (var reader = new JsonTextReader(new StringReader(source.ToString(Formatting.None)))
            {
                FloatParseHandling = FloatParseHandling.Decimal
            })
            {
                order = JObject.Load(reader);
            }

            var price = order["price"]?.Value<decimal?>();
            var quantity = order["quantity"]?.Value<decimal?>();
            foreach (var field in new[] { "price", "limitPrice", "stopPrice", "trailingAmount", "triggerPrice" })
            {
                if (order[field] is JValue value && value.Value is decimal amount)
                {
                    // Order.Price has a Normalize()-ing setter; auto-properties do not.
                    order[field] = field == "price" ? amount.SmartRounding().Normalize() : amount.SmartRounding();
                }
            }

            if (price.HasValue && quantity.HasValue)
            {
                // Result-file decimals retain a scale the native order does not; normalize the
                // stored quantity before multiplying, as verified against real child hashes.
                order["value"] = price.Value.SmartRounding().Normalize() * quantity.Value.Normalize();
            }

            if (order["properties"] is JObject properties && properties.HasValues)
            {
                var renamed = new JObject();
                foreach (var property in properties.Properties())
                {
                    // The result file uses camelCase; GetHash uses default serialization and the
                    // C# property names for OrderProperties members and the WL adapter's subclass.
                    renamed[NativePropertyName(property.Name)] = property.Value;
                }

                order["properties"] = renamed;
            }

            return order.ToString(Formatting.None);
        }

        private static string NativePropertyName(string resultFileName)
        {
            // Verified against real child results: default serialization in the engine writes the
            // inherited OrderProperties keys in camelCase; only the WL adapter's derived property
            // is serialized under its C# name. Do not rename inherited keys such as timeInForce.
            return resultFileName == "submittedLocalTime" ? "SubmittedLocalTime" : resultFileName;
        }

        private static string TryReadStatistic(JObject parsed, string statisticName)
        {
            if (parsed.TryGetValue("Statistics", StringComparison.OrdinalIgnoreCase, out var statisticsToken)
                && statisticsToken is JObject statistics
                && statistics.TryGetValue(statisticName, StringComparison.OrdinalIgnoreCase, out var valueToken))
            {
                return valueToken.Type == JTokenType.Null ? null : valueToken.ToString();
            }

            return null;
        }

        private static string TryReadPath(JObject parsed, string path)
        {
            var token = ResolveToken(parsed, path);
            if (token == null || token.Type == JTokenType.Null)
            {
                return null;
            }

            return token.Type == JTokenType.String ? token.Value<string>() : token.ToString(Formatting.None);
        }

        private static JToken ResolveToken(JObject root, string path)
        {
            if (root == null || string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            JToken current = root;
            foreach (var segment in segments)
            {
                if (current is not JObject currentObject)
                {
                    return null;
                }

                if (!currentObject.TryGetValue(segment, StringComparison.OrdinalIgnoreCase, out current))
                {
                    return null;
                }
            }

            return current;
        }
    }

    /// <summary>
    /// Describes the disagreement between native selection (Strategy.Solution / the walk-forward
    /// window's selected parameter set) and a table row the writer marked failed. The table keeps its
    /// own verdict; this is only an explicit, visible warning for consumers of the published outputs.
    /// </summary>
    internal sealed class WLNativeSelectionWarning
    {
        /// <summary>The failed row native selection picked.</summary>
        internal string RunId { get; init; }

        /// <summary>One-line warning naming State.Status and the process exit code.</summary>
        internal string Message { get; init; }

        /// <summary>
        /// Returns a warning when the natively selected result is one of the table's failed rows,
        /// otherwise null. A known selected backtest id is authoritative (no row, no warning);
        /// parameter values are only a fallback when no id was supplied, so a successful winner
        /// sharing values with a failed sibling is not reported. No ranking decision is changed.
        /// </summary>
        internal static WLNativeSelectionWarning Create(
            IReadOnlyDictionary<string, string> nativeSelectedParameters,
            IEnumerable<WLRunRow> rows,
            string nativeSelectedRunId = null)
        {
            if (rows == null
                || (nativeSelectedParameters == null || nativeSelectedParameters.Count == 0)
                    && string.IsNullOrEmpty(nativeSelectedRunId))
            {
                return null;
            }

            if (!string.IsNullOrEmpty(nativeSelectedRunId))
            {
                // A known id is authoritative: do not blame a failed sibling with the same parameter
                // values, and do not guess when the winner's row was not captured.
                var identified = rows.FirstOrDefault(row =>
                    string.Equals(row.RunId, nativeSelectedRunId, StringComparison.Ordinal));
                return identified != null && identified.IsFailed ? Describe(identified) : null;
            }

            if (nativeSelectedParameters == null || nativeSelectedParameters.Count == 0)
            {
                return null;
            }

            var failed = rows.FirstOrDefault(row => row.IsFailed && ParametersMatch(row.Parameters, nativeSelectedParameters));
            return failed == null ? null : Describe(failed);
        }

        private static WLNativeSelectionWarning Describe(WLRunRow failed)
        {
            var status = string.IsNullOrEmpty(failed.StateStatus) ? "unknown" : failed.StateStatus;
            var exit = failed.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
            return new WLNativeSelectionWarning
            {
                RunId = failed.RunId,
                Message = $"native optimizer selected a failed child (State.Status={status}, exit={exit})"
            };
        }

        private static bool ParametersMatch(
            IReadOnlyDictionary<string, string> rowParameters,
            IReadOnlyDictionary<string, string> selectedParameters)
        {
            if (rowParameters == null || rowParameters.Count != selectedParameters.Count)
            {
                return false;
            }

            foreach (var pair in selectedParameters)
            {
                if (!rowParameters.TryGetValue(pair.Key, out var value)
                        || !string.Equals(value, pair.Value, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Writes immutable CSV and JSON tables for WL optimization runs.
    /// </summary>
    public static class WLOptimizationTable
    {
        public const string CsvFileName = "wl-optimization-table.csv";
        public const string JsonFileName = "wl-optimization-table.json";

        /// <summary>
        /// Writes a ranked table. <paramref name="nativeSelectedParameters"/> is the set native
        /// selection kept; when it is a failed row the outputs carry an explicit warning.
        /// </summary>
        public static void Write(string directory, WLTableOptions options, IEnumerable<WLRunRow> rows)
        {
            Write(directory, options, rows, null, null);
        }

        public static void Write(
            string directory,
            WLTableOptions options,
            IEnumerable<WLRunRow> rows,
            IReadOnlyDictionary<string, string> nativeSelectedParameters)
        {
            Write(directory, options, rows, nativeSelectedParameters, null);
        }

        public static void Write(
            string directory,
            WLTableOptions options,
            IEnumerable<WLRunRow> rows,
            IReadOnlyDictionary<string, string> nativeSelectedParameters,
            string nativeSelectedRunId)
        {
            ArgumentNullException.ThrowIfNull(rows);
            WriteRows(directory, options, RankRows(options, rows), nativeSelectedParameters, nativeSelectedRunId);
        }

        /// <summary>
        /// Writes rows with their existing ranks. Walk-forward holdout rows are labelled samples and
        /// must not compete with the in-sample candidates that selected the parameters.
        /// </summary>
        internal static void WritePreRanked(
            string directory,
            WLTableOptions options,
            IEnumerable<WLRunRow> rows)
        {
            WritePreRanked(directory, options, rows, null, null);
        }

        internal static void WritePreRanked(
            string directory,
            WLTableOptions options,
            IEnumerable<WLRunRow> rows,
            IReadOnlyDictionary<string, string> nativeSelectedParameters)
        {
            WritePreRanked(directory, options, rows, nativeSelectedParameters, null);
        }

        internal static void WritePreRanked(
            string directory,
            WLTableOptions options,
            IEnumerable<WLRunRow> rows,
            IReadOnlyDictionary<string, string> nativeSelectedParameters,
            string nativeSelectedRunId)
        {
            ArgumentNullException.ThrowIfNull(rows);
            WriteRows(directory, options, rows.ToList(), nativeSelectedParameters, nativeSelectedRunId);
        }

        private static void WriteRows(
            string directory,
            WLTableOptions options,
            IReadOnlyList<WLRunRow> rows,
            IReadOnlyDictionary<string, string> nativeSelectedParameters,
            string nativeSelectedRunId)
        {
            ArgumentException.ThrowIfNullOrEmpty(directory);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(rows);

            var warning = WLNativeSelectionWarning.Create(nativeSelectedParameters, rows, nativeSelectedRunId);
            Directory.CreateDirectory(directory);
            WriteJson(Path.Combine(directory, JsonFileName), options, rows, warning);
            WriteCsv(Path.Combine(directory, CsvFileName), options, rows, warning);
            if (warning != null)
            {
                Log.Error($"WARNING: {warning.Message} (run '{warning.RunId}')", overrideMessageFloodProtection: true);
            }
        }

        internal static IReadOnlyList<WLRunRow> RankRows(WLTableOptions options, IEnumerable<WLRunRow> rows)
        {
            var materialized = rows.ToList();
            var parameterOrder = options.ParameterTieOrder?.ToList()
                ?? materialized
                    .SelectMany(row => row.Parameters.Keys)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToList();

            var ordered = materialized
                .OrderBy(row => row, Comparer<WLRunRow>.Create((left, right) => CompareRows(options, parameterOrder, left, right)))
                .ToList();

            // With no constraint-satisfying completion the strategy accepted no solution, so
            // publishing a rank 1 would claim a winner that MoveAhead never selected.
            var hasAcceptedRow = materialized.Any(row => row.IsFeasible && !row.IsFailed);
            for (var index = 0; index < ordered.Count; index++)
            {
                ordered[index].Rank = hasAcceptedRow ? index + 1 : 0;
            }

            return ordered;
        }

        private static int CompareRows(
            WLTableOptions options,
            IReadOnlyList<string> parameterOrder,
            WLRunRow left,
            WLRunRow right)
        {
            // A failed child always sorts behind every other row, even when both rows are
            // constraint-infeasible, so it can never displace an accepted row from rank 1.
            var failedCompare = left.IsFailed.CompareTo(right.IsFailed);
            if (failedCompare != 0)
            {
                return failedCompare;
            }

            var feasibleCompare = right.IsFeasible.CompareTo(left.IsFeasible);
            if (feasibleCompare != 0)
            {
                return feasibleCompare;
            }

            var objectiveCompare = CompareObjective(options,
                left.RankValue ?? left.ObjectiveValue,
                right.RankValue ?? right.ObjectiveValue);
            if (objectiveCompare != 0)
            {
                return objectiveCompare;
            }

            if (options.TieByCompletionOrder)
            {
                return 0;
            }

            foreach (var name in parameterOrder)
            {
                left.Parameters.TryGetValue(name, out var leftValue);
                right.Parameters.TryGetValue(name, out var rightValue);
                var parameterCompare = string.CompareOrdinal(leftValue, rightValue);
                if (parameterCompare != 0)
                {
                    return parameterCompare;
                }
            }

            return string.CompareOrdinal(left.RunId, right.RunId);
        }

        private static int CompareObjective(WLTableOptions options, decimal? left, decimal? right)
        {
            if (!left.HasValue && !right.HasValue)
            {
                return 0;
            }

            if (!left.HasValue)
            {
                return 1;
            }

            if (!right.HasValue)
            {
                return -1;
            }

            var delta = left.Value.CompareTo(right.Value);
            if (delta == 0)
            {
                return 0;
            }

            return options.MaximizeObjective ? -delta : delta;
        }

        private static void WriteJson(
            string path,
            WLTableOptions options,
            IReadOnlyList<WLRunRow> rows,
            WLNativeSelectionWarning warning)
        {
            var payload = new
            {
                objective = options.ObjectiveColumn,
                maximize = options.MaximizeObjective,
                metricColumns = options.MetricColumns,
                numericUnitConvention = "Invariant decimal; percent signs removed without scaling; currency remains in the source statistic's native unit; non-numeric values preserved.",
                nativeSelectionWarning = warning?.Message,
                rows = rows.Select(row => new
                {
                    rank = row.Rank,
                    runId = row.RunId,
                    processStatus = row.ProcessStatus,
                    feasible = row.IsFeasible,
                    failed = row.IsFailed,
                    orderListHash = row.OrderListHash,
                    parameters = row.Parameters,
                    metrics = row.Metrics,
                    objective = row.ObjectiveValue
                })
            };

            File.WriteAllText(path, JsonConvert.SerializeObject(payload, Formatting.Indented));
        }

        private static void WriteCsv(
            string path,
            WLTableOptions options,
            IReadOnlyList<WLRunRow> rows,
            WLNativeSelectionWarning warning)
        {
            var parameterNames = rows
                .SelectMany(row => row.Parameters.Keys)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();

            var metricColumns = options.MetricColumns?.ToList() ?? new List<string>();
            var builder = new StringBuilder();
            builder.Append("rank,run_id,process_status,order_list_hash");
            foreach (var name in parameterNames)
            {
                builder.Append($",param_{name}");
            }

            builder.Append(",objective");
            foreach (var metric in metricColumns)
            {
                builder.Append($",metric_{SanitizeHeader(metric)}");
            }

            builder.Append(",feasible,failed,native_selection_warning");
            builder.AppendLine();

            foreach (var row in rows)
            {
                builder.Append($"{row.Rank},{Escape(row.RunId)},{Escape(row.ProcessStatus)},{Escape(row.OrderListHash)}");
                foreach (var name in parameterNames)
                {
                    row.Parameters.TryGetValue(name, out var value);
                    builder.Append($",{Escape(value)}");
                }

                builder.Append($",{FormatDecimal(row.ObjectiveValue)}");
                foreach (var metric in metricColumns)
                {
                    row.Metrics.TryGetValue(metric, out var value);
                    builder.Append($",{Escape(value)}");
                }

                builder.Append($",{(row.IsFeasible ? "true" : "false")},{(row.IsFailed ? "true" : "false")}");
                builder.Append($",{Escape(warning != null && row.RunId == warning.RunId ? warning.Message : null)}");
                builder.AppendLine();
            }

            File.WriteAllText(path, builder.ToString(), Encoding.UTF8);
        }

        private static string SanitizeHeader(string metric) => metric.Replace(".", "_", StringComparison.Ordinal);

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            if (value.Contains(',', StringComparison.Ordinal) || value.Contains('"', StringComparison.Ordinal))
            {
                return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
            }

            return value;
        }

        private static string FormatDecimal(decimal? value) =>
            value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
    }
}