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
using System.Linq;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.Slippage;
using QuantConnect.Securities;

namespace QuantConnect.Algorithm.WLStyle
{
    /// <summary>
    /// Optional Studio run-setting overrides. All values come from Lean's
    /// <see cref="QCAlgorithm.GetParameter(string, string)"/>; an absent key is never
    /// replaced by a default. A present but malformed value fails immediately.
    /// </summary>
    /// <remarks>
    /// Engine-level settings (dates, cash, margin, fee and slippage models) are applied
    /// from the single <c>PostInitialize</c> call site, while the engine is still unlocked.
    /// Strategy-level values (symbols and the Phase 4 size rule) are exposed to derived
    /// strategies through the protected properties below. A strategy that adds its
    /// subscriptions in <c>Initialize()</c> can call <see cref="ApplyWLStudioOverrides()"/>
    /// first so its subscriptions see the overridden dates and cash.
    /// </remarks>
    public abstract partial class WLStrategyBase
    {
        /// <summary>Comma-separated equity tickers.</summary>
        public const string StudioSymbolsKey = "wl-symbols";

        /// <summary>ISO <c>yyyy-MM-dd</c> backtest start date.</summary>
        public const string StudioStartDateKey = "wl-start";

        /// <summary>ISO <c>yyyy-MM-dd</c> backtest end date.</summary>
        public const string StudioEndDateKey = "wl-end";

        /// <summary>Positive starting cash in the account currency.</summary>
        public const string StudioCashKey = "wl-cash";

        /// <summary>Equity leverage factor, at least 1.</summary>
        public const string StudioMarginFactorKey = "wl-margin-factor";

        /// <summary>Phase 4 size mode: Quantity, FixedValue, PercentEquity or MaxRiskPercent.</summary>
        public const string StudioSizerKey = "wl-sizer";

        /// <summary>Non-negative amount paired with <see cref="StudioSizerKey"/>.</summary>
        public const string StudioSizerAmountKey = "wl-sizer-amount";

        /// <summary>Flat fee per order in the account currency.</summary>
        public const string StudioCommissionKey = "wl-commission";

        /// <summary>Constant slippage as a fraction, 0 through 1 (0.001 is 0.1%).</summary>
        public const string StudioSlippageKey = "wl-slippage";

        private StudioOverrideValues _studioOverrides;

        /// <summary>Override tickers in form order. Empty when the key is absent.</summary>
        protected IReadOnlyList<string> WLStudioSymbols => StudioOverrides.Symbols;

        /// <summary>Override start date, or null when the key is absent.</summary>
        protected DateTime? WLStudioStartDate => StudioOverrides.StartDate;

        /// <summary>Override end date, or null when the key is absent.</summary>
        protected DateTime? WLStudioEndDate => StudioOverrides.EndDate;

        /// <summary>Override starting cash, or null when the key is absent.</summary>
        protected decimal? WLStudioCash => StudioOverrides.Cash;

        /// <summary>Override equity leverage factor, or null when the key is absent.</summary>
        protected decimal? WLStudioMarginFactor => StudioOverrides.MarginFactor;

        /// <summary>Override Phase 4 size rule, or null when no sizer key is present.</summary>
        protected WLSizeRule WLStudioSizeRule => StudioOverrides.SizeRule;

        /// <summary>Override flat per-order fee, or null when the key is absent.</summary>
        protected decimal? WLStudioCommission => StudioOverrides.Commission;

        /// <summary>Override slippage fraction, or null when the key is absent.</summary>
        protected decimal? WLStudioSlippage => StudioOverrides.Slippage;

        /// <summary>
        /// Applies the overrides now. The engine calls this once from <c>PostInitialize</c>;
        /// a strategy may also call it at the top of its own <c>Initialize()</c> so that
        /// subscriptions are created with the overridden dates and cash.
        /// </summary>
        protected void ApplyWLStudioOverrides()
        {
            ApplyStudioOverrides();
        }

        // Single lifecycle call site: implemented here, invoked from WLStrategyBase.cs.
        partial void ApplyStudioOverrides()
        {
            var values = StudioOverrides;
            if (values.StartDate.HasValue)
            {
                SetStartDate(values.StartDate.Value);
            }
            if (values.EndDate.HasValue)
            {
                SetEndDate(values.EndDate.Value);
            }
            if (values.Cash.HasValue)
            {
                SetCash(values.Cash.Value);
            }
            if (values.MarginFactor.HasValue)
            {
                ApplyMarginFactor(values.MarginFactor.Value);
            }
            if (values.Commission.HasValue || values.Slippage.HasValue)
            {
                ApplyExecutionModels(values.Commission, values.Slippage);
            }
        }

        private StudioOverrideValues StudioOverrides => _studioOverrides ??= ParseStudioOverrides();

