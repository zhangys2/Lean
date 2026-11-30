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
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using QuantConnect.Configuration;
using QuantConnect.Data.UniverseSelection;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.Slippage;
using QuantConnect.Securities;

namespace QuantConnect.Algorithm.WLStyle
{
    /// <summary>Which Studio keys a derived strategy actually consumes.</summary>
    public sealed record WLStudioCapabilities(bool HonorsSymbols, bool HonorsSizer)
    {
        /// <summary>No strategy-level keys are consumed.</summary>
        public static readonly WLStudioCapabilities None = new(false, false);

        /// <summary>The strategy resolves both symbols and the size rule through base helpers.</summary>
        public static readonly WLStudioCapabilities SymbolsAndSizer = new(true, true);
    }

    /// <summary>
    /// Optional Studio run-setting overrides. Every value is read through Lean's
    /// parameter dictionary; an absent key is never replaced by a default, and a
    /// supplied key with a null, empty or malformed value fails immediately.
    /// </summary>
    /// <remarks>
    /// Dates and cash are resolved by helpers a strategy may call before subscribing,
    /// and applied authoritatively once in <c>PostInitialize</c> after the engine has
    /// applied its job dates and out-of-sample cap. Security models are also applied
    /// once at that point, and to later universe additions. Symbols and the size rule
    /// are opt-in: they only take effect when a strategy declares the capability and
    /// resolves them through <see cref="WLSymbolsOrDefault"/> /
    /// <see cref="WLSizeRuleOrDefault"/>. Supplied keys that the running strategy does
    /// not honour are rejected during initialization.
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

