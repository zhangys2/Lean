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
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using QuantConnect.Algorithm.CSharp.WLStyle;
using QuantConnect.Configuration;

namespace QuantConnect.Tests.Algorithm
{
    /// <summary>
    /// Feature-agnostic black-box test: it uses only APIs and literal parameter strings that
    /// exist before P5-F, and reads the object store from a real engine run. It is RED on the
    /// base revision (no chart artifact) and GREEN after the fix.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class WLStudioChartBlackBoxTests
    {
        [Test]
        public void ChartParametersProduceAnObjectStoreArtifact()
        {
            Config.Reset();
            AlgorithmRunner.RunLocalBacktest(
                nameof(SmaCrossWLStyle),
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed,
                startDate: new DateTime(2013, 10, 7),
                endDate: new DateTime(2013, 10, 10),
                customConfigurations: new Dictionary<string, string>
                {
                    ["parameters"] = JsonConvert.SerializeObject(new Dictionary<string, string>
                    {
                        ["wl-charts"] = "true",
                        ["wl-charts-symbols"] = "SPY"
                    })
                });

            var store = AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm.ObjectStore;
            var key = store.Keys.SingleOrDefault(key =>
                key.StartsWith("wl-studio-chart/", StringComparison.Ordinal));
            Assert.IsNotNull(key, "a wl-charts=true run must persist a wl-studio-chart artifact");
            StringAssert.EndsWith("R735QTJ8XC9X.json", key, "the artifact must be keyed by SID");

            using var reader = new JsonTextReader(new System.IO.StringReader(
                System.Text.Encoding.UTF8.GetString(store.ReadBytes(key))))
            {
                DateParseHandling = DateParseHandling.None
            };
            var document = JObject.Load(reader);
            Assert.AreEqual(1, document.Value<int>("schemaVersion"));
            Assert.IsNotNull(document["budget"]?["maxBytes"], "v1 must expose byte budgets");
            Assert.IsNotNull(document["truncations"], "v1 must expose an exact truncation record");
            var bars = (JArray)document["bars"];
            Assert.IsNotEmpty(bars);
            var local = bars[0].Value<string>("timeLocal");
            Assert.That(local, Does.Match(@"[+-]\d\d:\d\d$"), "local time must carry its UTC offset");
            StringAssert.EndsWith("Z", bars[0].Value<string>("timeUtc"));

            var markers = (JArray)document["markers"];
            Assert.IsNotEmpty(markers, "SmaCrossWLStyle must leave real fill markers");
            foreach (var marker in markers)
            {
                var bucket = marker.Value<string>("bucketLocal");
                Assert.IsNotNull(bucket, "every marker references a published bucket");
                Assert.IsTrue(bars.Any(bar => bar.Value<string>("timeLocal") == bucket));
                Assert.That(marker.Value<string>("attachment"), Is.EqualTo("exact").Or.EqualTo("nearest"));
            }
        }
    }
}
