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
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using QuantConnect.Algorithm.CSharp.WLStyle;
using QuantConnect.Tests;

namespace QuantConnect.Tests.Algorithm
{
    [TestFixture]
    [NonParallelizable]
    public class WLPhase4DemoTests
    {
        [Test]
        public void WLParityDemoPinsHandCheckRotationAndExport()
        {
            var exportPath = Path.Combine(
                TestContext.CurrentContext.TestDirectory,
                $"wl-parity-{Guid.NewGuid():N}.json");
            try
            {
                var instance = new WLParityDemo();
                var results = AlgorithmRunner.RunLocalBacktest(
                    nameof(WLParityDemo),
                    instance.ExpectedStatistics,
                    Language.CSharp,
                    instance.AlgorithmStatus,
                    returnLogs: true,
                    customConfigurations: new Dictionary<string, string>
                    {
                        { "wl-parity-export-path", exportPath }
                    });

                var log = string.Join(Environment.NewLine, results.Logs);
                StringAssert.Contains(
                    "entry=SPY qty=465 basis=85.97480958 stop=81.6760691010 equity=100000.0 session=2010-01-29",
                    log,
                    "the hand-check log must use the real session date, not the bar end");
                StringAssert.Contains("nsf=IWM reason=MaxOpen nsfTotal=77 entries=77 transitions=76", log);
                StringAssert.Contains("firstQqqRank=2011-04-29 firstRankCount=2 firstRankQqq=False", log);

                Assert.IsTrue(File.Exists(exportPath), "the optimizer fragment was not exported");
                var fragment = JObject.Parse(File.ReadAllText(exportPath));
                Assert.AreEqual("Statistics.Net Profit", fragment["optimization-criterion"]?["target"]?.ToString());
                Assert.AreEqual("max", fragment["optimization-criterion"]?["extremum"]?.ToString());

                var parameters = (JArray)fragment["parameters"];
                Assert.AreEqual(3, parameters.Count);
                AssertRange(parameters, "riskPct", 1m, 3m, 1m);
                AssertRange(parameters, "stopPct", 3m, 7m, 2m);
                AssertRange(parameters, "lookback", 10m, 40m, 10m);

                var combinations = parameters.Cast<JObject>().Aggregate(1L, (count, parameter) =>
                {
                    var min = parameter.Value<decimal>("min");
                    var max = parameter.Value<decimal>("max");
                    var step = parameter.Value<decimal>("step");
                    return count * ((long)((max - min) / step) + 1);
                });
                Assert.AreEqual(36L, combinations);
            }
            finally
            {
                if (File.Exists(exportPath))
                {
                    File.Delete(exportPath);
                }
            }
        }

        private static void AssertRange(JArray parameters, string name, decimal min, decimal max, decimal step)
        {
            var parameter = parameters.Cast<JObject>().Single(row => row.Value<string>("name") == name);
            Assert.AreEqual(min, parameter.Value<decimal>("min"));
            Assert.AreEqual(max, parameter.Value<decimal>("max"));
            Assert.AreEqual(step, parameter.Value<decimal>("step"));
            Assert.AreEqual(step, parameter.Value<decimal>("minStep"));
        }
    }
}