        private StudioOverrideValues ParseStudioOverrides()
        {
            var symbols = ParseSymbols(GetParameter(StudioSymbolsKey));
            var startDate = ParseDate(StudioStartDateKey);
            var endDate = ParseDate(StudioEndDateKey);
            if (startDate.HasValue && endDate.HasValue && startDate.Value >= endDate.Value)
            {
                throw new ArgumentException(
                    $"'{StudioStartDateKey}' ({startDate.Value:yyyy-MM-dd}) must be earlier than "
                    + $"'{StudioEndDateKey}' ({endDate.Value:yyyy-MM-dd}).");
            }

            var cash = ParseDecimal(StudioCashKey, decimal.Zero, inclusiveMinimum: false);
            var marginFactor = ParseDecimal(StudioMarginFactorKey, 1m);

            var sizerText = GetParameter(StudioSizerKey);
            var sizerAmountText = GetParameter(StudioSizerAmountKey);
            WLSizeRule sizeRule = null;
            if (sizerText != null || sizerAmountText != null)
            {
                if (sizerText == null)
                {
                    throw new ArgumentException(
                        $"'{StudioSizerAmountKey}' requires '{StudioSizerKey}' to be set.");
                }
                if (sizerAmountText == null)
                {
                    throw new ArgumentException(
                        $"'{StudioSizerKey}' requires '{StudioSizerAmountKey}' to be set.");
                }

                if (!Enum.TryParse(sizerText.Trim(), ignoreCase: true, out WLSizeMode mode)
                    || !Enum.IsDefined(mode))
                {
                    throw new ArgumentException(
                        $"Parameter '{StudioSizerKey}' value '{sizerText}' is not a supported size mode "
                        + "(Quantity, FixedValue, PercentEquity, MaxRiskPercent).");
                }

                var amount = ParseDecimal(StudioSizerAmountKey, decimal.Zero);
                sizeRule = new WLSizeRule(mode, amount.Value);
            }

            var commission = ParseDecimal(StudioCommissionKey, decimal.Zero);
            var slippage = ParseDecimal(StudioSlippageKey, decimal.Zero, maximum: 1m);
            return new StudioOverrideValues(
                symbols, startDate, endDate, cash, marginFactor, sizeRule, commission, slippage);
        }

        private static IReadOnlyList<string> ParseSymbols(string text)
        {
            if (text == null)
            {
                return Array.Empty<string>();
            }

            var parts = text.Split(',');
            var symbols = new List<string>(parts.Length);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in parts)
            {
                var ticker = part.Trim();
                if (ticker.Length == 0)
                {
                    throw new ArgumentException($"Parameter '{StudioSymbolsKey}' contains an empty ticker.");
                }
                if (ticker.Length > 20 || ticker.Any(character =>
                        !(char.IsAsciiLetterOrDigit(character) || character == '.' || character == '-')))
                {
                    throw new ArgumentException(
                        $"Parameter '{StudioSymbolsKey}' ticker '{ticker}' is not a supported equity ticker.");
                }
                if (!seen.Add(ticker))
                {
                    throw new ArgumentException($"Parameter '{StudioSymbolsKey}' lists '{ticker}' more than once.");
                }

                symbols.Add(ticker);
            }

            return symbols;
        }

        private DateTime? ParseDate(string key)
        {
            var text = GetParameter(key);
            if (text == null)
            {
                return null;
            }
            if (!DateTime.TryParseExact(
                    text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                throw new ArgumentException(
                    $"Parameter '{key}' value '{text}' is not an ISO date in yyyy-MM-dd format.");
            }

            return date.Date;
        }

        private decimal? ParseDecimal(string key, decimal minimum, bool inclusiveMinimum = true, decimal? maximum = null)
        {
            var text = GetParameter(key);
            if (text == null)
            {
                return null;
            }
            if (!decimal.TryParse(
                    text.Trim(),
                    NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture,
                    out var value))
            {
                throw new ArgumentException(
                    $"Parameter '{key}' value '{text}' is not a valid decimal number.");
            }
            if (value < minimum || (!inclusiveMinimum && value == minimum)
                || (maximum.HasValue && value > maximum.Value))
            {
                var lower = inclusiveMinimum ? $"at least {minimum}" : $"greater than {minimum}";
                var upper = maximum.HasValue ? $" and at most {maximum.Value}" : string.Empty;
                throw new ArgumentOutOfRangeException(
                    key, value, $"Parameter '{key}' must be {lower}{upper}.");
            }

            return value;
        }

        private void ApplyMarginFactor(decimal factor)
        {
            if (factor > 1m && BrokerageModel.AccountType != AccountType.Margin)
            {
                throw new InvalidOperationException(
                    $"'{StudioMarginFactorKey}' above 1 requires a margin account.");
            }

            foreach (var security in Securities.Values)
            {
                if (security.Type == SecurityType.Equity)
                {
                    security.SetLeverage(factor);
                }
            }
        }

        private void ApplyExecutionModels(decimal? commission, decimal? slippage)
        {
            foreach (var security in Securities.Values)
            {
                if (commission.HasValue)
                {
                    security.FeeModel = new ConstantFeeModel(commission.Value);
                }
                if (slippage.HasValue)
                {
                    security.SlippageModel = new ConstantSlippageModel(slippage.Value);
                }
            }
        }

        private sealed record StudioOverrideValues(
            IReadOnlyList<string> Symbols,
            DateTime? StartDate,
            DateTime? EndDate,
            decimal? Cash,
            decimal? MarginFactor,
            WLSizeRule SizeRule,
            decimal? Commission,
            decimal? Slippage);
    }
}
