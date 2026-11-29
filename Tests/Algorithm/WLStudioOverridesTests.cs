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
using Newtonsoft.Json;
using NUnit.Framework;
using QuantConnect.Algorithm.CSharp.WLStyle;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Brokerages;
using QuantConnect.Configuration;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.Slippage;
using QuantConnect.Securities;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
    [NonParallelizable]
    public class WLStudioOverridesTests
    {
        private const string ProbeName = "QuantConnect.Tests.Algorithm.WLStudioOverridesTests+StudioOverrideProbe";

        // The 13 Phase 1-3 WLStyle*RegressionAlgorithm pins. The full regression gate
        // recomputes each hash; this test pins the declared values so a silent re-pin fails.
        private static readonly Dictionary<string, string> PinnedHashes = new()
        {
            ["WLStyleFillForwardRegressionAlgorithm"] = "1c66a41541c7397e1e019825d8cffbae",
            ["WLStyleIndicatorSeriesRegressionAlgorithm"] = "774943f536505c3ea41a9b4ef2a050c4",
            ["WLStyleStopLimitRegressionAlgorithm"] = "ae368cfd9a5aec97e36cc3a338c5604e",
            ["WLStyleMarketOnOpenRegressionAlgorithm"] = "ce894bc642abfb5804422c522b959fbc",
            ["WLStyleMarketOnOpenExtendedHoursRegressionAlgorithm"] = "f9bd37c886adf0aefaed819c6b7fe2a5",
            ["WLStyleMarketOnCloseRegressionAlgorithm"] = "7547fa953e761e712a2325cd9b422518",
            ["WLStyleMarketOnCloseCutoffRegressionAlgorithm"] = "d41d8cd98f00b204e9800998ecf8427e",
            ["WLStylePortfolioRotationRegressionAlgorithm"] = "32327c536aebb3b90a6a564a901ce8d9",
            ["WLStylePortfolioStaleSymbolRegressionAlgorithm"] = "d41d8cd98f00b204e9800998ecf8427e",
            ["WLStyleOrderTimingRegressionAlgorithm"] = "bef165b8ea25307e44f2818149ae7c0d",
            ["WLStyleOvernightStopRegressionAlgorithm"] = "374889f72ee7ba04047be68429483f98",
            ["WLStylePerSymbolGapRegressionAlgorithm"] = "ee53618be311cf4e4701972085605649",
            ["WLStylePreExecuteCrossSymbolRegressionAlgorithm"] = "003718c4d6ab89302a5a766898f3d3e0"
        };

        [Test]
        public void NoOverridesLeaveEngineSettingsUntouched()
        {
            var control = new StudioOverrideProbe();
            var probe = new StudioOverrideProbe();
            probe.SetParameters(new Dictionary<string, string>());

            var before = (control.StartDate, control.EndDate, control.Portfolio.Cash);
            probe.Apply();

            Assert.AreEqual(before, (probe.StartDate, probe.EndDate, probe.Portfolio.Cash));
            Assert.IsEmpty(probe.Symbols);
            Assert.IsNull(probe.Start);
            Assert.IsNull(probe.End);
            Assert.IsNull(probe.Cash);
            Assert.IsNull(probe.MarginFactor);
            Assert.IsNull(probe.Rule);
            Assert.IsNull(probe.Commission);
            Assert.IsNull(probe.Slippage);
        }

        [Test]
        public void ThirteenRegressionPinsAreUnchanged()
        {
            Assert.AreEqual(13, PinnedHashes.Count);
            foreach (var pair in PinnedHashes)
            {
                var type = typeof(SmaCrossWLStyle).Assembly.GetType(
                    "QuantConnect.Algorithm.CSharp." + pair.Key, throwOnError: true);
                var definition = (IRegressionAlgorithmDefinition)Activator.CreateInstance(type);
                Assert.AreEqual(
                    pair.Value,
                    definition.ExpectedStatistics["OrderListHash"],
                    $"pin for {pair.Key} was changed");
            }
        }

        [Test]
        public void PresentKeysAreReadThroughGetParameter()
        {
            var probe = new StudioOverrideProbe();
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSymbolsKey] = "QQQ, IWM",
                [WLStrategyBase.StudioStartDateKey] = "2013-10-08",
                [WLStrategyBase.StudioEndDateKey] = "2013-10-10",
                [WLStrategyBase.StudioCashKey] = "250000.50",
                [WLStrategyBase.StudioMarginFactorKey] = "2.5",
                [WLStrategyBase.StudioSizerKey] = "PercentEquity",
                [WLStrategyBase.StudioSizerAmountKey] = "3.5",
                [WLStrategyBase.StudioCommissionKey] = "1.25",
                [WLStrategyBase.StudioSlippageKey] = "0.002"
            });

            probe.Apply();

            CollectionAssert.AreEqual(new[] { "QQQ", "IWM" }, probe.Symbols);
            Assert.AreEqual(new DateTime(2013, 10, 8), probe.Start);
            Assert.AreEqual(new DateTime(2013, 10, 10), probe.End);
            Assert.AreEqual(250000.50m, probe.Cash);
            Assert.AreEqual(2.5m, probe.MarginFactor);
            Assert.AreEqual(WLSizeMode.PercentEquity, probe.Rule.Mode);
            Assert.AreEqual(3.5m, probe.Rule.Amount);
            Assert.AreEqual(1.25m, probe.Commission);
            Assert.AreEqual(0.002m, probe.Slippage);
            Assert.AreEqual(probe.Start, probe.StartDate);
            Assert.AreEqual(probe.End.Value.Date, probe.EndDate.Date);
            Assert.AreEqual(probe.Cash, probe.Portfolio.Cash);
        }

        [TestCaseSource(nameof(InvalidValues))]
        public void InvalidValuesFailFast(string key, string value, string secondKey, string secondValue)
        {
            var probe = new StudioOverrideProbe();
            var parameters = new Dictionary<string, string> { [key] = value };
            if (secondKey != null)
            {
                parameters[secondKey] = secondValue;
            }
            probe.SetParameters(parameters);

            var exception = Assert.Catch<ArgumentException>(() => probe.Apply());
            var expectedKey = key == WLStrategyBase.StudioSizerAmountKey && secondKey == null
                ? WLStrategyBase.StudioSizerKey
                : key;
            StringAssert.Contains(expectedKey, exception.Message);
        }

        private static IEnumerable<TestCaseData> InvalidValues()
        {
            yield return new TestCaseData(WLStrategyBase.StudioSymbolsKey, "SPY,,QQQ", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSymbolsKey, "SPY QQQ", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSymbolsKey, "SPY,spy", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioStartDateKey, "2024-13-01", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioEndDateKey, "yesterday", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioCashKey, "0", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioCashKey, "-100", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioCashKey, "not-a-number", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioMarginFactorKey, "0.5", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSizerKey, "Bogus", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSizerAmountKey, "-1", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioCommissionKey, "-1", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSlippageKey, "1.5", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioStartDateKey, "2013-10-10", WLStrategyBase.StudioEndDateKey, "2013-10-08");
            yield return new TestCaseData(WLStrategyBase.StudioStartDateKey, "", null, null);
        }

        [Test]
        public void SymbolOverrideSwapsTheTradedSymbolAndOrderListHash()
        {
            var baseline = RunProbe(new Dictionary<string, string>());
            var swapped = RunProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSymbolsKey] = "QQQ,IWM"
            });

            Assert.AreNotEqual(
                baseline.Results.FinalStatistics["OrderListHash"],
                swapped.Results.FinalStatistics["OrderListHash"]);
            StringAssert.Contains(
                "symbol=QQQ",
                string.Join(Environment.NewLine, swapped.Logs),
                "the override symbol must be the one the strategy trades");
        }

        [Test]
        public void StartDateOverrideChangesTheExecutionWindow()
        {
            var baseline = RunProbe(new Dictionary<string, string>());
            var overridden = RunProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioStartDateKey] = "2013-10-09"
            });

            Assert.AreNotEqual(
                baseline.Results.FinalStatistics["OrderListHash"],
                overridden.Results.FinalStatistics["OrderListHash"]);
            StringAssert.Contains(
                "2013-10-09",
                string.Join(Environment.NewLine, overridden.Logs),
                "the overridden start date must reach the strategy");
        }

        [Test]
        public void EndDateOverrideChangesTheExecutionWindow()
        {
            var baseline = RunProbe(new Dictionary<string, string>());
            var overridden = RunProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioEndDateKey] = "2013-10-08"
            });

            Assert.AreNotEqual(
                baseline.Results.FinalStatistics["OrderListHash"],
                overridden.Results.FinalStatistics["OrderListHash"]);
        }

        [Test]
        public void CashOverrideChangesStartingEquityAndOrderListHash()
        {
            var sizer = new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSizerKey] = "PercentEquity",
                [WLStrategyBase.StudioSizerAmountKey] = "1"
            };
            var baseline = RunProbe(sizer);
            var parameters = new Dictionary<string, string>(sizer)
            {
                [WLStrategyBase.StudioCashKey] = "200000"
            };
            var overridden = RunProbe(parameters);

            StringAssert.Contains("200000", overridden.Results.FinalStatistics["Start Equity"]);
            Assert.AreNotEqual(
                baseline.Results.FinalStatistics["OrderListHash"],
                overridden.Results.FinalStatistics["OrderListHash"]);
        }

        [Test]
        public void MarginFactorOverrideChangesLeverageAndFillsAnOtherwiseRejectedOrder()
        {
            var sizer = new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSizerKey] = "FixedValue",
                [WLStrategyBase.StudioSizerAmountKey] = "150000"
            };
            var unlevered = RunProbe(new Dictionary<string, string>(sizer)
            {
                [WLStrategyBase.StudioMarginFactorKey] = "1"
            });
            var levered = RunProbe(new Dictionary<string, string>(sizer)
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2"
            });

            var unleveredLog = string.Join(Environment.NewLine, unlevered.Logs);
            var leveredLog = string.Join(Environment.NewLine, levered.Logs);
            StringAssert.Contains("qty=0", unleveredLog);
            StringAssert.Contains("leverage=2", leveredLog);
            StringAssert.Contains("qty=", leveredLog);
            Assert.IsFalse(leveredLog.Contains("qty=0"), "leverage 2 should let the 1.5x order fill");
        }

        [Test]
        public void SizerOverrideChangesQuantityAndOrderListHash()
        {
            var baseline = RunProbe(new Dictionary<string, string>());
            var overridden = RunProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSizerKey] = "FixedValue",
                [WLStrategyBase.StudioSizerAmountKey] = "10000"
            });

            Assert.AreNotEqual(
                baseline.Results.FinalStatistics["OrderListHash"],
                overridden.Results.FinalStatistics["OrderListHash"]);
            StringAssert.Contains(
                "WL-PROBE symbol=SPY",
                string.Join(Environment.NewLine, overridden.Logs));
        }

        [Test]
        public void CommissionOverrideChangesFees()
        {
            var baseline = RunProbe(new Dictionary<string, string>());
            var overridden = RunProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioCommissionKey] = "1.25"
            });

            Assert.AreEqual(
                "$1.25",
                overridden.Results.FinalStatistics["Total Fees"],
                "the flat per-order fee must replace the brokerage fee model");
            Assert.AreNotEqual(
                baseline.Results.FinalStatistics["Total Fees"],
                overridden.Results.FinalStatistics["Total Fees"]);
            StringAssert.Contains(
                "fee=ConstantFeeModel",
                string.Join(Environment.NewLine, overridden.Logs));
        }

        [Test]
        public void SlippageOverrideChangesFillPriceAndEndEquity()
        {
            var baseline = RunProbe(new Dictionary<string, string>());
            var overridden = RunProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSlippageKey] = "0.01"
            });

            Assert.AreNotEqual(
                baseline.Results.FinalStatistics["End Equity"],
                overridden.Results.FinalStatistics["End Equity"]);
            StringAssert.Contains(
                "slippage=ConstantSlippageModel",
                string.Join(Environment.NewLine, overridden.Logs));
        }

        [Test]
        public void MarginFactorRejectsCashAccountFactorAboveOne()
        {
            var probe = new StudioOverrideProbe();
            probe.SetBrokerageModel(QuantConnect.Brokerages.BrokerageName.Default, AccountType.Cash);
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2"
            });

            var exception = Assert.Throws<InvalidOperationException>(() => probe.Apply());
            StringAssert.Contains(WLStrategyBase.StudioMarginFactorKey, exception.Message);
        }

        private static AlgorithmRunnerResults RunProbe(Dictionary<string, string> parameters)
        {
            Config.Reset();
            return AlgorithmRunner.RunLocalBacktest(
                ProbeName,
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed,
                returnLogs: true,
                algorithmLocation: "QuantConnect.Tests.dll",
                customConfigurations: new Dictionary<string, string>
                {
                    ["parameters"] = JsonConvert.SerializeObject(parameters)
                });
        }

        /// <summary>
        /// Minimal WLStyle strategy that consumes the exposed overrides. It is defined in
        /// the test assembly and launched through AlgorithmRunner with algorithmLocation.
        /// </summary>
        public sealed class StudioOverrideProbe : WLStrategyBase
        {
            private Symbol _traded;

            public void Apply() => ApplyWLStudioOverrides();

            public IReadOnlyList<string> Symbols => WLStudioSymbols;
            public DateTime? Start => WLStudioStartDate;
            public DateTime? End => WLStudioEndDate;
            public decimal? Cash => WLStudioCash;
            public decimal? MarginFactor => WLStudioMarginFactor;
            public WLSizeRule Rule => WLStudioSizeRule;
            public decimal? Commission => WLStudioCommission;
            public decimal? Slippage => WLStudioSlippage;

            public override void Initialize()
            {
                SetBrokerageModel(QuantConnect.Brokerages.BrokerageName.Default, AccountType.Margin);
                // Apply before subscriptions so overridden dates and cash are used by AddEquity.
                ApplyWLStudioOverrides();
                if (!WLStudioStartDate.HasValue)
                {
                    SetStartDate(2013, 10, 7);
                }
                if (!WLStudioEndDate.HasValue)
                {
                    SetEndDate(2013, 10, 11);
                }
                if (!WLStudioCash.HasValue)
                {
                    SetCash(100000m);
                }

                var tickers = WLStudioSymbols.Count > 0
                    ? WLStudioSymbols
                    : new[] { "SPY" };
                foreach (var ticker in tickers)
                {
                    var security = AddEquity(ticker, Resolution.Daily, leverage: 1m);
                    _traded ??= security.Symbol;
                }
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
                if (bars.Symbol != _traded || idx != 1)
                {
                    return;
                }

                var basis = (decimal)bars.Close[idx];
                var raw = WLStudioSizeRule == null
                    ? 1m
                    : WLPositionSizing.Calculate(
                        WLStudioSizeRule,
                        new WLSizeContext(WLTradeSide.Long, Portfolio.TotalPortfolioValue, Portfolio.Cash, basis));
                var quantity = WLPositionSizing.Constrain(raw, 1m, null, null, null);
                if (quantity <= 0m)
                {
                    return;
                }

                PlaceTrade(bars, TransactionType.Buy, OrderType.Market, quantity, signalName: "studio override probe");
            }

            public override void OnEndOfAlgorithm()
            {
                var security = Securities[_traded];
                Log(string.Format(
                    CultureInfo.InvariantCulture,
                    "WL-PROBE symbol={0} qty={1} leverage={2} fee={3} slippage={4}",
                    _traded.Value,
                    Portfolio[_traded].Quantity,
                    security.Leverage,
                    security.FeeModel.GetType().Name,
                    security.SlippageModel.GetType().Name));
                base.OnEndOfAlgorithm();
            }
        }
    }
}