        private static readonly Regex TickerPattern = new(
            @"^[A-Z0-9][A-Z0-9.\-]{0,15}$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Dictionary<string, WLSizeMode> SizerNames = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Quantity"] = WLSizeMode.Quantity,
            ["FixedValue"] = WLSizeMode.FixedValue,
            ["PercentEquity"] = WLSizeMode.PercentEquity,
            ["MaxRiskPercent"] = WLSizeMode.MaxRiskPercent
        };

        private readonly HashSet<Security> _configuredSecurities = new();
        // Symbols whose adapter fill wrappers must be reinstalled after a re-initialized
        // security is added again. The wrappers themselves are cleared on removal.
        private readonly HashSet<Symbol> _rewrapAdapterFill = new();
        private readonly HashSet<Symbol> _rewrapTransactionFill = new();
        private StudioOverrideValues _studioOverrides;
        private bool _symbolsResolved;
        private bool _sizerResolved;
        private bool _modelsApplied;

        // Immutable engine bounds. Captured once before any override writes a date, so a
        // walk-forward child cannot make its own window the allowed job window.
        private DateTime? _engineJobStart;
        private DateTime? _engineJobEnd;
        private DateTime? _engineOosCutoff;
        private DateTime? _walkForwardStart;
        private DateTime? _walkForwardEnd;

        // No constructor-time work: StudioCapabilities is virtual, so reading it from a
        // base constructor would see derived fields before their initializers run. The
        // unsupported-key check runs in ApplyStudioOverrides instead, after construction.

        /// <summary>Declares the strategy-level keys this strategy consumes. Default: none.</summary>
        protected virtual WLStudioCapabilities StudioCapabilities => WLStudioCapabilities.None;

        /// <summary>Declared margin factor of a Phase 4 admission overlay, if the strategy uses one.</summary>
        protected virtual decimal? WLStudioAdmissionMarginFactor => null;

        /// <summary>Resolved override tickers; empty when no key was supplied.</summary>
        protected IReadOnlyList<string> WLStudioSymbols => StudioOverrides.Symbols;

        /// <summary>Resolved override start date, or null when absent.</summary>
        protected DateTime? WLStudioStartDate => StudioOverrides.StartDate;

        /// <summary>Resolved override end date, or null when absent.</summary>
        protected DateTime? WLStudioEndDate => StudioOverrides.EndDate;

        /// <summary>Resolved override cash, or null when absent.</summary>
        protected decimal? WLStudioCash => StudioOverrides.Cash;

        /// <summary>Resolved override leverage, or null when absent.</summary>
        protected decimal? WLStudioMarginFactor => StudioOverrides.MarginFactor;

        /// <summary>Resolved Phase 4 size rule, or null when absent.</summary>
        protected WLSizeRule WLStudioSizeRule => StudioOverrides.SizeRule;

        /// <summary>Resolved flat per-order fee, or null when absent.</summary>
        protected decimal? WLStudioCommission => StudioOverrides.Commission;

        /// <summary>Resolved slippage fraction, or null when absent.</summary>
        protected decimal? WLStudioSlippage => StudioOverrides.Slippage;

        /// <summary>
        /// Resolves the effective start date for use before subscribing. Does not mutate
        /// engine state; <c>PostInitialize</c> applies the final value once.
        /// </summary>
        protected DateTime WLStartDateOrDefault(DateTime fallback)
        {
            return StudioOverrides.StartDate ?? fallback;
        }

        /// <summary>Resolves the effective end date for use before subscribing.</summary>
        protected DateTime WLEndDateOrDefault(DateTime fallback)
        {
            return StudioOverrides.EndDate ?? fallback;
        }

        /// <summary>Resolves the effective starting cash for use before subscribing.</summary>
        protected decimal WLCashOrDefault(decimal fallback)
        {
            return StudioOverrides.Cash ?? fallback;
        }

        /// <summary>
        /// Resolves the effective symbol list. Call before subscribing; the capability
        /// must declare <see cref="WLStudioCapabilities.HonorsSymbols"/> when the key is supplied.
        /// </summary>
        protected IReadOnlyList<string> WLSymbolsOrDefault(params string[] defaults)
        {
            _symbolsResolved = true;
            var symbols = StudioOverrides.Symbols;
            return symbols.Count > 0 ? symbols : defaults ?? Array.Empty<string>();
        }

        /// <summary>
        /// Resolves the effective size rule. Call before sizing; the capability must
        /// declare <see cref="WLStudioCapabilities.HonorsSizer"/> when a sizer key is supplied.
        /// </summary>
        protected WLSizeRule WLSizeRuleOrDefault(WLSizeRule defaultRule)
        {
            _sizerResolved = true;
            return StudioOverrides.SizeRule ?? defaultRule;
        }

        /// <summary>Fails when a supplied strategy-level key is not consumed by this strategy.</summary>
        protected void ValidateWLStudioCapabilities()
        {
            var values = StudioOverrides;
            var capability = StudioCapabilities;
            if (IsSupplied(StudioSymbolsKey)
                && (!capability.HonorsSymbols || !_symbolsResolved))
            {
                throw new InvalidOperationException(
                    $"Strategy {GetType().FullName} does not honour parameter '{StudioSymbolsKey}'. "
                    + "Declare WLStudioCapabilities.HonorsSymbols and resolve WLSymbolsOrDefault() before subscribing, "
                    + "or remove the parameter.");
            }
            if ((IsSupplied(StudioSizerKey) || IsSupplied(StudioSizerAmountKey))
                && (!capability.HonorsSizer || !_sizerResolved))
            {
                throw new InvalidOperationException(
                    $"Strategy {GetType().FullName} does not honour parameter "
                    + $"{(IsSupplied(StudioSizerKey) ? StudioSizerKey : StudioSizerAmountKey)}. "
                    + "Declare WLStudioCapabilities.HonorsSizer and resolve WLSizeRuleOrDefault() before sizing, "
                    + "or remove the parameter.");
            }
        }

        // Single lifecycle call site: implemented here, invoked from WLStrategyBase.cs.
        protected partial void ApplyStudioOverrides()
        {
            // Safe now: the derived constructor and field initializers have run, so the
            // virtual capability declaration cannot read an uninitialized derived field.
            RejectUnsupportedKeysFromConfig();
            var values = StudioOverrides;
            CaptureEngineWindow();
            ValidateWLStudioCapabilities();
            ValidateWalkForwardWindow();
            // The engine installs job dates after Initialize; reinstall the child window here,
            // while dates are still mutable and before QCAlgorithm.PostInitialize computes warmup.
            ApplyWalkForwardWindow();
            ValidateEffectiveWindow(values);

            if (values.StartDate.HasValue && StartDate.Date != values.StartDate.Value)
            {
                SetStartDate(values.StartDate.Value);
            }
            if (values.EndDate.HasValue && EndDate.Date != values.EndDate.Value)
            {
                SetEndDate(values.EndDate.Value);
            }
            var accountCash = Portfolio.CashBook[AccountCurrency].Amount;
            if (values.Cash.HasValue && accountCash != values.Cash.Value)
            {
                SetCash(values.Cash.Value);
            }
            if (values.MarginFactor.HasValue)
            {
                AlignP4Admission(values.MarginFactor.Value);
            }
            if (values.MarginFactor.HasValue
                || values.Commission.HasValue
                || values.Slippage.HasValue)
            {
                ApplySecuritySettings(Securities.Values, initial: true);
            }
        }

        /// <summary>Applies margin and execution models to securities added after initialization.</summary>
        public override void OnSecuritiesChanged(SecurityChanges changes)
        {
            base.OnSecuritiesChanged(changes);
            if (changes == null)
            {
                return;
            }

            // A universe removal or RemoveSecurity resets and later re-initializes the same
            // instance with the brokerage's fee, slippage, leverage and fill model. Forget it
            // so the next add reapplies the overrides and re-installs the adapter wrappers.
            foreach (var removed in changes.RemovedSecurities)
            {
                _configuredSecurities.Remove(removed);
                var symbol = removed.Symbol;
                _fillModels.Remove(symbol);
                _wlFillWrapped.Remove(symbol);
                if (removed.FillModel is WLTransactionFillModel)
                {
                    _rewrapAdapterFill.Add(symbol);
                    _rewrapTransactionFill.Add(symbol);
                }
                else if (removed.FillModel is WLStyleFillModel)
                {
                    _rewrapAdapterFill.Add(symbol);
                }
            }

            if (!_modelsApplied)
            {
                return;
            }

            var values = StudioOverrides;
            if (values.MarginFactor.HasValue || values.Commission.HasValue || values.Slippage.HasValue)
            {
                // Duplicate notifications of still-initialized securities stay idempotent.
                ApplySecuritySettings(changes.AddedSecurities, initial: false);
            }
            foreach (var added in changes.AddedSecurities)
            {
                if (_rewrapAdapterFill.Remove(added.Symbol))
                {
                    GetFillModel(added.Symbol);
                }
                if (_rewrapTransactionFill.Remove(added.Symbol))
                {
                    EnsureWlFillModel(added.Symbol);
                }
            }
        }

        /// <summary>
        /// Reads the out-of-sample cutoff the engine applies to its end date. Parsing here as
        /// well as in the walk-forward helper keeps the cap authoritative even when dates
        /// have already been rewritten by a child window.
        /// </summary>
        private static DateTime? ConfiguredOutOfSampleCutoff()
        {
            var text = Config.Get("out-of-sample-max-end-date");
            if (DateTime.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var cutoff)
                || DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out cutoff))
            {
                return cutoff.Date;
            }
            return null;
        }

        /// <summary>
        /// Snapshots the engine job window and the out-of-sample cap before any override
        /// applies a date. The snapshot is taken once; later validations never re-read the
        /// mutable StartDate/EndDate as bounds.
        /// </summary>
        private void CaptureEngineWindow()
        {
            if (_engineJobStart.HasValue)
            {
                return;
            }
            _engineJobStart = StartDate.Date;
            _engineJobEnd = EndDate.Date;
            _engineOosCutoff = ConfiguredOutOfSampleCutoff();
        }

        private DateTime ImmutableJobStart => _engineJobStart ?? StartDate.Date;

        private DateTime ImmutableAllowedEnd
        {
            get
            {
                var end = _engineJobEnd ?? EndDate.Date;
                return _engineOosCutoff.HasValue && _engineOosCutoff.Value < end
                    ? _engineOosCutoff.Value
                    : end;
            }
        }

        /// <summary>Every window, walk-forward included, stays inside the captured bounds.</summary>
        private void ValidateWalkForwardWindow()
        {
            if (!_walkForwardStart.HasValue || !_walkForwardEnd.HasValue)
            {
                return;
            }
            if (_walkForwardStart.Value < ImmutableJobStart || _walkForwardEnd.Value > ImmutableAllowedEnd)
            {
                throw new ArgumentException(
                    $"Walk-forward window ({_walkForwardStart.Value:yyyy-MM-dd} to {_walkForwardEnd.Value:yyyy-MM-dd}) "
                    + $"is outside the engine's immutable bounds "
                    + $"({ImmutableJobStart:yyyy-MM-dd} to {ImmutableAllowedEnd:yyyy-MM-dd}).");
            }
        }

        /// <summary>
        /// Intersection of the immutable engine job window and the walk-forward child window.
        /// The child is authoritative, but it can only shorten the job window. Studio date
        /// overrides are validated against this intersection, never against the job alone.
        /// </summary>
        private DateTime EffectiveWindowStart =>
            _walkForwardStart.HasValue && _walkForwardStart.Value > ImmutableJobStart
                ? _walkForwardStart.Value
                : ImmutableJobStart;

        private DateTime EffectiveWindowEnd =>
            _walkForwardEnd.HasValue && _walkForwardEnd.Value < ImmutableAllowedEnd
                ? _walkForwardEnd.Value
                : ImmutableAllowedEnd;

        /// <summary>
        /// Reinstalls the final child window after the engine has applied the job dates and the
        /// out-of-sample cap, and before <c>QCAlgorithm.PostInitialize</c> starts warmup.
        /// </summary>
        private void ApplyWalkForwardWindow()
        {
            if (!_walkForwardStart.HasValue || !_walkForwardEnd.HasValue)
            {
                return;
            }

            var start = EffectiveWindowStart;
            var end = EffectiveWindowEnd;
            // Lean dates are inclusive on both ends: a one-day child is a valid window.
            if (start > end)
            {
                throw new ArgumentException(
                    $"Walk-forward window ({_walkForwardStart.Value:yyyy-MM-dd} to {_walkForwardEnd.Value:yyyy-MM-dd}) "
                    + $"has no overlap with the engine's job window "
                    + $"({ImmutableJobStart:yyyy-MM-dd} to {ImmutableAllowedEnd:yyyy-MM-dd}).");
            }
            if (StartDate.Date != start)
            {
                SetStartDate(start);
            }
            if (EndDate.Date != end)
            {
                SetEndDate(end);
            }
        }

        private void ValidateEffectiveWindow(StudioOverrideValues values)
        {
            // With no date override the final (job/child-adjusted) window stands unchanged.
            if (!values.StartDate.HasValue && !values.EndDate.HasValue)
            {
                return;
            }

            // Effective bounds are the intersection of job (and its out-of-sample cap) with
            // any walk-forward child window: a Studio override may only shorten that result.
            var jobStart = EffectiveWindowStart;
            var allowedEnd = EffectiveWindowEnd;
            if (values.StartDate.HasValue && values.StartDate.Value < jobStart)
            {
                throw new ArgumentException(
                    $"'{StudioStartDateKey}' value {values.StartDate.Value:yyyy-MM-dd} is before "
                    + $"the effective window's lower bound {jobStart:yyyy-MM-dd}.");
            }
            if (values.EndDate.HasValue && values.EndDate.Value > allowedEnd)
            {
                throw new ArgumentException(
                    $"'{StudioEndDateKey}' value {values.EndDate.Value:yyyy-MM-dd} cannot extend past "
                    + $"the engine's allowed end date {allowedEnd:yyyy-MM-dd}.");
            }
            if (values.StartDate.HasValue && values.StartDate.Value > allowedEnd)
            {
                throw new ArgumentException(
                    $"'{StudioStartDateKey}' value {values.StartDate.Value:yyyy-MM-dd} cannot be after "
                    + $"the engine's allowed end date {allowedEnd:yyyy-MM-dd}.");
            }

            var effectiveStart = values.StartDate ?? jobStart;
            var effectiveEnd = values.EndDate ?? allowedEnd;
            if (effectiveStart >= effectiveEnd)
            {
                var key = values.StartDate.HasValue && values.EndDate.HasValue
                    ? $"'{StudioStartDateKey}'/'{StudioEndDateKey}'"
                    : values.StartDate.HasValue ? $"'{StudioStartDateKey}'" : $"'{StudioEndDateKey}'";
                throw new ArgumentException(
                    $"Studio window {key} must end after it starts: "
                    + $"{effectiveStart:yyyy-MM-dd} >= {effectiveEnd:yyyy-MM-dd}.");
            }
        }

        private void AlignP4Admission(decimal factor)
        {
            if (factor > 1m && BrokerageModel.AccountType != AccountType.Margin)
            {
                throw new InvalidOperationException(
                    $"'{StudioMarginFactorKey}' above 1 requires a margin account.");
            }

            if (_wlTransactionsEnabled && _wlOptions != null)
            {
                var rules = _wlOptions.PortfolioRules with { MarginFactor = factor };
                rules.Validate();
                _wlOptions = _wlOptions with { PortfolioRules = rules };
                _wlAdmission = new WLPortfolioAdmission(rules);
            }

            var declared = WLStudioAdmissionMarginFactor;
            if (declared.HasValue && declared.Value != factor)
            {
                throw new InvalidOperationException(
                    $"'{StudioMarginFactorKey}' ({factor}) contradicts the strategy's Phase 4 "
                    + $"admission margin factor ({declared.Value}).");
            }

            // A separately owned WLPortfolioAdmission cannot be rewritten from here; reject
            // the disagreement instead of letting Lean buying power and P4 admission diverge.
            // GetFields on the runtime type misses private fields declared on a base class,
            // so walk the hierarchy. Include properties as well as fields.
            foreach (var type in EnumerateTypeHierarchy())
            {
                foreach (var field in type.GetFields(DeclaredInstanceMembers))
                {
                    if (field.FieldType == typeof(WLPortfolioAdmission))
                    {
                        RejectContradictoryAdmission(field.GetValue(this) as WLPortfolioAdmission, factor, field.Name);
                    }
                }
                foreach (var property in type.GetProperties(DeclaredInstanceMembers))
                {
                    if (property.PropertyType == typeof(WLPortfolioAdmission)
                        && property.GetIndexParameters().Length == 0)
                    {
                        RejectContradictoryAdmission(
                            property.GetValue(this) as WLPortfolioAdmission, factor, property.Name);
                    }
                }
            }
        }

        private const BindingFlags DeclaredInstanceMembers =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private IEnumerable<Type> EnumerateTypeHierarchy()
        {
            for (var type = GetType(); type != null && type != typeof(object); type = type.BaseType)
            {
                yield return type;
            }
        }

        private void RejectContradictoryAdmission(WLPortfolioAdmission admission, decimal factor, string member)
        {
            if (admission == null)
            {
                return;
            }
            // A null MarginFactor means an unlevered (1x) overlay, not "unset".
            var declared = admission.Rules.OverlayFactor;
            if (declared != factor)
            {
                throw new InvalidOperationException(
                    $"'{StudioMarginFactorKey}' ({factor}) contradicts the strategy's standalone "
                    + $"WLPortfolioAdmission margin factor ({declared}) declared by {member}.");
            }
        }

        private void ApplySecuritySettings(IEnumerable<Security> securities, bool initial)
        {
            var values = StudioOverrides;
            var targets = new List<Security>();
            var equities = new List<Security>();
            foreach (var security in securities)
            {
                if (!_configuredSecurities.Add(security))
                {
                    continue;
                }
                targets.Add(security);
                if (security.Type == SecurityType.Equity)
                {
                    equities.Add(security);
                }
            }

            if (initial && values.MarginFactor.HasValue && equities.Count == 0
                && Securities.Values.All(security => security.Type != SecurityType.Equity))
            {
                throw new InvalidOperationException(
                    $"'{StudioMarginFactorKey}' has no equity security to apply to.");
            }

            if (values.MarginFactor.HasValue)
            {
                var factor = values.MarginFactor.Value;
                foreach (var security in equities)
                {
                    var model = security.BuyingPowerModel;
                    // A plain GetLeverage match is not proof: PatternDayTradingMarginModel
                    // reports its closed-market leverage at PostInitialize (midnight) and its
                    // SetLeverage is a no-op, so factor 2 would appear applied while the
                    // regular session still trades at 4x. Probe with a different value.
                    var sentinel = factor + 1m;
                    security.SetLeverage(sentinel);
                    if (!LeverageMatches(model.GetLeverage(security), sentinel))
                    {
                        throw new InvalidOperationException(
                            $"'{StudioMarginFactorKey}' ({factor}) is not supported by the buying-power model "
                            + $"of {security.Symbol}: SetLeverage is ignored.");
                    }
                    security.SetLeverage(factor);
                    if (!LeverageMatches(model.GetLeverage(security), factor))
                    {
                        throw new InvalidOperationException(
                            $"'{StudioMarginFactorKey}' ({factor}) is not supported by the buying-power model "
                            + $"of {security.Symbol} (leverage differs between session states).");
                    }
                }
            }

            // Commission and slippage are native Lean models with no equity-only semantics:
            // apply them to every security the keys cover, not just equities.
            foreach (var security in targets)
            {
                if (values.Commission.HasValue)
                {
                    security.FeeModel = new ConstantFeeModel(values.Commission.Value, AccountCurrency);
                }
                if (values.Slippage.HasValue)
                {
                    security.SlippageModel = new ConstantSlippageModel(values.Slippage.Value);
                }
            }
            _modelsApplied = true;
        }

        private static bool LeverageMatches(decimal actual, decimal requested) =>
            Math.Abs(actual - requested) <= 1e-10m;

        private StudioOverrideValues StudioOverrides => _studioOverrides ??= ParseStudioOverrides();

        private StudioOverrideValues ParseStudioOverrides()
        {
            EnsureBacktestOnly();
            var symbols = ParseSymbols(ReadRaw(StudioSymbolsKey));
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

            var sizerText = ReadRaw(StudioSizerKey);
            var sizerAmountText = ReadRaw(StudioSizerAmountKey);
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
                if (!SizerNames.TryGetValue(sizerText.Trim(), out var mode))
                {
                    throw new ArgumentException(
                        $"Parameter '{StudioSizerKey}' value '{sizerText}' is not one of the four "
                        + "supported size modes: Quantity, FixedValue, PercentEquity, MaxRiskPercent.");
                }

                var amount = ParseDecimal(StudioSizerAmountKey, decimal.Zero).Value;
                sizeRule = new WLSizeRule(mode, amount);
            }

            var commission = ParseDecimal(StudioCommissionKey, decimal.Zero);
            var slippage = ParseDecimal(StudioSlippageKey, decimal.Zero, maximum: 1m);
            return new StudioOverrideValues(
                symbols, startDate, endDate, cash, marginFactor, sizeRule, commission, slippage);
        }

        private void RejectUnsupportedKeysFromConfig()
        {
            string json;
            try
            {
                json = Config.Get("parameters");
            }
            catch (Exception)
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            Dictionary<string, string> parameters;
            try
            {
                parameters = JsonConvert.DeserializeObject<Dictionary<string, string>>(json);
            }
            catch (JsonException)
            {
                return;
            }
            if (parameters == null)
            {
                return;
            }

            var capability = StudioCapabilities;
            if (parameters.ContainsKey(StudioSymbolsKey) && !capability.HonorsSymbols)
            {
                throw new InvalidOperationException(
                    $"Strategy {GetType().FullName} does not honour parameter '{StudioSymbolsKey}' "
                    + "and cannot be initialized. Declare WLStudioCapabilities.HonorsSymbols or remove the parameter.");
            }
            if ((parameters.ContainsKey(StudioSizerKey) || parameters.ContainsKey(StudioSizerAmountKey))
                && !capability.HonorsSizer)
            {
                throw new InvalidOperationException(
                    $"Strategy {GetType().FullName} does not honour parameter "
                    + $"{(parameters.ContainsKey(StudioSizerKey) ? StudioSizerKey : StudioSizerAmountKey)} "
                    + "and cannot be initialized. Declare WLStudioCapabilities.HonorsSizer or remove the parameter.");
            }
        }

        private void EnsureBacktestOnly()
        {
            if (!LiveMode)
            {
                return;
            }

            foreach (var key in AllKeys)
            {
                if (IsSupplied(key))
                {
                    throw new InvalidOperationException(
                        $"Studio parameter '{key}' is a backtest-only setting and cannot be used in live mode "
                        + $"for strategy {GetType().FullName}.");
                }
            }
        }

        private static readonly string[] AllKeys =
        {
            StudioSymbolsKey, StudioStartDateKey, StudioEndDateKey, StudioCashKey,
            StudioMarginFactorKey, StudioSizerKey, StudioSizerAmountKey,
            StudioCommissionKey, StudioSlippageKey
        };

        private bool IsSupplied(string key) => GetParameters().ContainsKey(key);

        private string ReadRaw(string key)
        {
            if (!IsSupplied(key))
            {
                return null;
            }
            var supplied = GetParameters()[key];
            if (string.IsNullOrWhiteSpace(supplied))
            {
                throw new ArgumentException($"Parameter '{key}' is present but has no value.");
            }
            // Presence comes from the parameter dictionary; the value comes from GetParameter.
            return GetParameter(key, supplied);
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
                if (!TickerPattern.IsMatch(ticker)
                    || Array.Exists(ticker.Split('.'), component =>
                        component.Length == 0 || component.All(character => !(char.IsAsciiLetterOrDigit(character)))))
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
            var text = ReadRaw(key);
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

            date = date.Date;
            var today = DateTime.UtcNow.ConvertFromUtc(TimeZone).Date;
            if (date < new DateTime(1900, 1, 1) || date > (key == StudioStartDateKey ? today : today.AddDays(-1)))
            {
                throw new ArgumentOutOfRangeException(
                    key, date, $"Parameter '{key}' must be between 1900-01-01 and "
                    + $"{(key == StudioStartDateKey ? today : today.AddDays(-1)):yyyy-MM-dd}.");
            }
            return date;
        }

        private decimal? ParseDecimal(string key, decimal minimum, bool inclusiveMinimum = true, decimal? maximum = null)
        {
            var text = ReadRaw(key);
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
