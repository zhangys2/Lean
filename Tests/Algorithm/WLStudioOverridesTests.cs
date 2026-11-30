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
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using QuantConnect.Algorithm.CSharp.WLStyle;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Brokerages;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Data.UniverseSelection;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.Fills;
using QuantConnect.Orders.Slippage;
using QuantConnect.Securities;
using QuantConnect.Tests.Common.Securities;
using QuantConnect.Tests.Engine.DataFeeds;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
    [NonParallelizable]
    public class WLStudioOverridesTests
    {
        private const string Example = nameof(StudioSmaCrossWLStyle);
        private const string ProbeName = "QuantConnect.Tests.Algorithm.WLStudioOverridesTests+FixtureProbe";
        private const string NarrowWalkForwardName = "QuantConnect.Tests.Algorithm.WLStudioOverridesTests+NarrowWalkForwardProbe";

        // IBM has minute bars and a real SMA(10/30) crossover in 2013-10; QQQ has no
        // minute bars in this checkout, so the symbol-swap execution test uses IBM.
        private static readonly DateTime CrossStart = new(2013, 10, 1);
        private static readonly DateTime CrossEnd = new(2013, 10, 31);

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
            var control = AddSpy(new FixtureProbe());
            var probe = AddSpy(new FixtureProbe());
            probe.SetParameters(new Dictionary<string, string>());
            var before = (control.StartDate, control.EndDate, control.Portfolio.Cash);

            probe.Apply();

            Assert.AreEqual(before, (probe.StartDate, probe.EndDate, probe.Portfolio.Cash));
            Assert.AreEqual(1m, probe.Spy.BuyingPowerModel.GetLeverage(probe.Spy));
            Assert.IsEmpty(probe.Symbols);
            Assert.IsNull(probe.Rule);
            Assert.IsNull(probe.Commission);
        }

        [Test]
        public void ThirteenRegressionPinConstantsAreUnchanged()
        {
            // Execution pin: every one of the 13 algorithms is run with no parameters and its
            // realized OrderListHash must equal the declared constant, so a constant that
            // drifts from the run and a run that drifts from the constant both fail here.
            Assert.AreEqual(13, PinnedHashes.Count);
            foreach (var pair in PinnedHashes)
            {
                var type = typeof(SmaCrossWLStyle).Assembly.GetType(
                    "QuantConnect.Algorithm.CSharp." + pair.Key, throwOnError: true);
                var definition = (IRegressionAlgorithmDefinition)Activator.CreateInstance(type);
                Assert.AreEqual(pair.Value, definition.ExpectedStatistics["OrderListHash"],
                    $"declared pin for {pair.Key}");

                var results = Run(pair.Key, new Dictionary<string, string>(), AlgorithmStatus.Completed);
                Assert.AreEqual(pair.Value, results.Results.FinalStatistics["OrderListHash"],
                    $"executed pin for {pair.Key}");
            }
        }

        [Test]
        public void PresentKeysAreReadThroughGetParameterInAnyCulture()
        {
            var original = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
                var probe = AddSpy(new FixtureProbe());
                probe.SetParameters(new Dictionary<string, string>
                {
                    [WLStrategyBase.StudioStartDateKey] = "2013-10-08",
                    [WLStrategyBase.StudioEndDateKey] = "2013-10-10",
                    [WLStrategyBase.StudioCashKey] = "250000.50",
                    [WLStrategyBase.StudioMarginFactorKey] = "2.5",
                    [WLStrategyBase.StudioCommissionKey] = "1.25",
                    [WLStrategyBase.StudioSlippageKey] = "0.002"
                });
                probe.SetStartDate(2013, 10, 7);
                probe.SetEndDate(2013, 10, 11);

                probe.Apply();

                Assert.AreEqual(new DateTime(2013, 10, 8), probe.StartDate.Date);
                Assert.AreEqual(new DateTime(2013, 10, 10), probe.EndDate.Date);
                Assert.AreEqual(250000.50m, probe.Portfolio.CashBook[probe.AccountCurrency].Amount);
                Assert.AreEqual(2.5d, (double)probe.Spy.BuyingPowerModel.GetLeverage(probe.Spy), 1e-10);
                Assert.AreEqual(1.25m, probe.Commission);
                Assert.AreEqual(0.002m, probe.Slippage);
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        [Test]
        public void MultiCurrencyCashOverrideReplacesAccountCurrencyBalance()
        {
            var probe = new FixtureProbe();
            probe.SetAccountCurrency("USD", 60m);
            probe.Portfolio.CashBook.Add("CAD", 40m, 1m);
            Assert.AreEqual(100m, probe.Portfolio.Cash, "the aggregate equals the requested override");
            Assert.AreEqual(60m, probe.Portfolio.CashBook[probe.AccountCurrency].Amount);
            probe.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioCashKey] = "100" });

            probe.Apply();

            Assert.AreEqual(100m, probe.Portfolio.CashBook[probe.AccountCurrency].Amount);
            Assert.AreEqual(140m, probe.Portfolio.Cash);
        }

        [TestCaseSource(nameof(InvalidValues))]
        public void InvalidValuesFailFast(string key, string value, string secondKey, string secondValue)
        {
            var probe = AddSpy(new FixtureProbe());
            var parameters = new Dictionary<string, string> { [key] = value };
            if (secondKey != null)
            {
                parameters[secondKey] = secondValue;
            }
            probe.SetParameters(parameters);

            var exception = Assert.Catch<ArgumentException>(() => probe.Apply());
            var expectedKey = secondKey == null && key == WLStrategyBase.StudioSizerAmountKey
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
        public void ExistingStrategyRejectsSymbolOverrideAtPostInitialize()
        {
            var results = Run(nameof(SmaCrossWLStyle), new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSymbolsKey] = "QQQ"
            }, AlgorithmStatus.Running, startDate: CrossStart, endDate: CrossEnd);

            StringAssert.Contains("cannot be initialized", Log(results));
            Assert.IsFalse(File.Exists(OrderEventPath(nameof(SmaCrossWLStyle))),
                "no subscription or order may exist before rejection");
        }

        [Test]
        public void OptInStrategyFillsRealCrossoverOnOverriddenSymbol()
        {
            var baseline = Run(Example, new Dictionary<string, string>(), startDate: CrossStart, endDate: CrossEnd);
            var baselineFill = Fills(Example).First(fill => fill.Status == "filled");
            var results = Run(Example, new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSymbolsKey] = "IBM"
            }, startDate: CrossStart, endDate: CrossEnd);
            var instance = (StudioSmaCrossWLStyle)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;
            var fill = Fills(Example).First(row => row.Status == "filled");

            CollectionAssert.AreEqual(new[] { "IBM" }, instance.SubscribedSymbols.Select(s => s.Value).ToList());
            Assert.IsFalse(instance.SubscribedSymbols.Any(s => s.Value == "SPY"));
            Assert.AreEqual("IBM", fill.Symbol);
            Assert.AreEqual(1380900480d, fill.Time, 1d, "the fill must come from the real 2013-10 crossover");
            Assert.AreEqual(1m, fill.Quantity);
            Assert.AreEqual((double)137.670576836m, (double)fill.Price, 1e-8);
            Assert.AreEqual("SPY", baselineFill.Symbol);
            Assert.AreNotEqual(baseline.Results.FinalStatistics["OrderListHash"], results.Results.FinalStatistics["OrderListHash"]);
        }

        [Test]
        public void NoCrossoverWindowDoesNotTrade()
        {
            var results = Run(Example, new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSymbolsKey] = "AAPL"
            }, startDate: new DateTime(2013, 1, 1), endDate: new DateTime(2013, 12, 31));

            Assert.AreEqual(AlgorithmStatus.Completed, results.AlgorithmManager.State);
            Assert.IsEmpty(Fills(Example).Where(row => row.Status == "filled").ToList());
        }

        [Test]
        public void SizerAmountChangesFilledQuantityWithModeFixed()
        {
            var one = RunProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSizerKey] = "Quantity",
                [WLStrategyBase.StudioSizerAmountKey] = "1"
            });
            var oneFill = Fills(ProbeName).First(row => row.Status == "filled");
            var two = RunProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSizerKey] = "Quantity",
                [WLStrategyBase.StudioSizerAmountKey] = "2"
            });
            var twoFill = Fills(ProbeName).First(row => row.Status == "filled");

            Assert.AreEqual(1m, oneFill.Quantity);
            Assert.AreEqual(2m, twoFill.Quantity);
            Assert.AreNotEqual(one.Results.FinalStatistics["OrderListHash"], two.Results.FinalStatistics["OrderListHash"]);
        }

        [Test]
        public void AllFourSizerModesHaveDistinctExactQuantities()
        {
            var observed = new Dictionary<string, decimal>();
            var expected = new Dictionary<string, decimal>();
            foreach (var mode in new[] { "Quantity", "FixedValue", "PercentEquity", "MaxRiskPercent" })
            {
                var amount = mode == "Quantity" ? "2" : mode == "FixedValue" ? "10000" : "2";
                RunProbe(new Dictionary<string, string>
                {
                    [WLStrategyBase.StudioSizerKey] = mode,
                    [WLStrategyBase.StudioSizerAmountKey] = amount
                });
                var fill = Fills(ProbeName).First(row => row.Status == "filled");
                var instance = (FixtureProbe)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;
                observed[mode] = fill.Quantity;
                expected[mode] = mode switch
                {
                    "Quantity" => 2m,
                    "FixedValue" => Math.Floor(10000m / instance.LastBasis),
                    "PercentEquity" => Math.Floor(100000m * 0.02m / instance.LastBasis),
                    _ => Math.Floor(100000m * 0.02m / (instance.LastBasis * 0.05m))
                };
            }

            Assert.AreEqual(4, observed.Values.Distinct().Count());
            foreach (var pair in expected)
            {
                Assert.AreEqual(pair.Value, observed[pair.Key], $"{pair.Key} sizing (exact share count)");
            }
        }

        [Test]
        public void StartDateOverrideMovesFirstFillAndLastBar()
        {
            Run(Example, new Dictionary<string, string>(), startDate: CrossStart, endDate: CrossEnd);
            var baseline = Fills(Example).First(row => row.Status == "filled");
            var results = RunProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioStartDateKey] = "2013-10-09"
            }, start: CrossStart, end: CrossEnd);
            var probe = (FixtureProbe)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;
            var fill = Fills(ProbeName).First(row => row.Status == "filled");

            Assert.AreEqual(CrossEnd, probe.LastBarTime.Date);
            Assert.GreaterOrEqual(FromUnix(fill.Time).Date, new DateTime(2013, 10, 9));
            Assert.Greater(fill.Time, baseline.Time);
            Assert.AreEqual(AlgorithmStatus.Completed, results.AlgorithmManager.State);
        }

        [Test]
        public void EndDateOverrideKeepsLastBarInsideShortenedWindow()
        {
            var baseline = Run(Example, new Dictionary<string, string>(), startDate: CrossStart, endDate: CrossEnd);
            RunProbe(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioEndDateKey] = "2013-10-08"
            }, start: CrossStart, end: CrossEnd);
            var probe = (FixtureProbe)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;

            Assert.LessOrEqual(probe.LastBarTime, new DateTime(2013, 10, 9));
            Assert.IsTrue(Fills(ProbeName).Where(row => row.Status == "filled")
                .All(row => FromUnix(row.Time) <= new DateTime(2013, 10, 9)));
            Assert.AreNotEqual(
                baseline.Results.FinalStatistics["OrderListHash"],
                Run(Example, new Dictionary<string, string>
                {
                    [WLStrategyBase.StudioEndDateKey] = "2013-10-08"
                }, startDate: CrossStart, endDate: CrossEnd).Results.FinalStatistics["OrderListHash"]);
        }

        [Test]
        public void EngineOutOfSampleCutoffRemainsAuthoritative()
        {
            var cap = new Dictionary<string, string> { ["out-of-sample-max-end-date"] = "20131008" };
            var capped = Run(Example, new Dictionary<string, string>(), startDate: CrossStart, endDate: CrossEnd, extraConfig: cap);
            Assert.AreEqual(AlgorithmStatus.Completed, capped.AlgorithmManager.State);

            var rejected = Run(Example, new Dictionary<string, string>
            {
                [WLStrategyBase.StudioEndDateKey] = "2013-10-11"
            }, AlgorithmStatus.Running, CrossStart, CrossEnd, cap);
            StringAssert.Contains(WLStrategyBase.StudioEndDateKey, Log(rejected));
            StringAssert.Contains("2013-10-08", Log(rejected));
        }

        [Test]
        public void JobWindowLowerBoundRejectsEarlierStudioStart()
        {
            var results = Run(Example, new Dictionary<string, string>
            {
                [WLStrategyBase.StudioStartDateKey] = "2013-10-07"
            }, AlgorithmStatus.Running, new DateTime(2013, 10, 9), new DateTime(2013, 10, 11));

            StringAssert.Contains(WLStrategyBase.StudioStartDateKey, Log(results));
            StringAssert.Contains("lower bound", Log(results));
        }

        [Test]
        public void WalkForwardWindowLowerBoundRejectsEarlierStudioStart()
        {
            var parameters = new Dictionary<string, string>
            {
                ["wl-wf-start"] = "20131009",
                ["wl-wf-end"] = "20131012",
                [WLStrategyBase.StudioStartDateKey] = "2013-10-07"
            };
            var results = RunProbe(parameters, AlgorithmStatus.Running, useWalkForward: true);

            StringAssert.Contains("lower bound", Log(results));
        }

        [Test]
        public void WalkForwardEndPastOutOfSampleCapFailsInitialization()
        {
            var results = Run(
                ProbeName,
                new Dictionary<string, string>
                {
                    ["wl-wf-start"] = "20131009",
                    ["wl-wf-end"] = "20131012"
                },
                AlgorithmStatus.Running,
                CrossStart,
                CrossEnd,
                extraConfig: new Dictionary<string, string>
                {
                    ["wl-test-walk-forward"] = "true",
                    ["out-of-sample-max-end-date"] = "20131008"
                },
                algorithmLocation: "QuantConnect.Tests.dll");

            StringAssert.Contains("wl-wf-end", Log(results));
            StringAssert.Contains("2013-10-08", Log(results));
        }

        [TestCase("10/09/2013")]
        [TestCase("2013-10-09")]
        [TestCase("2013.10.09")]
        public void WalkForwardDatesRejectNonCanonicalForms(string endText)
        {
            var probe = new WalkForwardDateProbe();
            probe.SetParameters(new Dictionary<string, string>
            {
                ["wl-wf-start"] = "20130101",
                ["wl-wf-end"] = endText
            });

            Assert.Throws<InvalidOperationException>(() => probe.Initialize());
        }

        [Test]
        public void WalkForwardDatesRejectSurroundingWhitespace()
        {
            foreach (var padded in new[] { " 20131009", "20131009 " })
            {
                var probe = new WalkForwardDateProbe();
                probe.SetParameters(new Dictionary<string, string>
                {
                    ["wl-wf-start"] = padded,
                    ["wl-wf-end"] = "20131012"
                });

                Assert.Throws<InvalidOperationException>(() => probe.Initialize(), $"padded start '{padded}'");
            }
        }

        [Test]
        public void WalkForwardChildWindowSurvivesBroaderJobPeriod()
        {
            var results = RunProbe(
                new Dictionary<string, string>(),
                start: new DateTime(2013, 10, 1),
                end: new DateTime(2013, 10, 31),
                useWalkForward: true);
            var probe = (FixtureProbe)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;

            Assert.AreEqual(AlgorithmStatus.Completed, results.AlgorithmManager.State);
            Assert.AreEqual(new DateTime(2013, 10, 9), probe.StartDate.Date);
            Assert.AreEqual(new DateTime(2013, 10, 11), probe.EndDate.Date);
            Assert.LessOrEqual(probe.LastBarTime, new DateTime(2013, 10, 12));
        }

        [Test]
        public void StudioEndDateCannotWidenWalkForwardChild()
        {
            var results = RunProbe(
                new Dictionary<string, string>
                {
                    [WLStrategyBase.StudioEndDateKey] = "2013-10-20"
                },
                AlgorithmStatus.Running,
                new DateTime(2013, 10, 1),
                new DateTime(2013, 10, 31),
                useWalkForward: true);

            StringAssert.Contains(WLStrategyBase.StudioEndDateKey, Log(results));
        }

        [Test]
        public void PlainP4WalkForwardChildSurvivesBroaderJobPeriod()
        {
            var results = Run(
                nameof(WLPhase4OptimizerRegressionAlgorithm),
                new Dictionary<string, string>
                {
                    ["wl-wf-start"] = "20131009",
                    ["wl-wf-end"] = "20131012"
                },
                AlgorithmStatus.Completed,
                new DateTime(2013, 10, 1),
                new DateTime(2013, 10, 31));
            var probe = AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;

            Assert.AreEqual(new DateTime(2013, 10, 9), probe.StartDate.Date);
            Assert.AreEqual(new DateTime(2013, 10, 11), probe.EndDate.Date);
        }

        [Test]
        public void JsonNullParameterFailsFastAtJobLevel()
        {
            Config.Reset();
            DeleteOrderEvents(ProbeName);
            var results = AlgorithmRunner.RunLocalBacktest(
                ProbeName,
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Running,
                returnLogs: true,
                algorithmLocation: "QuantConnect.Tests.dll",
                customConfigurations: new Dictionary<string, string> { ["parameters"] = "{\"wl-cash\": null}" });

            StringAssert.Contains("Parameter 'wl-cash' is present but has no value", Log(results));
        }

        [Test]
        public void CommissionIsChargedInAccountCurrency()
        {
            var probe = new FixtureProbe();
            probe.SetAccountCurrency("CAD", 100000m);
            AddSpy(probe);
            probe.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioCommissionKey] = "1.25" });
            probe.Apply();

            var fee = probe.Spy.FeeModel.GetOrderFee(
                new OrderFeeParameters(probe.Spy, new MarketOrder(probe.Spy.Symbol, 1m, DateTime.UtcNow)));
            Assert.AreEqual(1.25m, fee.Amount);
            Assert.AreEqual("CAD", fee.Currency);
        }

        [Test]
        public void CommissionChangesBookedFeeOnRealFill()
        {
            var baseline = RunProbe(new Dictionary<string, string>());
            var baselineFee = Fills(ProbeName).First(row => row.Status == "filled").Fee;
            var commissioned = RunProbe(new Dictionary<string, string> { [WLStrategyBase.StudioCommissionKey] = "1.25" });
            var fill = Fills(ProbeName).First(row => row.Status == "filled");

            Assert.AreEqual(1.25m, fill.Fee);
            Assert.AreEqual(probeCurrency(), fill.FeeCurrency);
            Assert.AreNotEqual(baselineFee, fill.Fee);
            Assert.AreEqual(AlgorithmStatus.Completed, commissioned.AlgorithmManager.State);
        }

        [Test]
        public void SlippageChangesExactFillPrice()
        {
            RunProbe(new Dictionary<string, string>());
            var baseline = Fills(ProbeName).First(row => row.Status == "filled").Price;
            RunProbe(new Dictionary<string, string> { [WLStrategyBase.StudioSlippageKey] = "0.01" });
            var fill = Fills(ProbeName).First(row => row.Status == "filled");

            Assert.AreEqual((double)(baseline * 1.01m), (double)fill.Price, 0.0001);
            Assert.AreEqual("USD", fill.FeeCurrency);
        }

        [Test]
        public void CashOverrideChangesStartEquityAndOrderListHash()
        {
            var sizer = new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSizerKey] = "PercentEquity",
                [WLStrategyBase.StudioSizerAmountKey] = "1"
            };
            var baseline = RunProbe(sizer);
            var baselineQuantity = Fills(ProbeName).First(row => row.Status == "filled").Quantity;
            var parameters = new Dictionary<string, string>(sizer) { [WLStrategyBase.StudioCashKey] = "200000" };
            var results = RunProbe(parameters);
            var fill = Fills(ProbeName).First(row => row.Status == "filled");

            StringAssert.Contains("200000", results.Results.FinalStatistics["Start Equity"]);
            Assert.Greater(fill.Quantity, baselineQuantity);
            Assert.AreNotEqual(baseline.Results.FinalStatistics["OrderListHash"], results.Results.FinalStatistics["OrderListHash"]);
        }

        [Test]
        public void MarginOverrideCompletesRunAndFillsOtherwiseRejectedOrder()
        {
            var sizer = new Dictionary<string, string>
            {
                [WLStrategyBase.StudioSizerKey] = "FixedValue",
                [WLStrategyBase.StudioSizerAmountKey] = "150000"
            };
            var unlevered = RunProbe(new Dictionary<string, string>(sizer) { [WLStrategyBase.StudioMarginFactorKey] = "1" });
            Assert.AreEqual(AlgorithmStatus.Completed, unlevered.AlgorithmManager.State);
            Assert.IsEmpty(Fills(ProbeName).Where(row => row.Status == "filled").ToList());

            var levered = RunProbe(new Dictionary<string, string>(sizer) { [WLStrategyBase.StudioMarginFactorKey] = "2" });
            var fill = Fills(ProbeName).First(row => row.Status == "filled");
            Assert.AreEqual(AlgorithmStatus.Completed, levered.AlgorithmManager.State);
            Assert.AreEqual("SPY", fill.Symbol);
            Assert.Greater(fill.Quantity, 0m);
            var live = (FixtureProbe)AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;
            Assert.AreEqual(2d, (double)live.Executions.Single().Leverage, 1e-10,
                "the override leverage is in effect on the fill");
        }

        [Test]
        public void CashAccountRejectsMarginFactorAboveOne()
        {
            var results = Run(ProbeName, new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2"
            }, AlgorithmStatus.Running, algorithmLocation: "QuantConnect.Tests.dll", cashAccount: true);

            StringAssert.Contains(WLStrategyBase.StudioMarginFactorKey, Log(results));
            StringAssert.Contains("margin account", Log(results));
        }

        [Test]
        public void MarginFactorRejectsUnsupportedBuyingPowerModelAndStandaloneAdmission()
        {
            var unsupported = AddSpy(new FixtureProbe());
            unsupported.Spy.SetBuyingPowerModel(new PatternDayTradingMarginModel(1m, 1m));
            unsupported.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioMarginFactorKey] = "2" });
            StringAssert.Contains("not supported", Assert.Throws<InvalidOperationException>(() => unsupported.Apply()).Message);

            var standalone = new StandaloneAdmissionProbe();
            AddSpy(standalone);
            standalone.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioMarginFactorKey] = "2" });
            StringAssert.Contains("standalone", Assert.Throws<InvalidOperationException>(() => standalone.Apply()).Message);
        }

        [Test]
        public void BaseManagedAdmissionFollowsMarginOverride()
        {
            var probe = new FixtureProbe { EnableTransactions = true };
            probe.SetBrokerageModel(QuantConnect.Brokerages.BrokerageName.Default, AccountType.Margin);
            AddSpy(probe);
            probe.Spy.SetBuyingPowerModel(new SecurityMarginModel(1m));
            probe.Enable();
            probe.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioMarginFactorKey] = "3" });

            probe.Apply();

            var options = (WLTransactionOptions)typeof(WLStrategyBase)
                .GetField("_wlOptions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .GetValue(probe);
            Assert.AreEqual(3m, options.PortfolioRules.MarginFactor);
            Assert.AreEqual(3d, (double)probe.Spy.BuyingPowerModel.GetLeverage(probe.Spy), 1e-10);
        }

        [Test]
        public void DuplicateAndRemovalOnlySecurityCallbacksAreSafe()
        {
            var probe = AddSpy(new FixtureProbe());
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2",
                [WLStrategyBase.StudioCommissionKey] = "1.25"
            });
            probe.Apply();

            Assert.DoesNotThrow(() => probe.OnSecuritiesChanged(SecurityChanges.Create(
                new[] { probe.Spy }, Array.Empty<Security>(), Array.Empty<Security>(), Array.Empty<Security>())));
            var removed = AddSpy(new FixtureProbe(), "AAPL").Spy;
            Assert.DoesNotThrow(() => probe.OnSecuritiesChanged(SecurityChanges.Create(
                Array.Empty<Security>(), new[] { removed }, Array.Empty<Security>(), Array.Empty<Security>())));
            Assert.AreEqual(2d, (double)probe.Spy.BuyingPowerModel.GetLeverage(probe.Spy), 1e-10);
        }

        [Test]
        public void LateSecurityReceivesStudioModels()
        {
            var probe = AddSpy(new FixtureProbe());
            probe.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioCommissionKey] = "1.25" });
            probe.Apply();
            var late = AddSpy(new FixtureProbe(), "AAPL").Spy;

            probe.OnSecuritiesChanged(SecurityChanges.Create(
                new[] { late }, Array.Empty<Security>(), Array.Empty<Security>(), Array.Empty<Security>()));

            var fee = late.FeeModel.GetOrderFee(
                new OrderFeeParameters(late, new MarketOrder(late.Symbol, 1m, DateTime.UtcNow)));
            Assert.AreEqual(1.25m, fee.Amount);
            Assert.AreEqual(probe.AccountCurrency, fee.Currency);
        }

        [Test]
        public void ReinitializedSecurityReceivesStudioModelsAgain()
        {
            var probe = AddSpy(new FixtureProbe());
            var spy = probe.Spy;
            var nativeFee = spy.FeeModel;
            var nativeSlippage = spy.SlippageModel;
            var nativeFill = spy.FillModel;
            var nativeBuyingPower = spy.BuyingPowerModel;
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2",
                [WLStrategyBase.StudioCommissionKey] = "1.25",
                [WLStrategyBase.StudioSlippageKey] = "0.01"
            });
            probe.Apply();

            // Install both adapter wrappers the way the first PlaceTrade call does.
            Invoke(typeof(WLStrategyBase), probe, "GetFillModel", spy.Symbol);
            Invoke(typeof(WLStrategyBase), probe, "EnsureWlFillModel", spy.Symbol);
            Assert.AreEqual("WLTransactionFillModel", spy.FillModel.GetType().Name);

            // Universe removal, then the initializer replaces the models on the same instance.
            probe.OnSecuritiesChanged(SecurityChanges.Create(
                Array.Empty<Security>(), new[] { spy }, Array.Empty<Security>(), Array.Empty<Security>()));
            spy.Reset();
            spy.FeeModel = nativeFee;
            spy.SlippageModel = nativeSlippage;
            spy.FillModel = nativeFill;
            spy.BuyingPowerModel = nativeBuyingPower;
            spy.SetLeverage(1m);

            probe.OnSecuritiesChanged(SecurityChanges.Create(
                new[] { spy }, Array.Empty<Security>(), Array.Empty<Security>(), Array.Empty<Security>()));

            Assert.AreEqual(2d, (double)spy.BuyingPowerModel.GetLeverage(spy), 1e-10, "leverage must be reapplied");
            var fee = spy.FeeModel.GetOrderFee(
                new OrderFeeParameters(spy, new MarketOrder(spy.Symbol, 1m, DateTime.UtcNow)));
            Assert.AreEqual(1.25m, fee.Amount, "commission must be reapplied");
            Assert.IsInstanceOf<ConstantSlippageModel>(spy.SlippageModel, "slippage must be reapplied");
            Assert.AreEqual("WLTransactionFillModel", spy.FillModel.GetType().Name,
                "the adapter fill wrappers must be reinstalled around the new native fill model");
        }

        [Test]
        public void NullMarginFactorInStandaloneAdmissionContradictsOverride()
        {
            var probe = AddSpy(new NullFactorAdmissionProbe());
            probe.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioMarginFactorKey] = "2" });

            var exception = Assert.Throws<InvalidOperationException>(() => probe.Apply());

            StringAssert.Contains("standalone", exception.Message);
            StringAssert.Contains("1", exception.Message, "a null OverlayFactor means 1");
        }

        [Test]
        public void BaseTypeStandaloneAdmissionContradictsOverride()
        {
            var probe = AddSpy(new DerivedAdmissionProbe());
            probe.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioMarginFactorKey] = "2" });

            var exception = Assert.Throws<InvalidOperationException>(() => probe.Apply());

            StringAssert.Contains("standalone", exception.Message,
                "a private admission field on a base type must be found too");
        }

        [Test]
        public void WriteOnlyAdmissionPropertiesAreNeverRead()
        {
            var probe = AddSpy(new WriteOnlyAdmissionProbe());
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2",
                [WLStrategyBase.StudioCommissionKey] = "1.25"
            });

            Assert.DoesNotThrow(() => probe.Apply());
            Assert.IsFalse(WriteOnlyAdmissionProbe.WriteOnlyTouched,
                "a write-only property or indexer must never be read or written by the scan");
            var fee = probe.Spy.FeeModel.GetOrderFee(
                new OrderFeeParameters(probe.Spy, new MarketOrder(probe.Spy.Symbol, 1m, DateTime.UtcNow)));
            Assert.AreEqual(1.25m, fee.Amount);
        }

        [Test]
        public void ThrowingAdmissionGetterFailsClosed()
        {
            var probe = AddSpy(new UnreadableAdmissionProbe());
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2"
            });

            var exception = Assert.Throws<InvalidOperationException>(() => probe.Apply());

            StringAssert.Contains("GuardedAdmission", exception.Message,
                "an unreadable admission member must fail setup, not pass as 'no book'");
            Assert.IsFalse(UnreadableAdmissionProbe.WriteOnlyTouched,
                "a write-only property or indexer must never be read or written by the scan");
        }

        [Test]
        public void RealRemoveAndAddEquityInSameStepReappliesAllStudioModels()
        {
            var probe = AddSpy(new FixtureProbe());
            var nativeFee = probe.Spy.FeeModel;
            var nativeSlippage = probe.Spy.SlippageModel;
            var nativeFill = probe.Spy.FillModel;
            var nativeBuyingPower = probe.Spy.BuyingPowerModel;
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2",
                [WLStrategyBase.StudioCommissionKey] = "1.25",
                [WLStrategyBase.StudioSlippageKey] = "0.01"
            });
            probe.Apply();
            var spy = probe.Spy;
            Invoke(typeof(WLStrategyBase), probe, "GetFillModel", spy.Symbol);
            Invoke(typeof(WLStrategyBase), probe, "EnsureWlFillModel", spy.Symbol);

            // The public engine APIs reset and reinitialize the same instance synchronously;
            // Lean reports no removal, so only model identity can detect this path.
            Assert.IsTrue(probe.RemoveSecurity(spy.Symbol));
            var reAdded = probe.AddEquity("SPY", Resolution.Daily, leverage: 1m);
            Assert.AreSame(spy, reAdded, "the engine reuses the security instance");
            // In a full engine run the brokerage initializer replaces the models here. The
            // unit fixture has no brokerage initializer on the data-feed side, so model the
            // same observable state; the public RemoveSecurity/AddEquity calls are real.
            spy.SetFeeModel(nativeFee);
            spy.SetSlippageModel(nativeSlippage);
            spy.SetFillModel(nativeFill);
            spy.SetBuyingPowerModel(nativeBuyingPower);
            spy.SetLeverage(1m);

            // Order entry runs before any fill: this is where the adapter repairs the override.
            Invoke(typeof(WLStrategyBase), probe, "GetFillModel", spy.Symbol);
            Invoke(typeof(WLStrategyBase), probe, "EnsureWlFillModel", spy.Symbol);

            Assert.AreEqual(2d, (double)spy.BuyingPowerModel.GetLeverage(spy), 1e-10, "leverage must be reapplied");
            var fee = spy.FeeModel.GetOrderFee(
                new OrderFeeParameters(spy, new MarketOrder(spy.Symbol, 1m, DateTime.UtcNow)));
            Assert.AreEqual(1.25m, fee.Amount, "commission must be reapplied");
            Assert.IsInstanceOf<ConstantSlippageModel>(spy.SlippageModel, "slippage must be reapplied");
            Assert.AreEqual("WLTransactionFillModel", spy.FillModel.GetType().Name,
                "the adapter fill wrappers must be reinstalled once around the new native fill model");
            Assert.AreEqual(2, FillWrapperDepth(spy.FillModel), "wrappers must not accumulate");
        }

        [Test]
        public void SameStepReAddRestoresStudioModelsBeforeAnyOrder()
        {
            var probe = AddSpy(new FixtureProbe());
            var spy = probe.Spy;
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2",
                [WLStrategyBase.StudioCommissionKey] = "1.25",
                [WLStrategyBase.StudioSlippageKey] = "0.01"
            });
            probe.Apply();
            Invoke(typeof(WLStrategyBase), probe, "GetFillModel", spy.Symbol);
            Invoke(typeof(WLStrategyBase), probe, "EnsureWlFillModel", spy.Symbol);
            Assert.AreEqual(2, FillWrapperDepth(spy.FillModel));

            // Same-step re-add through the public engine APIs, then the real brokerage
            // initializer the engine re-runs on that path. The initializer itself sets the
            // brokerage leverage, so no separate reset is needed or allowed here.
            Assert.IsTrue(probe.RemoveSecurity(spy.Symbol));
            Assert.AreSame(spy, probe.AddEquity("SPY", Resolution.Daily, leverage: 1m));
            probe.SecurityInitializer.Initialize(spy);

            // No order and no fill-model call yet: the studio models must already be back.
            Assert.AreEqual(2d, (double)spy.BuyingPowerModel.GetLeverage(spy), 1e-10,
                "leverage must be repaired at the re-add");
            var fee = spy.FeeModel.GetOrderFee(
                new OrderFeeParameters(spy, new MarketOrder(spy.Symbol, 1m, DateTime.UtcNow)));
            Assert.AreEqual(1.25m, fee.Amount, "commission must be repaired at the re-add");
            Assert.IsInstanceOf<ConstantSlippageModel>(spy.SlippageModel,
                "slippage must be repaired at the re-add");
            Assert.AreEqual(2, FillWrapperDepth(spy.FillModel),
                "the wrappers must be reinstalled once at the re-add");
        }

        [Test]
        public void WlAdmissionRejectLeavesStudioModelsInPlace()
        {
            var probe = new StudioAdmissionProbe();
            probe.InitializeAlgorithm(new WLPortfolioRules(StartingCapital: 0m, MarginFactor: 1m));
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2",
                [WLStrategyBase.StudioCommissionKey] = "1.25",
                [WLStrategyBase.StudioSlippageKey] = "0.01"
            });
            probe.Apply();
            var spy = probe.Spy;

            Assert.IsTrue(probe.RemoveSecurity(spy.Symbol));
            Assert.AreSame(spy, probe.AddEquity("SPY", Resolution.Minute, leverage: 1m));
            probe.SecurityInitializer.Initialize(spy);

            probe.SetNextIntent(new WLTradeIntent(
                WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m, Tag: "rejected"));
            probe.OnBars(StudioAdmissionProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 31, 0), 100m));
            probe.OpeningBars(StudioAdmissionProbe.Bar(spy, new DateTime(2013, 10, 7, 9, 32, 0), 100m));

            Assert.AreEqual(WLIntentStatus.Nsf, probe.Intent(1).Status, "the entry must be rejected");
            Assert.AreEqual(0, probe.OrdersCount, "a rejected admission submits nothing");
            Assert.AreEqual(2d, (double)spy.BuyingPowerModel.GetLeverage(spy), 1e-10,
                "a WL admission reject must not be the first thing that repairs leverage");
            var fee = spy.FeeModel.GetOrderFee(
                new OrderFeeParameters(spy, new MarketOrder(spy.Symbol, 1m, DateTime.UtcNow)));
            Assert.AreEqual(1.25m, fee.Amount,
                "a WL admission reject must leave the studio commission in place");
            Assert.IsInstanceOf<ConstantSlippageModel>(spy.SlippageModel,
                "a WL admission reject must leave the studio slippage in place");
        }

        [Test]
        public void LeverageProbeFollowsTheExchangesPublishedHours()
        {
            var probe = AddSpy(new FixtureProbe());
            var spy = probe.Spy;
            spy.Exchange = new SecurityExchange(ShortSessionHours());
            var model = new RecordingMarginModel(1m);
            spy.SetBuyingPowerModel(model);
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2"
            });

            Assert.DoesNotThrow(() => probe.Apply());

            Assert.IsTrue(model.SawOpen, "an open session must be sampled");
            Assert.IsTrue(model.SawClosed, "a closed session must be sampled");
            var open = TimeSpan.FromHours(9).Add(TimeSpan.FromMinutes(30));
            var close = TimeSpan.FromHours(10);
            Assert.IsTrue(model.OpenTimes.All(time => time.TimeOfDay >= open && time.TimeOfDay < close),
                "the open sample must fall inside the exchange's published regular session");
            Assert.IsTrue(model.ClosedTimes.All(time => !spy.Exchange.Hours.IsOpen(time, false)),
                "the closed sample must be outside the exchange's published regular session");
            Assert.AreEqual(2m, spy.BuyingPowerModel.GetLeverage(spy));
        }

        [Test]
        public void RemovalWithoutResetKeepsStudioModelsAndDoesNotStackWrappers()
        {
            var probe = AddSpy(new FixtureProbe());
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioCommissionKey] = "1.25",
                [WLStrategyBase.StudioSlippageKey] = "0.01"
            });
            probe.Apply();
            var spy = probe.Spy;
            var configuredFee = spy.FeeModel;
            var configuredSlippage = spy.SlippageModel;
            var nativeFill = spy.FillModel;
            Invoke(typeof(WLStrategyBase), probe, "GetFillModel", spy.Symbol);
            Invoke(typeof(WLStrategyBase), probe, "EnsureWlFillModel", spy.Symbol);
            var wrapped = spy.FillModel;

            // Another universe still owns the symbol: Lean reports a removal but does not
            // reset the security, so its models are still ours.
            for (var round = 0; round < 3; round++)
            {
                probe.OnSecuritiesChanged(SecurityChanges.Create(
                    Array.Empty<Security>(), new[] { spy }, Array.Empty<Security>(), Array.Empty<Security>()));
                probe.OnSecuritiesChanged(SecurityChanges.Create(
                    new[] { spy }, Array.Empty<Security>(), Array.Empty<Security>(), Array.Empty<Security>()));

                Assert.AreSame(configuredFee, spy.FeeModel, "no reset means no reapplication");
                Assert.AreSame(configuredSlippage, spy.SlippageModel);
                Assert.AreSame(wrapped, spy.FillModel, "no wrapper may be stacked on a still-configured security");
                Assert.AreEqual(2, FillWrapperDepth(spy.FillModel));
            }

            // Finish with the public removal/add APIs: a real reinitialization must also
            // end with exactly one of each wrapper, not a deeper chain.
            Assert.IsTrue(probe.RemoveSecurity(spy.Symbol));
            probe.AddEquity("SPY", Resolution.Daily, leverage: 1m);
            spy.SetFillModel(nativeFill);
            Invoke(typeof(WLStrategyBase), probe, "GetFillModel", spy.Symbol);
            Invoke(typeof(WLStrategyBase), probe, "EnsureWlFillModel", spy.Symbol);
            Assert.AreEqual(2, FillWrapperDepth(spy.FillModel));
        }

        [Test]
        public void AddWithoutRemovalCallbackAndLateCustomSecurityReceiveStudioModels()
        {
            var probe = AddSpy(new FixtureProbe());
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioCommissionKey] = "1.25",
                [WLStrategyBase.StudioSlippageKey] = "0.01"
            });
            probe.Apply();

            // A security first seen after Initialize arrives as an addition with no prior
            // removal; a custom (SecurityType.Base) security is hidden from the user callback.
            var custom = probe.AddData<CustomData>(
                Symbol.Create("StudioCustom", SecurityType.Base, Market.USA), Resolution.Daily);
            Assert.AreEqual(SecurityType.Base, custom.Type);
            var changes = SecurityChanges.Create(
                new[] { custom }, Array.Empty<Security>(), Array.Empty<Security>(), Array.Empty<Security>());
            // Lean sets both filters for the user callback; the adapter must read past them.
            changes.FilterCustomSecurities = true;
            changes.FilterInternalSecurities = true;
            probe.OnSecuritiesChanged(changes);

            var fee = custom.FeeModel.GetOrderFee(
                new OrderFeeParameters(custom, new MarketOrder(custom.Symbol, 1m, DateTime.UtcNow)));
            Assert.AreEqual(1.25m, fee.Amount, "the unfiltered callback must reach a late custom security");
            Assert.IsInstanceOf<ConstantSlippageModel>(custom.SlippageModel);
        }

        [Test]
        public void SlippageUsesTheFilledBarsOpenWhenTheCacheHoldsADifferentBar()
        {
            var probe = AddSpy(new FixtureProbe());
            probe.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioSlippageKey] = "0.01" });
            probe.Apply();
            var spy = probe.Spy;

            // A later QuoteBar becomes GetLastData(), but the adapter fills the earlier TradeBar.
            var fillBar = new TradeBar(new DateTime(2013, 10, 9, 9, 30, 0), spy.Symbol, 100m,
                112m, 98m, 110m, 1000m, Time.OneMinute);
            spy.SetMarketPrice(fillBar);
            // A later trade tick becomes GetLastData(), but the adapter fills the TradeBar.
            spy.SetMarketPrice(new Tick(new DateTime(2013, 10, 9, 9, 31, 0), spy.Symbol, "", "EX", 1m, 105m));

            var wrapper = Invoke(typeof(WLStrategyBase), probe, "GetFillModel", spy.Symbol);
            var method = wrapper.GetType().GetMethod("FillMarketAtOpen", BindingFlags.Instance | BindingFlags.NonPublic);
            var fill = (OrderEvent)method.Invoke(wrapper, new object[] { spy, new MarketOrder(spy.Symbol, 1m, DateTime.UtcNow) });

            Assert.AreEqual(101m, fill.FillPrice,
                "the fill must reference the filled TradeBar's open, not the cached quote or the bar close");
            Assert.AreNotEqual(111.1m, fill.FillPrice, "close * 1.01 must not be the fill price");
        }

        [Test]
        public void TransactionSlippageUsesTheFilledBarsOpenWhenTheCacheHoldsADifferentBar()
        {
            var probe = new FixtureProbe { EnableTransactions = true };
            probe.SetupUnitDataManager();
            probe.AddEquity("SPY", Resolution.Daily, leverage: 1m);
            probe.RememberSpy("SPY");
            probe.Enable();
            probe.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioSlippageKey] = "0.01" });
            probe.Apply();

            var spy = probe.Spy;
            var fillBar = new TradeBar(new DateTime(2013, 10, 9, 9, 30, 0), spy.Symbol, 100m,
                112m, 98m, 110m, 1000m, Time.OneMinute);
            spy.SetMarketPrice(fillBar);
            // A later trade tick becomes GetLastData(), but the adapter fills the TradeBar.
            spy.SetMarketPrice(new Tick(new DateTime(2013, 10, 9, 9, 31, 0), spy.Symbol, "", "EX", 1m, 105m));
            Invoke(typeof(WLStrategyBase), probe, "EnsureWlFillModel", spy.Symbol);

            var order = new MarketOrder(spy.Symbol, 1m, DateTime.UtcNow)
            {
                Properties = new WLOrderProperties(
                    1, DateTime.UtcNow, new DateTime(2013, 10, 9, 9, 0, 0), nextOpenFill: true)
            };
            var parameters = new QuantConnect.Orders.Fills.FillModelParameters(
                spy, order, null, Time.OneMinute, new Dictionary<Order, Security>());
            var fill = ((QuantConnect.Orders.Fills.IFillModel)spy.FillModel).Fill(parameters).Single();

            Assert.AreEqual(101m, fill.FillPrice,
                "the transaction fill must reference the filled TradeBar's open, not the close");
            Assert.AreNotEqual(111.1m, fill.FillPrice, "close * 1.01 must not be the fill price");
        }

        [Test]
        public void SessionSensitiveBuyingPowerModelIsRejectedEvenWhenItsCurrentLeverageMatches()
        {
            var probe = AddSpy(new FixtureProbe());
            var model = new SessionSensitiveMarginModel(2m);
            probe.Spy.SetBuyingPowerModel(model);
            probe.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioMarginFactorKey] = "2" });

            var exception = Assert.Throws<InvalidOperationException>(() => probe.Apply());

            Assert.IsTrue(model.SetCalls > 0, "the model must have been set before probing");
            StringAssert.Contains("session", exception.Message);
        }

        [Test]
        public void OrdinaryModelIsVerifiedInBothSessionsAndTheClockIsRestored()
        {
            var probe = AddSpy(new FixtureProbe());
            var model = new RecordingMarginModel(1m);
            probe.Spy.SetBuyingPowerModel(model);
            var originalTime = probe.Spy.LocalTime;
            probe.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioMarginFactorKey] = "2" });

            Assert.DoesNotThrow(() => probe.Apply());
            Assert.AreEqual(2m, probe.Spy.BuyingPowerModel.GetLeverage(probe.Spy));
            Assert.IsTrue(model.SawOpen, "an open session must have been sampled");
            Assert.IsTrue(model.SawClosed, "a closed session must have been sampled");
            Assert.AreEqual(originalTime, probe.Spy.LocalTime, "the security's clock must be restored");
        }

        [Test]
        public void WalkForwardFoldValidForTheJobSurvivesNarrowPreSetInitializeDates()
        {
            var results = Run(
                NarrowWalkForwardName,
                new Dictionary<string, string>
                {
                    ["wl-wf-start"] = "20131008",
                    ["wl-wf-end"] = "20131013"
                },
                AlgorithmStatus.Completed,
                new DateTime(2013, 10, 1),
                new DateTime(2013, 10, 31),
                algorithmLocation: "QuantConnect.Tests.dll");
            var algorithm = AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;

            Assert.AreEqual(AlgorithmStatus.Completed, results.AlgorithmManager.State, Log(results));
            Assert.AreEqual(new DateTime(2013, 10, 8), algorithm.StartDate.Date);
            Assert.AreEqual(new DateTime(2013, 10, 12), algorithm.EndDate.Date);
        }

        [Test]
        public void OpenFillSlippageUsesOpenNotCloseAsReference()
        {
            const decimal open = 100m;
            const decimal close = 110m;
            var (fill, barOpen, barClose) = OpenFillFromAdapterWrapper(open, close);

            Assert.Greater(barClose - barOpen, 0.01m, "the bar must have a wide open/close gap");
            Assert.AreEqual(open * 1.01m, fill.FillPrice,
                "a market fill at the open must price slippage off the open, not the close");
            Assert.AreEqual(OrderStatus.Filled, fill.Status);
        }

        [Test]
        public void TransactionOpenFillSlippageUsesOpenNotCloseAsReference()
        {
            const decimal open = 100m;
            const decimal close = 110m;
            var probe = new FixtureProbe { EnableTransactions = true };
            probe.SetupUnitDataManager();
            probe.AddEquity("SPY", Resolution.Daily, leverage: 1m);
            probe.RememberSpy("SPY");
            probe.Enable();
            probe.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioSlippageKey] = "0.01" });
            probe.Apply();

            var spy = probe.Spy;
            SetOpenMarketBar(spy, open, close);
            Invoke(typeof(WLStrategyBase), probe, "EnsureWlFillModel", spy.Symbol);

            var order = new MarketOrder(spy.Symbol, 1m, DateTime.UtcNow)
            {
                Properties = new WLOrderProperties(
                    1, DateTime.UtcNow, new DateTime(2013, 10, 9, 9, 0, 0), nextOpenFill: true)
            };
            var parameters = new QuantConnect.Orders.Fills.FillModelParameters(
                spy, order, null, Time.OneMinute, new Dictionary<Order, Security>());
            var fill = ((QuantConnect.Orders.Fills.IFillModel)spy.FillModel).Fill(parameters).Single();

            Assert.AreEqual(open * 1.01m, fill.FillPrice,
                "a WL transaction next-open fill must price slippage off the open, not the close");
            Assert.AreEqual(OrderStatus.Filled, fill.Status);
        }

        [Test]
        public void MarginFactorSentinelRejectsSessionDependentModelAndHoldsInBothSessions()
        {
            var pdt = AddSpy(new FixtureProbe());
            // The default model is 2x closed / 4x open and ignores SetLeverage; at PostInitialize
            // (start-date midnight) GetLeverage is 2, so a plain match would silently accept it.
            pdt.Spy.SetBuyingPowerModel(new PatternDayTradingMarginModel());
            pdt.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioMarginFactorKey] = "2" });
            var exception = Assert.Throws<InvalidOperationException>(() => pdt.Apply());
            StringAssert.Contains("not supported", exception.Message);

            var ordinary = AddSpy(new FixtureProbe());
            ordinary.Spy.SetBuyingPowerModel(new SecurityMarginModel(1m));
            ordinary.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioMarginFactorKey] = "2" });
            ordinary.Apply();
            var spy = ordinary.Spy;
            Assert.AreEqual(2m, spy.BuyingPowerModel.GetLeverage(spy));

            // Regular session (15:00 New York) and closed session (00:00 New York).
            spy.SetLocalTimeKeeper(new TimeKeeper(
                new DateTime(2013, 10, 9, 19, 0, 0), TimeZones.NewYork).GetLocalTimeKeeper(TimeZones.NewYork));
            Assert.IsTrue(spy.Exchange.ExchangeOpen);
            Assert.AreEqual(2m, spy.BuyingPowerModel.GetLeverage(spy), "open session leverage");

            spy.SetLocalTimeKeeper(new TimeKeeper(
                new DateTime(2013, 10, 9, 4, 0, 0), TimeZones.NewYork).GetLocalTimeKeeper(TimeZones.NewYork));
            Assert.IsFalse(spy.Exchange.ExchangeOpen);
            Assert.AreEqual(2m, spy.BuyingPowerModel.GetLeverage(spy), "closed session leverage");
        }

        [Test]
        public void CommissionAndSlippageApplyToNonEquitySecurities()
        {
            var probe = AddSpy(new FixtureProbe());
            probe.AddForex("EURUSD", Resolution.Daily);
            var forex = probe.Securities.Values.Single(s => s.Type == SecurityType.Forex);
            probe.SetParameters(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioCommissionKey] = "1.25",
                [WLStrategyBase.StudioSlippageKey] = "0.01"
            });

            probe.Apply();

            var fee = forex.FeeModel.GetOrderFee(
                new OrderFeeParameters(forex, new MarketOrder(forex.Symbol, 1m, DateTime.UtcNow)));
            Assert.AreEqual(1.25m, fee.Amount, "the key must reach a non-equity security too");
            Assert.IsInstanceOf<ConstantSlippageModel>(forex.SlippageModel);
        }

        [Test]
        public void CapabilityOverridingFromConstructorFieldDoesNotThrowAtConstruction()
        {
            Config.Set("parameters", "{\"wl-symbols\":\"SPY\"}");
            try
            {
                Assert.DoesNotThrow(() => new LateBoundCapabilityProbe());
                var probe = new LateBoundCapabilityProbe();
                Assert.IsTrue(probe.DeclaredCapabilities.HonorsSymbols);
            }
            finally
            {
                Config.Reset();
            }
        }

        private static void SetOpenMarketBar(Security security, decimal open, decimal close)
        {
            security.SetMarketPrice(new TradeBar(
                new DateTime(2013, 10, 9, 9, 30, 0), security.Symbol, open,
                Math.Max(open, close) + 1m, Math.Min(open, close) - 1m, close, 1000m, Time.OneDay));
            security.SetLocalTimeKeeper(new TimeKeeper(
                new DateTime(2013, 10, 9, 19, 0, 0), TimeZones.NewYork).GetLocalTimeKeeper(TimeZones.NewYork));
        }

        private static (OrderEvent Fill, decimal BarOpen, decimal BarClose) OpenFillFromAdapterWrapper(
            decimal open, decimal close)
        {
            var probe = AddSpy(new FixtureProbe());
            probe.SetParameters(new Dictionary<string, string> { [WLStrategyBase.StudioSlippageKey] = "0.01" });
            probe.Apply();
            var spy = probe.Spy;
            SetOpenMarketBar(spy, open, close);

            var wrapper = Invoke(typeof(WLStrategyBase), probe, "GetFillModel", spy.Symbol);
            var method = wrapper.GetType().GetMethod("FillMarketAtOpen", BindingFlags.Instance | BindingFlags.NonPublic);
            var fill = (OrderEvent)method.Invoke(wrapper, new object[] { spy, new MarketOrder(spy.Symbol, 1m, DateTime.UtcNow) });
            return (fill, open, close);
        }

        private static object Invoke(Type declaringType, object target, string method, params object[] arguments) =>
            declaringType.GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(target, arguments);

        private static SecurityExchangeHours ShortSessionHours()
        {
            var marketOpen = TimeSpan.FromHours(9).Add(TimeSpan.FromMinutes(30));
            var marketClose = TimeSpan.FromHours(10);
            var hours = new Dictionary<DayOfWeek, LocalMarketHours>();
            foreach (var day in Enum.GetValues(typeof(DayOfWeek)).OfType<DayOfWeek>())
            {
                hours[day] = day is DayOfWeek.Saturday or DayOfWeek.Sunday
                    ? new LocalMarketHours(day)
                    : new LocalMarketHours(day, marketOpen, marketClose);
            }
            return new SecurityExchangeHours(TimeZones.NewYork, Array.Empty<DateTime>(), hours,
                new Dictionary<DateTime, TimeSpan>(), new Dictionary<DateTime, TimeSpan>());
        }

        private static int FillWrapperDepth(IFillModel model)
        {
            var depth = 0;
            while (model != null)
            {
                if (model.GetType().Name is "WLTransactionFillModel" or "WLStyleFillModel")
                {
                    depth++;
                }
                var field = model.GetType().GetField(
                    model.GetType().Name == "WLTransactionFillModel" ? "_inner" : "_nativeFillModel",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                model = field?.GetValue(model) as IFillModel;
            }
            return depth;
        }

        [TestCaseSource(nameof(AllKeys))]
        public void LiveModeRejectsEveryStudioKeyButNotTheirAbsence(string key)
        {
            var withKey = AddSpy(new FixtureProbe());
            withKey.SetLiveMode(true);
            withKey.SetParameters(new Dictionary<string, string> { [key] = key == WLStrategyBase.StudioSymbolsKey ? "SPY" : "1" });
            var exception = Assert.Throws<InvalidOperationException>(() => withKey.Apply());
            StringAssert.Contains(key, exception.Message);

            var withoutKeys = AddSpy(new FixtureProbe());
            withoutKeys.SetLiveMode(true);
            withoutKeys.SetParameters(new Dictionary<string, string>());
            Assert.DoesNotThrow(() => withoutKeys.Apply());
        }

        private static string[] AllKeys()
        {
            return new[]
            {
                WLStrategyBase.StudioSymbolsKey, WLStrategyBase.StudioStartDateKey,
                WLStrategyBase.StudioEndDateKey, WLStrategyBase.StudioCashKey,
                WLStrategyBase.StudioMarginFactorKey, WLStrategyBase.StudioSizerKey,
                WLStrategyBase.StudioSizerAmountKey, WLStrategyBase.StudioCommissionKey,
                WLStrategyBase.StudioSlippageKey
            };
        }

        private static string probeCurrency() => "USD";

        private static DateTime FromUnix(double seconds) =>
            new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds);

        private static FixtureProbe AddSpy(FixtureProbe probe, string ticker = "SPY")
        {
            probe.SetupUnitDataManager();
            probe.AddEquity(ticker, Resolution.Daily, leverage: 1m);
            probe.RememberSpy(ticker);
            return probe;
        }

        private static AlgorithmRunnerResults RunProbe(
            Dictionary<string, string> parameters,
            AlgorithmStatus status = AlgorithmStatus.Completed,
            DateTime? start = null,
            DateTime? end = null,
            bool useWalkForward = false)
        {
            if (useWalkForward)
            {
                parameters["wl-wf-start"] = "20131009";
                parameters["wl-wf-end"] = "20131012";
            }
            var extra = useWalkForward
                ? new Dictionary<string, string> { ["wl-test-walk-forward"] = "true" }
                : null;
            return Run(ProbeName, parameters, status, start, end, extra, "QuantConnect.Tests.dll");
        }

        private static AlgorithmRunnerResults Run(
            string algorithm,
            Dictionary<string, string> parameters,
            AlgorithmStatus status = AlgorithmStatus.Completed,
            DateTime? startDate = null,
            DateTime? endDate = null,
            Dictionary<string, string> extraConfig = null,
            string algorithmLocation = null,
            bool cashAccount = false)
        {
            Config.Reset();
            DeleteOrderEvents(algorithm);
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
            if (cashAccount)
            {
                config["wl-test-cash-account"] = "true";
            }

            return AlgorithmRunner.RunLocalBacktest(
                algorithm,
                new Dictionary<string, string>(),
                Language.CSharp,
                status,
                startDate: startDate,
                endDate: endDate,
                returnLogs: true,
                algorithmLocation: algorithmLocation,
                customConfigurations: config);
        }

        private static void DeleteOrderEvents(string algorithm)
        {
            var path = OrderEventPath(algorithm);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        private static string OrderEventPath(string algorithm) => Path.Combine(
            TestContext.CurrentContext.TestDirectory, algorithm + "-order-events.json");

        private static List<TypedFill> Fills(string algorithm)
        {
            var path = OrderEventPath(algorithm);
            if (!File.Exists(path))
            {
                return new List<TypedFill>();
            }
            var rows = new List<TypedFill>();
            foreach (JObject row in JArray.Parse(File.ReadAllText(path)))
            {
                rows.Add(new TypedFill(
                    row.Value<string>("symbolValue"),
                    row.Value<double>("time"),
                    row.Value<decimal>("fillQuantity"),
                    row.Value<decimal>("fillPrice"),
                    row.Value<decimal?>("orderFeeAmount") ?? 0m,
                    row.Value<string>("orderFeeCurrency") ?? string.Empty,
                    row.Value<string>("status")));
            }
            return rows;
        }

        private static string Log(AlgorithmRunnerResults results) => string.Join(Environment.NewLine, results.Logs);

        private sealed record TypedFill(
            string Symbol, double Time, decimal Quantity, decimal Price,
            decimal Fee, string FeeCurrency, string Status);

        public sealed record FillAtExecution(
            string Symbol, double Time, decimal Quantity, decimal Price,
            decimal Fee, string FeeCurrency, decimal Leverage);

        public class FixtureProbe : WLStrategyBase
        {
            public bool EnableTransactions { get; set; }
            public bool CashAccount { get; set; }
            public bool UseWalkForward { get; set; }
            public List<FillAtExecution> Executions { get; } = new();
            public DateTime LastBarTime { get; private set; }
            public decimal LastBasis { get; private set; }
            public Security Spy { get; private set; }
            public IReadOnlyList<string> Symbols => WLStudioSymbols;
            public WLSizeRule Rule => WLStudioSizeRule;
            public decimal? Commission => WLStudioCommission;
            public decimal? Slippage => WLStudioSlippage;

            public void SetupUnitDataManager() => SubscriptionManager.SetDataManager(new DataManagerStub(this));

            public void Enable()
            {
                EnableWLTransactions(new WLTransactionOptions(new WLPortfolioRules(MarginFactor: 1m)));
            }

            public void Apply() => ApplyStudioOverrides();
            public void RememberSpy(string ticker) => Spy = Securities.Values.Single(s => s.Symbol.Value == ticker);

            protected override WLStudioCapabilities StudioCapabilities => WLStudioCapabilities.SymbolsAndSizer;

            public override void Initialize()
            {
                if (EnableTransactions)
                {
                    // Configured explicitly by the test through Enable() after construction.
                    return;
                }
                CashAccount = Config.Get("wl-test-cash-account", "false") == "true";
                UseWalkForward = Config.Get("wl-test-walk-forward", "false") == "true";
                if (CashAccount)
                {
                    SetBrokerageModel(QuantConnect.Brokerages.BrokerageName.Default, AccountType.Cash);
                }
                if (UseWalkForward)
                {
                    UseWLWalkForwardDates();
                }
                if (!UseWalkForward)
                {
                    SetStartDate(2013, 10, 1);
                    SetEndDate(2013, 10, 31);
                }
                SetCash(100000m);
                _rule = WLSizeRuleOrDefault(new WLSizeRule(WLSizeMode.Quantity, 1m));
                AddEquity("SPY", Resolution.Daily, leverage: 1m);
                ValidateWLStudioCapabilities();
            }

            private WLSizeRule _rule;

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
                if (bars.Symbol.Value != "SPY" || idx != 1)
                {
                    return;
                }
                var basis = (decimal)bars.Close[idx];
                LastBasis = basis;
                var raw = WLPositionSizing.Calculate(
                    _rule,
                    new WLSizeContext(WLTradeSide.Long, Portfolio.TotalPortfolioValue, Portfolio.Cash, basis,
                        RiskStop: basis * 0.95m));
                var quantity = WLPositionSizing.Constrain(raw, 1m, null, null, null);
                if (quantity > 0m)
                {
                    PlaceTrade(bars, TransactionType.Buy, OrderType.Market, quantity);
                }
            }

            protected override void PostExecute(DateTime time, List<BarHistory> bars)
            {
                LastBarTime = time;
            }

            public override void OnOrderEvent(OrderEvent orderEvent)
            {
                base.OnOrderEvent(orderEvent);
                if (orderEvent.Status != OrderStatus.Filled)
                {
                    return;
                }
                var security = Securities[orderEvent.Symbol];
                Executions.Add(new FillAtExecution(
                    orderEvent.Symbol.Value,
                    (orderEvent.UtcTime - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds,
                    orderEvent.FillQuantity,
                    orderEvent.FillPrice,
                    orderEvent.OrderFee.Value.Amount,
                    orderEvent.OrderFee.Value.Currency,
                    security.BuyingPowerModel.GetLeverage(security)));
            }
        }

        private sealed class StandaloneAdmissionProbe : FixtureProbe
        {
            private readonly WLPortfolioAdmission _admission = new(new WLPortfolioRules(MarginFactor: 1m));
        }

        private sealed class NullFactorAdmissionProbe : FixtureProbe
        {
            private readonly WLPortfolioAdmission _admission = new(new WLPortfolioRules());
        }

        private class BaseAdmissionProbe : FixtureProbe
        {
            private readonly WLPortfolioAdmission _baseAdmission = new(new WLPortfolioRules(MarginFactor: 1m));
        }

        private sealed class DerivedAdmissionProbe : BaseAdmissionProbe
        {
        }

        private sealed class WriteOnlyAdmissionProbe : FixtureProbe
        {
            public static bool WriteOnlyTouched { get; private set; }

            // A write-only property must never be read (or written) by the admission scan.
            public WLPortfolioAdmission WriteOnlyAdmission { set { WriteOnlyTouched = true; } }

            // Indexers are skipped too: reading one needs an argument the scan does not have.
            public WLPortfolioAdmission this[int index]
            {
                get
                {
                    WriteOnlyTouched = true;
                    throw new InvalidOperationException("indexer must not be invoked");
                }
                set { WriteOnlyTouched = true; }
            }
        }

        private sealed class UnreadableAdmissionProbe : FixtureProbe
        {
            public static bool WriteOnlyTouched { get; private set; }

            // A throwing getter must fail setup closed, never pass as "no admission book".
            public WLPortfolioAdmission GuardedAdmission
            {
                get
                {
                    throw new InvalidOperationException("this getter has nothing to do with admission");
                }
            }

            public WLPortfolioAdmission WriteOnlyAdmission { set { WriteOnlyTouched = true; } }
        }

        private sealed class RecordingMarginModel : SecurityMarginModel
        {
            public RecordingMarginModel(decimal leverage) : base(leverage)
            {
            }

            public bool SawOpen { get; private set; }
            public bool SawClosed { get; private set; }
            public List<DateTime> OpenTimes { get; } = new();
            public List<DateTime> ClosedTimes { get; } = new();

            public override decimal GetLeverage(Security security)
            {
                if (security.Exchange.ExchangeOpen)
                {
                    SawOpen = true;
                    OpenTimes.Add(security.LocalTime);
                }
                else
                {
                    SawClosed = true;
                    ClosedTimes.Add(security.LocalTime);
                }
                return base.GetLeverage(security);
            }
        }

        private sealed class SessionSensitiveMarginModel : SecurityMarginModel
        {
            public SessionSensitiveMarginModel(decimal leverage) : base(leverage)
            {
            }

            public int SetCalls { get; private set; }

            public override void SetLeverage(Security security, decimal leverage)
            {
                SetCalls++;
                base.SetLeverage(security, leverage);
            }

            public override decimal GetLeverage(Security security) =>
                base.GetLeverage(security) * (security.Exchange.ExchangeOpen ? 2m : 1m);
        }

        private sealed class CustomData : QuantConnect.Data.BaseData
        {
            public override BaseData Reader(SubscriptionDataConfig config, string line, DateTime time, bool isLiveMode) => this;

            public override BaseData Clone() => this;
        }

        private sealed class LateBoundCapabilityProbe : FixtureProbe
        {
            private readonly bool _honorsSymbols;

            public LateBoundCapabilityProbe()
            {
                _honorsSymbols = true;
            }

            public WLStudioCapabilities DeclaredCapabilities => StudioCapabilities;

            protected override WLStudioCapabilities StudioCapabilities =>
                _honorsSymbols ? WLStudioCapabilities.SymbolsAndSizer : WLStudioCapabilities.None;
        }

        /// <summary>Drives a real WL admission pass without the brokerage order scan.</summary>
        private sealed class StudioAdmissionProbe : WLStrategyBase
        {
            private WLTradeIntent? _next;
            private bool _queued;

            public Symbol Symbol { get; private set; }
            public Security Spy { get; private set; }

            public void InitializeAlgorithm(WLPortfolioRules rules)
            {
                SetStartDate(2013, 10, 7);
                SetEndDate(2013, 10, 7);
                SubscriptionManager.SetDataManager(new DataManagerStub(this));
                SetCash(100000m);
                SetLiveMode(false);
                SetFinishedWarmingUp();
                Symbol = AddEquity("SPY", Resolution.Minute).Symbol;
                Spy = Securities[Symbol];
                Transactions.SetOrderProcessor(new FakeOrderProcessor { TransactionManager = Transactions });
                EnableWLTransactions(new WLTransactionOptions(rules, EntryExpiryBars: 0));
            }

            public void Apply() => ApplyStudioOverrides();

            public void SetNextIntent(WLTradeIntent intent)
            {
                _next = intent;
                _queued = false;
            }

            public WLIntentState Intent(long id) => GetWLIntent(new WLIntentId(id));

            public int OrdersCount => Transactions.GetOrderTickets().Count();

            public void OnBars(params TradeBar[] bars) => OnData(MakeSlice(bars));

            public void OpeningBars(params TradeBar[] bars) => AfterOpeningScan(MakeSlice(bars));

            public static TradeBar Bar(Symbol symbol, DateTime start, decimal price) =>
                new TradeBar(start, symbol, price, price, price, price, 1000, TimeSpan.FromMinutes(1));

            private Slice MakeSlice(params TradeBar[] bars)
            {
                var time = bars.Max(bar => bar.EndTime);
                var utc = time.ConvertToUtc(TimeZones.NewYork);
                SetDateTime(utc);
                var slice = new Slice(time, bars.Cast<BaseData>().ToArray(), utc);
                SetCurrentSlice(slice);
                foreach (var bar in bars)
                {
                    Securities[bar.Symbol].SetMarketPrice(bar);
                }
                return slice;
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
                if (_queued || _next is not WLTradeIntent intent)
                {
                    return;
                }

                _queued = true;
                QueueWLTrade(bars, intent);
            }
        }

        private sealed class NarrowWalkForwardProbe : WLStrategyBase
        {
            public override void Initialize()
            {
                // The strategy's own pre-job window, narrower than the engine's job below.
                SetStartDate(2013, 10, 9);
                SetEndDate(2013, 10, 11);
                // The fold 20131008 -> [20131008, 20131012] is valid inside the job
                // 2013-10-01..2013-10-31 but starts before the pre-set Initialize dates.
                UseWLWalkForwardDates();
                AddEquity("SPY", Resolution.Daily, leverage: 1m);
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
            }
        }

        private sealed class WalkForwardDateProbe : WLStrategyBase
        {
            public override void Initialize() => UseWLWalkForwardDates();

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
            }
        }
    }
}
