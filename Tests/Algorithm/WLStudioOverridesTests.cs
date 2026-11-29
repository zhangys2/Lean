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
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using NUnit.Framework;
using QuantConnect.Algorithm.CSharp.WLStyle;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Configuration;
using QuantConnect.Data.UniverseSelection;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Securities;
using QuantConnect.Tests.Engine.DataFeeds;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
    [NonParallelizable]
    public class WLStudioOverridesTests
    {
        private const string ProbeName = "QuantConnect.Tests.Algorithm.WLStudioOverridesTests+StudioOverrideProbe";
        private const string StudioStrategy = nameof(StudioSmaCrossWLStyle);

        // The 13 Phase 1-3 WLStyle*RegressionAlgorithm pins. The full regression gate
        // recomputes every hash; this test pins the declared values so a silent re-pin fails.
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
            var control = AddSpy(new StudioOverrideProbe());
            var probe = AddSpy(new StudioOverrideProbe());
            probe.SetParameters(new Dictionary<string, string>());
            var feeBefore = probe.Spy.FeeModel.GetType();
            var slippageBefore = probe.Spy.SlippageModel.GetType();
            var leverageBefore = probe.Spy.BuyingPowerModel.GetLeverage(probe.Spy);

            probe.Apply();

            Assert.AreEqual((control.StartDate, control.EndDate, control.Portfolio.Cash),
                (probe.StartDate, probe.EndDate, probe.Portfolio.Cash));
            Assert.AreEqual(feeBefore, probe.Spy.FeeModel.GetType());
            Assert.AreEqual(slippageBefore, probe.Spy.SlippageModel.GetType());
            Assert.AreEqual(leverageBefore, probe.Spy.BuyingPowerModel.GetLeverage(probe.Spy));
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
                Assert.AreEqual(pair.Value, definition.ExpectedStatistics["OrderListHash"], $"pin for {pair.Key}");
            }
        }

        [Test]
        public void PresentKeysAreReadThroughGetParameterInAnyCulture()
        {
            var original = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
                var probe = AddSpy(new StudioOverrideProbe());
                probe.SetParameters(new Dictionary<string, string>
                {
                    [WLStrategyBase.StudioStartDateKey] = "2013-10-08",
                    [WLStrategyBase.StudioEndDateKey] = "2013-10-10",
                    [WLStrategyBase.StudioCashKey] = "250000.50",
                    [WLStrategyBase.StudioMarginFactorKey] = "2.5",
                    [WLStrategyBase.StudioCommissionKey] = "1.25",
                    [WLStrategyBase.StudioSlippageKey] = "0.002"
                });

                probe.Apply();

                Assert.IsEmpty(probe.Symbols);
                Assert.AreEqual(new DateTime(2013, 10, 8), probe.Start);
                Assert.AreEqual(new DateTime(2013, 10, 10), probe.End);
                Assert.AreEqual(250000.50m, probe.Cash);
                Assert.AreEqual(2.5m, probe.MarginFactor);
                Assert.IsNull(probe.Rule);
                Assert.AreEqual(1.25m, probe.Commission);
                Assert.AreEqual(0.002m, probe.Slippage);
                Assert.AreEqual(probe.Start, probe.StartDate);
                Assert.AreEqual(probe.End.Value.Date, probe.EndDate.Date);
                Assert.AreEqual(probe.Cash, probe.Portfolio.Cash);
                Assert.AreEqual(2.5m, probe.Spy.BuyingPowerModel.GetLeverage(probe.Spy));
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        [TestCaseSource(nameof(InvalidValues))]
        public void InvalidValuesFailFast(string key, string value, string secondKey, string secondValue)
        {
            var probe = AddSpy(new StudioOverrideProbe());
            var parameters = new Dictionary<string, string> { [key] = value };
            if (secondKey != null)
            {
                parameters[secondKey] = secondValue;
            }
            probe.SetParameters(parameters);

            var exception = Assert.Catch<ArgumentException>(() => probe.Apply());
            var expectedKey = secondKey == null
                && key == WLStrategyBase.StudioSizerAmountKey
                ? WLStrategyBase.StudioSizerKey
                : key;
            StringAssert.Contains(expectedKey, exception.Message);
        }

        private static IEnumerable<TestCaseData> InvalidValues()
        {
            yield return new TestCaseData(WLStrategyBase.StudioSymbolsKey, "SPY,,QQQ", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSymbolsKey, "SPY QQQ", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSymbolsKey, "SPY,spy", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSymbolsKey, ".", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSymbolsKey, "..", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSymbolsKey, "A..B", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSymbolsKey, "SPY/QQQ", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSymbolsKey, null, null, null);
            yield return new TestCaseData(WLStrategyBase.StudioStartDateKey, "2024-13-01", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioStartDateKey, "1899-12-31", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioStartDateKey, "2999-01-01", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioStartDateKey, "", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioStartDateKey, null, null, null);
            yield return new TestCaseData(WLStrategyBase.StudioEndDateKey, "yesterday", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioEndDateKey, null, null, null);
            yield return new TestCaseData(WLStrategyBase.StudioCashKey, "0", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioCashKey, "-100", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioCashKey, "not-a-number", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioCashKey, "1,5", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioCashKey, null, null, null);
            yield return new TestCaseData(WLStrategyBase.StudioMarginFactorKey, "0.5", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSizerKey, "Bogus", WLStrategyBase.StudioSizerAmountKey, "2");
            yield return new TestCaseData(WLStrategyBase.StudioSizerKey, "1", WLStrategyBase.StudioSizerAmountKey, "2");
            yield return new TestCaseData(WLStrategyBase.StudioSizerKey, "FixedValue, PercentEquity", WLStrategyBase.StudioSizerAmountKey, "2");
            yield return new TestCaseData(WLStrategyBase.StudioSizerKey, "FixedValue", WLStrategyBase.StudioSizerAmountKey, "-1");
            yield return new TestCaseData(WLStrategyBase.StudioSizerAmountKey, "-1", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioCommissionKey, "-1", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioSlippageKey, "1.5", null, null);
            yield return new TestCaseData(WLStrategyBase.StudioStartDateKey, "2013-10-10", WLStrategyBase.StudioEndDateKey, "2013-10-08");
            yield return new TestCaseData(WLStrategyBase.StudioStartDateKey, "2013-10-10", WLStrategyBase.StudioEndDateKey, "2013-10-10");
        }

        [Test]
        public void ExistingStrategyRejectsUnhonouredSymbolOverride()
        {
            var results = Run(nameof(SmaCrossWLStyle), new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSymbolsKey] = "QQQ"
            }, AlgorithmStatus.Running);

            var log = Log(results);
            StringAssert.Contains("does not honour parameter 'wl-symbols'", log);
            StringAssert.Contains(nameof(SmaCrossWLStyle), log);
        }

        [Test]
        public void OptInStrategySubscribesAndFillsOverriddenSymbols()
        {
            var baseline = RunStudio(new Dictionary<string, string>());
            var results = RunStudio(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSymbolsKey] = "QQQ,IWM"
            });
            var instance = (StudioSmaCrossWLStyle)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;

            CollectionAssert.AreEquivalent(
                new[] { "QQQ", "IWM" },
                instance.SubscribedSymbols.Select(symbol => symbol.Value).ToList());
            Assert.IsFalse(instance.SubscribedSymbols.Any(symbol => symbol.Value == "SPY"));
            Assert.AreEqual(new DateTime(2013, 10, 7), instance.EffectiveStart);
            Assert.AreEqual(new DateTime(2013, 10, 11).AddDays(1).AddTicks(-1), instance.EffectiveEnd);
            Assert.AreEqual(100000m, instance.InitialCash);

            var log = RunLog(StudioStrategy);
            StringAssert.Contains("Time: 10/09/2013 20:00:00", log);
            StringAssert.Contains("Status: Filled Quantity: 1 FillQuantity: 1 FillPrice: $71.89769", log);
            StringAssert.Contains("Symbol: QQQ", log);
            Assert.IsFalse(log.Contains("Symbol: SPY"), "the default symbol must not be subscribed");
            Assert.AreNotEqual(
                baseline.Results.FinalStatistics["OrderListHash"],
                results.Results.FinalStatistics["OrderListHash"]);
        }

        [Test]
        public void SizerAmountChangesFilledQuantityWithModeFixed()
        {
            var one = RunStudio(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSizerKey] = "Quantity",
                [WLStrategyBase.StudioSizerAmountKey] = "1"
            });
            var oneQuantity = ParseFillQuantity(RunLog(StudioStrategy));
            var two = RunStudio(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSizerKey] = "Quantity",
                [WLStrategyBase.StudioSizerAmountKey] = "2"
            });
            var twoQuantity = ParseFillQuantity(RunLog(StudioStrategy));

            Assert.AreEqual(1m, oneQuantity);
            Assert.AreEqual(2m, twoQuantity);
            Assert.AreNotEqual(
                one.Results.FinalStatistics["OrderListHash"],
                two.Results.FinalStatistics["OrderListHash"]);
        }

        [Test]
        public void AllFourDocumentedSizerModesChangeQuantity()
        {
            var quantities = new List<decimal>();
            foreach (var mode in new[] { "Quantity", "FixedValue", "PercentEquity", "MaxRiskPercent" })
            {
                var amount = mode == "Quantity" ? "2" : mode == "FixedValue" ? "10000" : "2";
                var results = RunStudio(new Dictionary<string, string>
                {
                    [WLStrategyBase.StudioSizerKey] = mode,
                    [WLStrategyBase.StudioSizerAmountKey] = amount
                });
                var instance = (StudioSmaCrossWLStyle)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;
                Assert.AreEqual(amount, instance.EffectiveRule.Amount.ToString(CultureInfo.InvariantCulture));
                quantities.Add(ParseFillQuantity(RunLog(StudioStrategy)));
            }

            Assert.AreEqual(4, quantities.Distinct().Count(), "each documented mode must size differently");
        }

        [Test]
        public void StartDateOverrideShortensWindowAndHasNoEarlierFill()
        {
            var baseline = RunStudio(new Dictionary<string, string>());
            var results = RunStudio(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioStartDateKey] = "2013-10-09"
            });
            var instance = (StudioSmaCrossWLStyle)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;

            Assert.AreEqual(new DateTime(2013, 10, 9), instance.EffectiveStart);
            Assert.IsFalse(RunLog(StudioStrategy).Contains("Time: 10/08/2013"), "no fill before the overridden start");
            Assert.AreNotEqual(
                baseline.Results.FinalStatistics["OrderListHash"],
                results.Results.FinalStatistics["OrderListHash"]);
        }

        [Test]
        public void EndDateOverrideRemovesHeldOutBars()
        {
            var baseline = RunStudio(new Dictionary<string, string>());
            var results = RunStudio(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioEndDateKey] = "2013-10-08"
            });
            var instance = (StudioSmaCrossWLStyle)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;

            Assert.AreEqual(new DateTime(2013, 10, 8).AddDays(1).AddTicks(-1), instance.EffectiveEnd);
            Assert.IsFalse(RunLog(StudioStrategy).Contains("Status: Filled"), "the shortened window cannot fill an order");
            Assert.AreNotEqual(
                baseline.Results.FinalStatistics["OrderListHash"],
                results.Results.FinalStatistics["OrderListHash"]);
        }

        [Test]
        public void EngineOutOfSampleCutoffRemainsAuthoritative()
        {
            var cap = new Dictionary<string, string> { ["out-of-sample-max-end-date"] = "20131008" };
            var capped = RunStudio(new Dictionary<string, string>(), extraConfig: cap);
            Assert.IsFalse(RunLog(StudioStrategy).Contains("10/10/2013"), "capped run must not consume held-out bars");

            var rejected = RunStudio(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioEndDateKey] = "2013-10-11"
            }, AlgorithmStatus.Running, cap);
            var log = Log(rejected) + RunLog(StudioStrategy);
            StringAssert.Contains(WLStrategyBase.StudioEndDateKey, log);
            StringAssert.Contains("2013-10-08", log);
            StringAssert.Contains("setting end date to 20131008", log);
        }

        [Test]
        public void JsonNullParameterFailsFastAtJobLevel()
        {
            Config.Reset();
            var results = AlgorithmRunner.RunLocalBacktest(
                StudioStrategy,
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Running,
                returnLogs: true,
                customConfigurations: new Dictionary<string, string>
                {
                    ["parameters"] = "{\"wl-cash\": null}"
                });

            StringAssert.Contains("Parameter 'wl-cash' is present but has no value", Log(results));
        }

        [Test]
        public void CommissionIsChargedInAccountCurrency()
        {
            var probe = new StudioOverrideProbe();
            probe.SetAccountCurrency("CAD", 100000m);
            AddSpy(probe);
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioCommissionKey] = "1.25"
            });

            probe.Apply();

            var fee = probe.Spy.FeeModel.GetOrderFee(
                new OrderFeeParameters(probe.Spy, new MarketOrder(probe.Spy.Symbol, 1m, DateTime.UtcNow)));
            Assert.AreEqual(1.25m, fee.Amount);
            Assert.AreEqual("CAD", fee.Currency);
        }

        [Test]
        public void SlippageChangesTheExactFillPrice()
        {
            RunStudio(new Dictionary<string, string>());
            var baseline = ParseFillPrice(RunLog(StudioStrategy));
            RunStudio(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSlippageKey] = "0.01"
            });
            var slipped = ParseFillPrice(RunLog(StudioStrategy));

            Assert.AreEqual(
                (double)(baseline * 1.01m),
                (double)slipped,
                0.0001,
                "1% constant slippage must move the fill price exactly");
        }

        [Test]
        public void MarginFactorRejectsUnsupportedBuyingPowerModel()
        {
            var probe = AddSpy(new StudioOverrideProbe());
            probe.Spy.SetBuyingPowerModel(new PatternDayTradingMarginModel(1m, 1m));
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2"
            });

            var exception = Assert.Throws<InvalidOperationException>(() => probe.Apply());
            StringAssert.Contains("no-op", exception.Message);
        }

        [Test]
        public void MarginFactorRejectsContradictoryAdmissionFactor()
        {
            var probe = new AdmissionProbe();
            AddSpy(probe);
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2"
            });

            var exception = Assert.Throws<InvalidOperationException>(() => probe.Apply());
            StringAssert.Contains("contradicts", exception.Message);
        }

        [Test]
        public void LiveModeRejectsStudioKeysButNotTheirAbsence()
        {
            var withKey = AddSpy(new StudioOverrideProbe());
            withKey.SetLiveMode(true);
            withKey.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioCashKey] = "1000"
            });
            var exception = Assert.Throws<InvalidOperationException>(() => withKey.Apply());
            StringAssert.Contains("backtest-only", exception.Message);
            StringAssert.Contains(WLStrategyBase.StudioCashKey, exception.Message);

            var withoutKeys = AddSpy(new StudioOverrideProbe());
            withoutKeys.SetLiveMode(true);
            withoutKeys.SetParameters(new Dictionary<string, string>());
            Assert.DoesNotThrow(() => withoutKeys.Apply());
        }

        [Test]
        public void LateSecuritiesReceiveStudioModels()
        {
            var probe = AddSpy(new StudioOverrideProbe());
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioCommissionKey] = "1.25"
            });
            probe.Apply();

            var late = AddSpy(new StudioOverrideProbe(), "AAPL").Spy;
            probe.OnSecuritiesChanged(SecurityChanges.Create(
                new[] { late }, Array.Empty<Security>(), Array.Empty<Security>(), Array.Empty<Security>()));

            var fee = late.FeeModel.GetOrderFee(
                new OrderFeeParameters(late, new MarketOrder(late.Symbol, 1m, DateTime.UtcNow)));
            Assert.AreEqual(1.25m, fee.Amount);
            Assert.AreEqual(probe.AccountCurrency, fee.Currency);
        }

        private static StudioOverrideProbe AddSpy(StudioOverrideProbe probe, string ticker = "SPY")
        {
            probe.AddEquity(ticker, Resolution.Daily);
            probe.RememberSpy(ticker);
            return probe;
        }

        private static AlgorithmRunnerResults RunStudio(
            Dictionary<string, string> parameters,
            AlgorithmStatus status = AlgorithmStatus.Completed,
            Dictionary<string, string> extraConfig = null)
        {
            return Run(StudioStrategy, new Dictionary<string, string>(parameters), status, extraConfig);
        }

        private static AlgorithmRunnerResults Run(
            string algorithm,
            Dictionary<string, string> parameters,
            AlgorithmStatus status = AlgorithmStatus.Completed,
            Dictionary<string, string> extraConfig = null,
            string location = null)
        {
            Config.Reset();
            var config = new Dictionary<string, string>
            {
                ["parameters"] = JsonConvert.SerializeObject(parameters ?? new Dictionary<string, string>())
            };
            if (extraConfig != null)
            {
                foreach (var pair in extraConfig)
                {
                    config[pair.Key] = pair.Value;
                }
            }

            return AlgorithmRunner.RunLocalBacktest(
                algorithm,
                new Dictionary<string, string>(),
                Language.CSharp,
                status,
                returnLogs: true,
                algorithmLocation: location,
                customConfigurations: config);
        }

        private static string Log(AlgorithmRunnerResults results) => string.Join(Environment.NewLine, results.Logs);

        private static string RunLog(string algorithm) => File.ReadAllText(Path.Combine(
            TestContext.CurrentContext.TestDirectory, "regression", algorithm + ".csharp.log"));

        private static decimal ParseFillQuantity(string log)
        {
            var match = Regex.Match(log, @"Status: Filled Quantity: -?\d+ FillQuantity: (-?\d+) FillPrice:");
            Assert.IsTrue(match.Success, "no filled order in the log: " + log);
            return decimal.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        private static decimal ParseFillPrice(string log)
        {
            var match = Regex.Match(log, @"Status: Filled Quantity: -?\d+ FillQuantity: -?\d+ FillPrice: \$([\d.]+)");
            Assert.IsTrue(match.Success, "no filled order in the log: " + log);
            return decimal.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        public class StudioOverrideProbe : WLStrategyBase
        {
            public StudioOverrideProbe()
            {
                SubscriptionManager.SetDataManager(new DataManagerStub(this));
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
            }

            public void Apply() => ApplyStudioOverrides();
            public void RememberSpy(string ticker) => Spy = Securities.Values.Single(s => s.Symbol.Value == ticker);
            public Security Spy { get; private set; }

            public IReadOnlyList<string> Symbols => WLStudioSymbols;
            public DateTime? Start => WLStudioStartDate;
            public DateTime? End => WLStudioEndDate;
            public decimal? Cash => WLStudioCash;
            public decimal? MarginFactor => WLStudioMarginFactor;
            public WLSizeRule Rule => WLStudioSizeRule;
            public decimal? Commission => WLStudioCommission;
            public decimal? Slippage => WLStudioSlippage;
        }

        private sealed class AdmissionProbe : StudioOverrideProbe
        {
            protected override decimal? WLStudioAdmissionMarginFactor => 1m;
        }
    }
}
