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
using Newtonsoft.Json;
using NUnit.Framework;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Data;
using QuantConnect.Configuration;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.Slippage;
using QuantConnect.Securities;

namespace QuantConnect.Tests.Algorithm
{
    /// <summary>
    /// Studio overrides for an equity created after <c>PostInitialize</c>, which is the
    /// path a real <c>AddEquity</c> inside <c>OnData</c> takes. The probe runs in the
    /// real engine so the security initializer and the collection callback both run.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class WLStudioLateAddTests
    {
        private static readonly DateTime Start = new(2013, 10, 1);
        private static readonly DateTime End = new(2013, 10, 31);

        [SetUp]
        public void ResetProbe()
        {
            LateAddAlgorithm.Observed = null;
            LateAddAlgorithm.CreationLeverage = 1m;
        }

        [Test]
        public void LateAddedEquityGetsStudioModels()
        {
            var results = Run(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "2",
                [WLStrategyBase.StudioCommissionKey] = "1.25",
                [WLStrategyBase.StudioSlippageKey] = "0.01"
            });

            Assert.AreEqual(AlgorithmStatus.Completed, results.AlgorithmManager.State, Log(results));
            var observed = LateAddAlgorithm.Observed;
            Assert.IsNotNull(observed, "the late AddEquity must run and return a security");

            Assert.AreEqual(2d, observed.Leverage, 1e-10,
                "a late-added equity must carry the studio leverage");
            Assert.AreEqual(1.25m, observed.Fee,
                "a late-added equity must carry the studio commission");
            Assert.IsInstanceOf<ConstantSlippageModel>(observed.SlippageModel,
                "a late-added equity must carry the studio slippage");
            // The fraction, not just the type: a market-on-open order references the bar
            // open (100), so the studio 0.01 must show up as 1.
            Assert.That(observed.Slippage, Is.EqualTo(1.0m).Within(1e-9m),
                "a late-added equity must apply the studio slippage fraction");
        }

        [Test]
        public void LateAddedEquityWithNonZeroLeverageGetsStudioFactor()
        {
            LateAddAlgorithm.CreationLeverage = 2m;
            var results = Run(new Dictionary<string, string>
            {
                [WLStrategyBase.StudioMarginFactorKey] = "3"
            });

            Assert.AreEqual(AlgorithmStatus.Completed, results.AlgorithmManager.State, Log(results));
            var observed = LateAddAlgorithm.Observed;
            Assert.IsNotNull(observed, "the late AddEquity must run and return a security");

            Assert.AreEqual(3d, observed.Leverage, 1e-10,
                "a non-zero creation leverage must not beat the studio factor");
        }

        private static AlgorithmRunnerResults Run(Dictionary<string, string> parameters)
        {
            Config.Reset();
            var config = new Dictionary<string, string>
            {
                ["parameters"] = JsonConvert.SerializeObject(parameters)
            };
            return AlgorithmRunner.RunLocalBacktest(
                LateAddAlgorithm.FullName,
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed,
                startDate: Start,
                endDate: End,
                returnLogs: true,
                algorithmLocation: "QuantConnect.Tests.dll",
                customConfigurations: config);
        }

        private static string Log(AlgorithmRunnerResults results) =>
            string.Join(Environment.NewLine, results.Logs);

        public sealed record ObservedLateAdd(double Leverage, decimal Fee, ISlippageModel SlippageModel,
            decimal Slippage);
    }

    /// <summary>Adds a second equity from <c>Execute</c>, after <c>PostInitialize</c>.</summary>
    public class LateAddAlgorithm : WLStrategyBase
    {
        public const string FullName = "QuantConnect.Tests.Algorithm.LateAddAlgorithm";

        public static WLStudioLateAddTests.ObservedLateAdd Observed { get; set; }

        public static decimal CreationLeverage { get; set; } = 1m;

        public override void Initialize()
        {
            SetStartDate(2013, 10, 1);
            SetEndDate(2013, 10, 31);
            SetCash(100000m);
            AddEquity("SPY", Resolution.Daily, leverage: 1m);
            ValidateWLStudioCapabilities();
        }

        protected override void Initialize(BarHistory bars)
        {
        }

        protected override void Execute(BarHistory bars, int idx)
        {
            if (Observed != null || bars.Symbol.Value != "SPY")
            {
                return;
            }

            var late = AddEquity("AAPL", Resolution.Daily, leverage: CreationLeverage);
            if (late == null)
            {
                Observed = new WLStudioLateAddTests.ObservedLateAdd(-1d, -1m, null, -1m);
                return;
            }

            var fee = late.FeeModel.GetOrderFee(
                new OrderFeeParameters(late, new MarketOrder(late.Symbol, 1m, UtcTime))).Amount;
            // A market-on-open order fills at the bar open, which is the reference price
            // ConstantSlippageModel uses for it.
            late.SetMarketPrice(new TradeBar(UtcTime, late.Symbol, 100m, 105m, 95m, 100m, 1000,
                TimeSpan.FromDays(1)));
            var slippage = late.SlippageModel.GetSlippageApproximation(
                late, new MarketOnOpenOrder(late.Symbol, 1m, UtcTime));
            Observed = new WLStudioLateAddTests.ObservedLateAdd(
                (double)late.BuyingPowerModel.GetLeverage(late), fee, late.SlippageModel, slippage);
        }
    }
}
