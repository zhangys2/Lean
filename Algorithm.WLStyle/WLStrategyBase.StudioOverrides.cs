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
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using QuantConnect.Configuration;
using QuantConnect.Data.Market;
using QuantConnect.Data.UniverseSelection;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.Fills;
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
    /// once at that point, to later universe additions, and again whenever the engine
    /// re-runs the security initializer (a same-step <c>RemoveSecurity</c>/<c>AddEquity</c>
    /// reuses the instance and replaces the brokerage models). Symbols and the size rule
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

        // State travels with the Security instance, not its symbol: a universe removal that
        // is not a reset leaves the overrides attached, while a real reinitialization replaces
        // the model instances and is detected on next use. Weak keys avoid retaining removed
        // securities for the lifetime of the algorithm.
        private static readonly ConditionalWeakTable<Security, StudioSecurityState> SecurityStates = new();
        // A detached security used only to give ConstantSlippageModel the exact bar that was
        // filled. It is never added to Securities, so it cannot affect the running algorithm.
        private static readonly ConditionalWeakTable<Security, Security> SlippageProbes = new();

        private StudioOverrideValues _studioOverrides;
        private bool _symbolsResolved;
        private bool _sizerResolved;
        private bool _modelsApplied;
        private bool _studioRepairInstalled;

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
            InstallStudioRepairInitializer();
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
            if (changes == null || !_modelsApplied)
            {
                return;
            }

            // Lean filters custom and internal securities out of the lists handed to user code,
            // but the readme's promise covers every security type. Read the unfiltered view for
            // the duration of this call (the same mutable object is later passed to the framework
            // callback, so the original flags are restored) and use one rule at setup and runtime.
            var custom = changes.FilterCustomSecurities;
            var internalSecurities = changes.FilterInternalSecurities;
            IReadOnlyList<Security> added;
            try
            {
                changes.FilterCustomSecurities = false;
                changes.FilterInternalSecurities = false;
                added = changes.AddedSecurities;
            }
            finally
            {
                changes.FilterCustomSecurities = custom;
                changes.FilterInternalSecurities = internalSecurities;
            }

            ApplySecuritySettings(added, initial: false);
            foreach (var security in added)
            {
                RestoreFillWrappers(security);
            }
        }

        /// <summary>
        /// Reapplies overrides when a security was reinitialized behind our back (for example a
        /// same-step <c>RemoveSecurity</c>/<c>AddEquity</c> that produces no selection callback).
        /// Called from the security initializer, the fill wrappers and before WL admission.
        /// </summary>
        internal void EnsureStudioModels(Security security)
        {
            if (!_modelsApplied)
            {
                return;
            }

            ApplySecuritySettings(new[] { security }, initial: false);
            RestoreFillWrappers(security);
        }

        /// <summary>
        /// Reinstalls the adapter fill wrappers around a security's current fill model. The
        /// wrappers are idempotent: installation inspects the attached chain first.
        /// </summary>
        private void RestoreFillWrappers(Security security)
        {
            var state = SecurityStates.GetValue(security, _ => new StudioSecurityState());
            if (state.AdapterFillRequested)
            {
                InstallAdapterFillModel(security);
            }
            if (state.TransactionFillRequested)
            {
                InstallTransactionFillModel(security);
            }
        }

        /// <summary>Attaches the adapter fill wrapper once, around the current native model.</summary>
        private WLStyleFillModel InstallAdapterFillModel(Security security)
        {
            var fillModel = FindFillWrapper<WLStyleFillModel>(security.FillModel);
            if (fillModel == null)
            {
                fillModel = new WLStyleFillModel(security.FillModel);
                security.SetFillModel(fillModel);
            }
            SecurityStates.GetValue(security, _ => new StudioSecurityState()).AdapterFillRequested = true;
            return fillModel;
        }

        /// <summary>Attaches the WL transaction fill wrapper once, around the current native model.</summary>
        private void InstallTransactionFillModel(Security security)
        {
            if (FindFillWrapper<WLTransactionFillModel>(security.FillModel) == null)
            {
                security.SetFillModel(new WLTransactionFillModel(security.FillModel));
            }
            SecurityStates.GetValue(security, _ => new StudioSecurityState()).TransactionFillRequested = true;
        }

        /// <summary>
        /// Runs the studio repair after the engine's security initializer. A same-step
        /// <c>RemoveSecurity</c>/<c>AddEquity</c> reuses the security instance and re-runs the
        /// initializer, which replaces the brokerage models; repairing inside that call closes
        /// the window before any order or WL admission check can observe the reset models.
        /// </summary>
        private void InstallStudioRepairInitializer()
        {
            if (_studioRepairInstalled)
            {
                return;
            }

            _studioRepairInstalled = true;
            AddSecurityInitializer(new StudioRepairSecurityInitializer(this));
            // CreateSecurity applies an explicit leverage after the initializer runs, so also
            // repair when the security joins the collection (the AddEquity path).
            Securities.CollectionChanged += (object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args) =>
            {
                if (!_modelsApplied || args.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add)
                {
                    return;
                }

                foreach (Security security in args.NewItems)
                {
                    EnsureStudioModels(security);
                }
            };
        }

        private sealed class StudioRepairSecurityInitializer : ISecurityInitializer
        {
            private readonly WLStrategyBase _strategy;

            public StudioRepairSecurityInitializer(WLStrategyBase strategy)
            {
                _strategy = strategy;
            }

            public void Initialize(Security security)
            {
                _strategy.EnsureStudioModels(security);
            }
        }

        /// <summary>
        /// Prices adapter open fills off the exact TradeBar that produced the fill. A constant
        /// model otherwise reads whichever datum the cache last saw (often a QuoteBar), which
        /// need not be the bar used for the fill. Other models keep their own approximation.
        /// </summary>
        internal static decimal OpenFillSlippage(Security security, Order order, TradeBar fillBar)
        {
            var model = security.SlippageModel;
            if (model is not ConstantSlippageModel)
            {
                return model.GetSlippageApproximation(security, order);
            }

            var probe = SlippageProbes.GetValue(security, source => new Security(
                source.Symbol,
                null,
                new Cash(source.QuoteCurrency.Symbol, 0m, 1m),
                source.SymbolProperties,
                null,
                RegisteredSecurityDataTypesProvider.Null,
                new SecurityCache()));
            probe.SetMarketPrice(fillBar);
            return model.GetSlippageApproximation(
                probe, new MarketOnOpenOrder(order.Symbol, order.Quantity, order.Time));
        }

        /// <summary>Finds an adapter wrapper anywhere in the attached fill-model chain.</summary>
        internal static T FindFillWrapper<T>(IFillModel model) where T : class
        {
            while (model != null)
            {
                if (model is T match)
                {
                    return match;
                }
                model = model switch
                {
                    WLStyleFillModel adapter => adapter.Inner,
                    WLTransactionFillModel transaction => transaction.Inner,
                    _ => null
                };
            }
            return null;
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
                    $"'{WalkForwardEndParameter}' value {_walkForwardEnd.Value.AddDays(1):yyyy-MM-dd} "
                    + $"and '{WalkForwardStartParameter}' value {_walkForwardStart.Value:yyyy-MM-dd} give a "
                    + $"walk-forward window ({_walkForwardStart.Value:yyyy-MM-dd} to {_walkForwardEnd.Value:yyyy-MM-dd}) "
                    + $"outside the engine's immutable bounds "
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
                    if (field.FieldType != typeof(WLPortfolioAdmission))
                    {
                        continue;
                    }
                    // An unreadable member cannot be proven to hold no contradictory book, so
                    // the override fails closed instead of silently passing as "no book".
                    WLPortfolioAdmission admission;
                    try
                    {
                        admission = field.GetValue(this) as WLPortfolioAdmission;
                    }
                    catch (Exception exception)
                    {
                        throw new InvalidOperationException(
                            $"'{StudioMarginFactorKey}' cannot be verified: reading the strategy's standalone "
                            + $"WLPortfolioAdmission field {field.Name} failed.",
                            exception);
                    }
                    RejectContradictoryAdmission(admission, factor, field.Name);
                }
                foreach (var property in type.GetProperties(DeclaredInstanceMembers))
                {
                    if (property.PropertyType != typeof(WLPortfolioAdmission)
                        || property.GetIndexParameters().Length != 0
                        || property.GetMethod == null)
                    {
                        // Indexers and write-only properties are never read: invoking them can
                        // throw or run arbitrary strategy code that has nothing to do with admission.
                        continue;
                    }
                    WLPortfolioAdmission admission;
                    try
                    {
                        admission = property.GetValue(this) as WLPortfolioAdmission;
                    }
                    catch (Exception exception)
                    {
                        throw new InvalidOperationException(
                            $"'{StudioMarginFactorKey}' cannot be verified: reading the strategy's standalone "
                            + $"WLPortfolioAdmission property {property.Name} failed.",
                            exception);
                    }
                    RejectContradictoryAdmission(admission, factor, property.Name);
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
                var state = SecurityStates.GetValue(security, _ => new StudioSecurityState());
                // The brokerage initializer replaces these instances on every real reset/re-add.
                // Reference identity, not symbol or a "seen" set, decides whether the override is
                // still attached, and the buying-power model is also compared by value: an in-place
                // SetLeverage that changes GetLeverage makes the security stale. A removal that did
                // not reset changes nothing and stays a no-op.
                var stale = !state.Configured
                    || (values.Commission.HasValue && !ReferenceEquals(security.FeeModel, state.FeeModel))
                    || (values.Slippage.HasValue && !ReferenceEquals(security.SlippageModel, state.SlippageModel))
                    || (values.MarginFactor.HasValue && security.Type == SecurityType.Equity
                        && (!ReferenceEquals(security.BuyingPowerModel, state.BuyingPowerModel)
                            || !LeverageMatches(security.BuyingPowerModel.GetLeverage(security),
                                values.MarginFactor.Value)));
                if (!stale)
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
                    VerifySessionInvariantLeverage(security, factor);
                    SecurityStates.GetValue(security, _ => new StudioSecurityState()).BuyingPowerModel =
                        security.BuyingPowerModel;
                }
            }

            // Commission and slippage are native Lean models with no equity-only semantics:
            // apply them to every security the keys cover, not just equities, including custom
            // and internal securities that Lean hides from the user callback.
            foreach (var security in targets)
            {
                var state = SecurityStates.GetValue(security, _ => new StudioSecurityState());
                if (values.Commission.HasValue)
                {
                    security.FeeModel = new ConstantFeeModel(values.Commission.Value, AccountCurrency);
                    state.FeeModel = security.FeeModel;
                }
                if (values.Slippage.HasValue)
                {
                    security.SlippageModel = new ConstantSlippageModel(values.Slippage.Value);
                    state.SlippageModel = security.SlippageModel;
                }
                state.Configured = true;
            }
            _modelsApplied = true;
        }

        /// <summary>
        /// Sets the requested factor and samples GetLeverage in both an open and a closed
        /// session, restoring the security's original clock. A model whose leverage changes
        /// with the session, or which ignores SetLeverage, cannot be proven and is rejected.
        /// </summary>
        private void VerifySessionInvariantLeverage(Security security, decimal factor)
        {
            security.SetLeverage(factor);
            var original = TimeKeeper.GetLocalTimeKeeper(security.Exchange.TimeZone);
            // A security created after PostInitialize has no clock of its own yet, so give
            // it the algorithm clock before the probe reads LocalTime.
            security.SetLocalTimeKeeper(original);
            try
            {
                foreach (var utc in SessionSampleTimes(security))
                {
                    security.SetLocalTimeKeeper(new QuantConnect.TimeKeeper(utc, security.Exchange.TimeZone)
                        .GetLocalTimeKeeper(security.Exchange.TimeZone));
                    if (!LeverageMatches(security.BuyingPowerModel.GetLeverage(security), factor))
                    {
                        throw new InvalidOperationException(
                            $"'{StudioMarginFactorKey}' ({factor}) is not supported by the buying-power model "
                            + $"of {security.Symbol}: leverage differs between session states or SetLeverage is ignored.");
                    }
                }
            }
            finally
            {
                security.SetLocalTimeKeeper(original);
            }
        }

        /// <summary>
        /// One regular-session and one closed-session UTC sample for the security's exchange,
        /// derived from its published hours: the next regular open after the security's clock
        /// and the instant just before it. No fixed date and no whole-hour grid, so a short
        /// session or a market closed on one calendar day still probes both states.
        /// </summary>
        private static IEnumerable<DateTime> SessionSampleTimes(Security security)
        {
            var hours = security.Exchange.Hours;
            DateTime openLocal;
            DateTime closedLocal;
            try
            {
                openLocal = hours.GetNextMarketOpen(security.LocalTime, false);
                closedLocal = openLocal.AddMinutes(-1);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    $"'{StudioMarginFactorKey}' cannot verify both session states for {security.Symbol}.",
                    exception);
            }

            // A 24/7 exchange has no closed instant, so the factor cannot be proven either way.
            if (!hours.IsOpen(openLocal, false) || hours.IsOpen(closedLocal, false))
            {
                throw new InvalidOperationException(
                    $"'{StudioMarginFactorKey}' cannot verify both session states for {security.Symbol}.");
            }

            yield return closedLocal.ConvertToUtc(security.Exchange.TimeZone);
            yield return openLocal.ConvertToUtc(security.Exchange.TimeZone);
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

        /// <summary>Per-instance override state. Weak keys mean removed securities can be collected.</summary>
        private sealed class StudioSecurityState
        {
            public bool Configured;
            public IFeeModel FeeModel;
            public ISlippageModel SlippageModel;
            public IBuyingPowerModel BuyingPowerModel;
            public bool AdapterFillRequested;
            public bool TransactionFillRequested;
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
