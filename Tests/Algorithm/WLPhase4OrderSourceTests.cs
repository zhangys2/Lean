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
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using QuantConnect.Algorithm;
using QuantConnect.Algorithm.CSharp.WLStyle;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Packets;
using QuantConnect.Securities;
using QuantConnect.Statistics;
using QuantConnect.Tests.Common.Securities;
using QuantConnect.Tests.Engine.DataFeeds;

namespace QuantConnect.Tests.Algorithm
{
    /// <summary>
    /// T10: the strategy source line that placed an order reaches the closed-trade artifact, and
    /// nowhere else. The probe below places its orders through the strategy helpers from marked lines
    /// of this file; the expected line numbers are computed from this file, so an edit here cannot
    /// leave a stale constant agreeing with the implementation.
    /// </summary>
    [TestFixture]
    public class WLPhase4OrderSourceTests
    {
        private const string EntrySignal = "probe-entry";
        private const string ExitSignal = "probe-exit";
        private const string QueueSignal = "probe-queued";

        [Test]
        public void TheArtifactNamesTheStrategyLineThatPlacedEachOrder()
        {
            var probe = new SourceProbe();
            probe.InitializeAlgorithm();
            var store = new RecordingObjectStore();
            probe.SetObjectStore(store);

            probe.Feed(Utc(2024, 1, 2), 100m);
            probe.Feed(Utc(2024, 1, 3), 101m, bars => probe.BuyFromMarkedLine(bars));
            probe.Feed(Utc(2024, 1, 4), 102m, bars => probe.CloseFromMarkedLine(bars));

            Assert.AreEqual(2, probe.Placed.Count, "the probe placed its entry and its exit");
            var entry = probe.Entries.Single();
            var exit = probe.Exits.Single();
            InjectClosedTrade(probe, Utc(2024, 1, 3), Utc(2024, 1, 4), new[] { entry }, new[] { exit.OrderId });
            probe.Feed(Utc(2024, 1, 5), 103m);
            probe.Complete();

            var row = probe.Report.ClosedTrades.Single();
            Assert.IsNotNull(row.EntrySource, "the entry was placed by a strategy helper on a known line");
            Assert.IsNotNull(row.ExitSource);
            Assert.AreEqual(ThisFileName, row.EntrySource.File, "only the file name is published");
            Assert.AreEqual(ThisFileName, row.ExitSource.File);
            Assert.AreEqual(LineAfter("// T10-PROBE-ENTRY"), row.EntrySource.Line,
                "the row names the line of the PlaceTrade call, not a line inside the helper");
            Assert.AreEqual(LineAfter("// T10-PROBE-EXIT"), row.ExitSource.Line,
                "ClosePosition forwards the caller's line, not its own body");
            Assert.AreNotEqual(row.EntrySource.Line, row.ExitSource.Line);

            var json = store.Text("wl-scorecard/closed-trades.json");
            StringAssert.Contains(
                $"\"EntrySource\":{{\"File\":\"{ThisFileName}\",\"Line\":{row.EntrySource.Line}}}", json);
            StringAssert.Contains(
                $"\"ExitSource\":{{\"File\":\"{ThisFileName}\",\"Line\":{row.ExitSource.Line}}}", json);
            // The artifact must never carry the directory the test project was built from, and a file
            // name has no path separator in it.
            StringAssert.DoesNotContain(DirectoryPath, json);
            StringAssert.DoesNotContain("/", json);
            StringAssert.DoesNotContain("\\", json);
        }

        [Test]
        public void PyramidedEntriesAndPartialExitsUseTheFirstEntryAndTheLastClose()
        {
            var probe = new SourceProbe();
            probe.InitializeAlgorithm();
            var store = new RecordingObjectStore();
            probe.SetObjectStore(store);

            probe.Feed(Utc(2024, 2, 2), 100m);
            probe.Feed(Utc(2024, 2, 3), 101m, bars => probe.BuyFromMarkedLine(bars));
            probe.Feed(Utc(2024, 2, 3, 32), 101m, bars => probe.BuyFromSecondMarkedLine(bars));
            probe.Feed(Utc(2024, 2, 4), 102m, bars => probe.SellPartFromMarkedLine(bars));
            probe.Feed(Utc(2024, 2, 4, 32), 102m, bars => probe.SellRestFromMarkedLine(bars));

            var orders = probe.Placed;
            Assert.AreEqual(4, orders.Count);
            // Both entry orders and both closing orders belong to the one pyramided trade.
            InjectClosedTrade(
                probe, Utc(2024, 2, 3), Utc(2024, 2, 4), orders.Take(2), orders.Skip(2).Select(order => order.OrderId));
            probe.Feed(Utc(2024, 2, 5), 103m);
            probe.Complete();

            var row = probe.Report.ClosedTrades.Single();
            Assert.AreEqual(LineAfter("// T10-PROBE-ENTRY"), row.EntrySource.Line,
                "a pyramided trade names the first entry order");
            Assert.AreEqual(LineAfter("// T10-PROBE-EXIT-LAST"), row.ExitSource.Line,
                "a trade closed in pieces names the last closing order");
        }

        [Test]
        public void OrdersStampedInOneSliceAreOrderedByTheirId()
        {
            var probe = new SourceProbe();
            probe.InitializeAlgorithm();
            var store = new RecordingObjectStore();
            probe.SetObjectStore(store);

            probe.Feed(Utc(2024, 7, 2), 100m);
            // Each pair is placed inside one slice, so the two orders share their submission time and
            // only the order id says which came first.
            probe.Feed(Utc(2024, 7, 3), 101m, bars =>
            {
                probe.BuyFromMarkedLine(bars);
                probe.BuyFromSecondMarkedLine(bars);
            });
            probe.Feed(Utc(2024, 7, 4), 102m, bars =>
            {
                probe.SellPartFromMarkedLine(bars);
                probe.SellRestFromMarkedLine(bars);
            });

            var orders = probe.Placed;
            Assert.AreEqual(4, orders.Count);
            var submitted = orders.Select(order => probe.OrderById(order.OrderId)).ToArray();
            Assert.AreEqual(submitted[0].Time, submitted[1].Time, "the two entries share a submission time");
            Assert.AreEqual(submitted[2].Time, submitted[3].Time, "the two closing orders share a submission time");
            Assert.Less(submitted[0].Id, submitted[1].Id);
            Assert.Less(submitted[2].Id, submitted[3].Id);

            InjectClosedTrade(
                probe, Utc(2024, 7, 3), Utc(2024, 7, 4), orders.Take(2), orders.Skip(2).Select(order => order.OrderId));
            probe.Feed(Utc(2024, 7, 5), 103m);
            probe.Complete();

            var row = probe.Report.ClosedTrades.Single();
            Assert.AreEqual(LineAfter("// T10-PROBE-ENTRY"), row.EntrySource.Line,
                "a tie on submission time names the lower id as the entry");
            Assert.AreEqual(LineAfter("// T10-PROBE-EXIT-LAST"), row.ExitSource.Line,
                "and the higher id as the exit");
        }

        [Test]
        public void AReversalClosesOneTradeAndOpensTheNextAtTheSameLine()
        {
            var probe = new SourceProbe();
            probe.InitializeAlgorithm();
            var store = new RecordingObjectStore();
            probe.SetObjectStore(store);

            probe.Feed(Utc(2024, 3, 2), 100m);
            probe.Feed(Utc(2024, 3, 3), 101m, bars => probe.BuyFromMarkedLine(bars));
            probe.Feed(Utc(2024, 3, 4), 102m, bars => probe.ReverseFromMarkedLine(bars));

            var orders = probe.Placed;
            Assert.AreEqual(2, orders.Count);
            var reversalLine = LineAfter("// T10-PROBE-REVERSAL");
            // The long trade is closed by the reversal order; the short trade is opened by it.
            InjectClosedTrade(probe, Utc(2024, 3, 3), Utc(2024, 3, 4), new[] { orders[0] },
                new[] { orders[1].OrderId }, direction: TradeDirection.Long, id: "probe-long");
            InjectClosedTrade(probe, Utc(2024, 3, 3), Utc(2024, 3, 4), new[] { orders[1] },
                new[] { orders[1].OrderId }, direction: TradeDirection.Short, id: "probe-short", quantity: -1m);
            probe.Feed(Utc(2024, 3, 5), 103m);
            probe.Complete();

            var rows = probe.Report.ClosedTrades;
            Assert.AreEqual(2, rows.Count);
            var closedLong = rows.Single(row => row.Symbol == "SPY R735QTJ8XC9X" && row.Quantity > 0);
            var openedShort = rows.Single(row => row.Quantity < 0);
            Assert.AreEqual(reversalLine, closedLong.ExitSource.Line, "the reversal line closed the long");
            Assert.AreEqual(reversalLine, openedShort.EntrySource.Line, "and opened the short");
            Assert.AreEqual(LineAfter("// T10-PROBE-ENTRY"), closedLong.EntrySource.Line);
        }

        [Test]
        public void AnOrderNoStrategyCallPlacedHasNoSource()
        {
            var probe = new SourceProbe();
            probe.InitializeAlgorithm();
            var store = new RecordingObjectStore();
            probe.SetObjectStore(store);

            probe.Feed(Utc(2024, 4, 2), 100m);
            probe.Feed(Utc(2024, 4, 3), 101m, bars => probe.BuyFromMarkedLine(bars));

            var entry = probe.Entries.Single();
            // An order this strategy never submitted through a helper: the framework path.
            var liquidation = probe.PlaceFrameworkOrder();
            InjectClosedTrade(probe, Utc(2024, 4, 3), Utc(2024, 4, 4), new[] { entry }, new[] { liquidation });
            probe.Feed(Utc(2024, 4, 4), 102m);
            probe.Complete();

            var row = probe.Report.ClosedTrades.Single();
            Assert.IsNotNull(row.EntrySource);
            Assert.IsNull(row.ExitSource, "an order from another path has no strategy source, never a guess");
            var json = store.Text("wl-scorecard/closed-trades.json");
            StringAssert.Contains("\"ExitSource\":null", json);
        }

        [Test]
        public void AQueuedIntentNamesTheLineThatQueuedIt()
        {
            var probe = new SourceProbe();
            probe.InitializeAlgorithm(enableTransactions: true);
            var store = new RecordingObjectStore();
            probe.SetObjectStore(store);

            probe.Feed(Utc(2024, 5, 2), 100m);
            probe.Feed(Utc(2024, 5, 3), 101m, bars => probe.QueueFromMarkedLine(bars));
            // The intent is submitted by the transaction pass on the slice that follows the signal.
            probe.Opening(Utc(2024, 5, 4), 101m);

            var state = probe.Intent(1);
            Assert.AreEqual(WLIntentStatus.Submitted, state.Status, "the queued intent was submitted");
            var queued = probe.TicketForIntent(1);
            Assert.IsNotNull(queued);
            probe.Register(queued);
            Assert.AreEqual(QueueSignal, probe.OrderById(queued.OrderId).Tag);
            InjectClosedTrade(probe, Utc(2024, 5, 3), Utc(2024, 5, 4), new[] { queued }, Array.Empty<int>());
            probe.Feed(Utc(2024, 5, 5), 102m);
            probe.Complete();

            var row = probe.Report.ClosedTrades.Single();
            Assert.IsNotNull(row.EntrySource, "a queued entry is an order the strategy placed");
            Assert.AreEqual(LineAfter("// T10-PROBE-QUEUE"), row.EntrySource.Line);
            Assert.AreEqual(ThisFileName, row.EntrySource.File);
        }

        [Test]
        public void AFilledBracketChildNamesTheCallThatQueuedTheEntry()
        {
            var probe = new SourceProbe();
            probe.InitializeAlgorithm(enableTransactions: true);
            var store = new RecordingObjectStore();
            probe.SetObjectStore(store);

            probe.Feed(Utc(2024, 8, 2), 100m);
            probe.Feed(Utc(2024, 8, 3), 101m, bars => probe.QueueBracketFromMarkedLine(bars));
            probe.Opening(Utc(2024, 8, 4), 101m);

            var state = probe.Intent(1);
            Assert.AreEqual(WLIntentStatus.Submitted, state.Status, "the queued bracket entry was submitted");
            var entry = probe.TicketForIntent(1);
            Assert.IsNotNull(entry);
            probe.Register(entry);
            var stop = probe.ProtectiveChild(1);
            Assert.IsNotNull(stop, "the queued entry carried its stop-loss child");
            probe.Register(stop);

            // The engine delivers both fills to the same handler: the entry, then the child that
            // closes the position, which no strategy line submitted.
            probe.Fill(entry, 101m);
            probe.Fill(stop, 99m);
            InjectClosedTrade(
                probe, Utc(2024, 8, 3), Utc(2024, 8, 4), new[] { entry }, new[] { stop.OrderId });
            probe.Feed(Utc(2024, 8, 5), 103m);
            probe.Complete();

            var row = probe.Report.ClosedTrades.Single();
            Assert.AreEqual(LineAfter("// T10-PROBE-BRACKET"), row.EntrySource.Line,
                "the entry child of the queued intent names that call as well");
            Assert.AreEqual(LineAfter("// T10-PROBE-BRACKET"), row.ExitSource.Line,
                "a protective child names the call its intent came from, not a line that closed the position");
            Assert.AreEqual(ThisFileName, row.ExitSource.File);
        }

        [Test]
        public void TheLocationNeverEntersTheOrderTagPropertiesOrStatistics()
        {
            var probe = new SourceProbe();
            probe.InitializeAlgorithm();
            probe.Feed(Utc(2024, 6, 2), 100m);
            probe.Feed(Utc(2024, 6, 3), 101m, bars => probe.BuyFromMarkedLine(bars));
            probe.Feed(Utc(2024, 6, 3, 32), 101m, bars => probe.CloseFromMarkedLine(bars));

            foreach (var order in probe.Placed.Select(ticket => probe.OrderById(ticket.OrderId)))
            {
                Assert.IsFalse(order.Tag.Contains(".cs", StringComparison.Ordinal), "the tag stays the signal");
                Assert.AreEqual(EntrySignal, probe.OrderById(probe.Entries.Single().OrderId).Tag);
                Assert.IsFalse(
                    order.Properties.GetType().GetProperties()
                        .Where(property => property.PropertyType == typeof(string))
                        .Any(property => ((string)property.GetValue(order.Properties) ?? string.Empty)
                            .Contains(".cs", StringComparison.Ordinal)),
                    "no order property carries the source");
                Assert.IsFalse(order.ToString().Contains(ThisFileName, StringComparison.Ordinal));
            }

            var store = new RecordingObjectStore();
            probe.SetObjectStore(store);
            InjectClosedTrade(probe, Utc(2024, 6, 3), Utc(2024, 6, 4), new[] { probe.Entries.Single() },
                new[] { probe.Exits.Single().OrderId });
            probe.Feed(Utc(2024, 6, 4), 102m);
            probe.Complete();

            Assert.IsNotEmpty(probe.StatisticsService.Summary, "the run published its summary statistics");
            foreach (var statistic in probe.StatisticsService.Summary)
            {
                Assert.IsFalse(statistic.Key.Contains(".cs", StringComparison.Ordinal));
                Assert.IsFalse(statistic.Value.Contains(".cs", StringComparison.Ordinal),
                    "no statistic may carry a strategy source location");
            }
        }

        [Test]
        public void ARecordedNameWithATrailingSpaceStillWritesTheClosedTradeWithNoSource()
        {
            var probe = new SourceProbe();
            probe.InitializeAlgorithm();
            var store = new RecordingObjectStore();
            probe.SetObjectStore(store);

            probe.Feed(Utc(2024, 9, 2), 100m);
            probe.Feed(Utc(2024, 9, 3), 101m, bars => probe.BuyFromTrailingSpaceMarkedLine(bars));
            probe.Feed(Utc(2024, 9, 4), 102m, bars => probe.CloseFromMarkedLine(bars));

            var entry = probe.Entries.Single();
            var exit = probe.Exits.Single();
            InjectClosedTrade(probe, Utc(2024, 9, 3), Utc(2024, 9, 4), new[] { entry }, new[] { exit.OrderId });
            probe.Feed(Utc(2024, 9, 5), 103m);
            probe.Complete();

            var row = probe.Report.ClosedTrades.Single();
            Assert.IsNotNull(row, "a source name the importer would reject must not drop the row");
            Assert.IsNull(row.EntrySource, "the rejected source name is not published");
            Assert.IsNotNull(row.ExitSource);
            var json = store.Text("wl-scorecard/closed-trades.json");
            StringAssert.Contains("\"EntrySource\":null", json);
        }

        [Test]
        public void SourceNamesTheImporterWouldRejectAreDropped()
        {
            var rejected = new[]
            {
                "..",
                ".",
                " lead.cs", // a leading space
                "trail.cs ", // a trailing space
                "a\u0007b.cs", // a control character
                "a\u202eb.cs", // a bidi override, a format character
                "a\u2215b.cs", // a division slash, a separator lookalike
                "a\uD800b.cs", // an unpaired surrogate
                "a\uE000b.cs", // a private-use character
                "a\u0380b.cs", // an unassigned character
                new string('a', 256) // longer than the importer's limit
            };
            foreach (var name in rejected)
            {
                Assert.IsNull(CallOrderSourceOf(name, 1),
                    $"name '{EscapeForMessage(name)}' must not be recorded");
            }
        }

        [Test]
        public void OrdinaryAndSupplementaryPlaneNamesAreStillRecorded()
        {
            var ordinary = CallOrderSourceOf("SmaCrossWLStyle.cs", 42);
            Assert.IsNotNull(ordinary);
            Assert.AreEqual("SmaCrossWLStyle.cs", ordinary.File);
            Assert.AreEqual(42, ordinary.Line);

            const string supplementary = "SmaCross\U0001F600.cs";
            var recorded = CallOrderSourceOf(supplementary, 7);
            Assert.IsNotNull(recorded, "a supplementary-plane character is one legal scalar");
            Assert.AreEqual(supplementary, recorded.File);
            Assert.AreEqual(7, recorded.Line);
        }

        [Test]
        public void TheRealBacktestKeepsItsPinnedOrdersAndPublishesNoSourceInStatistics()
        {
            var run = AlgorithmRunner.RunLocalBacktest(
                nameof(WLPhase4ScoreCardRegressionAlgorithm),
                new Dictionary<string, string>(),
                Language.CSharp,
                AlgorithmStatus.Completed);
            var instance = (WLPhase4ScoreCardRegressionAlgorithm)
                AlgorithmRunner.RegressionSetupHandlerWrapper.Algorithm;

            Assert.AreEqual(
                instance.ExpectedStatistics["OrderListHash"],
                run.Results.FinalStatistics["OrderListHash"],
                "the order list hash must not change: no recorded location may reach an order");
            Assert.AreEqual(instance.ExpectedStatistics["Total Orders"], run.Results.FinalStatistics["Total Orders"]);
            foreach (var statistic in run.Results.FinalStatistics)
            {
                Assert.IsFalse(statistic.Value.Contains(".cs", StringComparison.Ordinal),
                    $"statistic '{statistic.Key}' must not carry a strategy source location");
                Assert.IsFalse(statistic.Value.Contains("/") || statistic.Value.Contains("\\"),
                    $"statistic '{statistic.Key}' must not carry a path");
            }

            var orders = instance.Transactions.GetOrders().ToList();
            Assert.AreEqual(2, orders.Count, "the strategy placed its entry and its exit");
            CollectionAssert.AreEqual(
                new[] { "WL ScoreCard entry", "WL ScoreCard exit" },
                orders.Select(order => order.Tag).ToList(),
                "the order tag stays the signal name the strategy gave it");
            foreach (var order in orders)
            {
                Assert.IsFalse(
                    order.Properties.GetType().GetProperties()
                        .Where(property => property.PropertyType == typeof(string))
                        .Any(property => ((string)property.GetValue(order.Properties) ?? string.Empty)
                            .Contains(".cs", StringComparison.Ordinal)),
                    "no order property may carry the location");
                Assert.IsFalse(order.ToString().Contains(".cs", StringComparison.Ordinal));
            }
        }

        /// <summary>
        /// The source the artifact carries is the path of this file, resolved the way CallerFilePath
        /// resolves it. The artifact may only name its last component.
        /// </summary>
        private static string ThisFilePath => _thisFilePath ??= FindThisFile();

        private static string _thisFilePath;

        /// <summary>
        /// Finds this source file from the test output directory, whatever its depth, so the expected
        /// line numbers come from the file that was compiled.
        /// </summary>
        private static string FindThisFile()
        {
            const string relative = "Algorithm/WLPhase4OrderSourceTests.cs";
            var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
            while (directory != null)
            {
                var candidate = Path.Combine(directory.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                directory = directory.Parent;
            }
            Assert.Fail($"cannot find {relative} above {TestContext.CurrentContext.TestDirectory}");
            return null;
        }

        private static WLOrderSource CallOrderSourceOf(string filePath, int lineNumber) =>
            (WLOrderSource)typeof(WLStrategyBase)
                .GetMethod("OrderSourceOf", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { filePath, lineNumber });

        private static string EscapeForMessage(string name) =>
            string.Concat(name.Select(character => char.IsControl(character) || char.IsSurrogate(character)
                || char.GetUnicodeCategory(character) is System.Globalization.UnicodeCategory.Format
                    or System.Globalization.UnicodeCategory.PrivateUse
                    or System.Globalization.UnicodeCategory.OtherNotAssigned
                ? $"\\u{(int)character:X4}"
                : character.ToString()));

        private static string ThisFileName => Path.GetFileName(ThisFilePath);

        private static string DirectoryPath => Path.GetDirectoryName(ThisFilePath);

        /// <summary>
        /// The line number of the call that follows the marker comment, computed from this file. The
        /// probe below keeps every marked call on the line directly after its marker.
        /// </summary>
        private static int LineAfter(string marker)
        {
            // The assertions quote the same marker text, so only a line that is the comment counts.
            var lines = File.ReadAllLines(ThisFilePath);
            var at = Array.FindIndex(lines, line => line.Trim() == marker);
            Assert.GreaterOrEqual(at, 0, $"marker {marker} is missing from {ThisFileName}");
            return at + 2;
        }

        private static void InjectClosedTrade(
            WLStrategyBase algorithm,
            DateTime entry,
            DateTime exit,
            IEnumerable<OrderTicket> entryTickets,
            IEnumerable<int> exitOrderIds,
            TradeDirection direction = TradeDirection.Long,
            string id = "probe-source",
            decimal quantity = 1m)
        {
            var orderIds = new HashSet<int>();
            foreach (var entryTicket in entryTickets)
            {
                orderIds.Add(entryTicket.OrderId);
            }
            foreach (var exitOrderId in exitOrderIds)
            {
                orderIds.Add(exitOrderId);
            }
            var closedTrades = (List<Trade>)typeof(TradeBuilder)
                .GetField("_closedTrades", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(algorithm.TradeBuilder);
            closedTrades.Add(new Trade
            {
                Id = id,
                Symbols = new List<Symbol> { Symbol.Create("SPY", SecurityType.Equity, Market.USA) },
                Direction = direction,
                Quantity = quantity,
                EntryTime = entry,
                ExitTime = exit,
                EntryPrice = 100m,
                ExitPrice = 103m,
                ProfitLoss = 3m,
                TotalFees = 0m,
                OrderIds = orderIds
            });
        }

        private static DateTime Utc(int year, int month, int day, int minute = 31) =>
            new(year, month, day, 14, minute, 0, DateTimeKind.Utc);

        /// <summary>
        /// A minimal WL strategy whose helpers are called from marked lines. Everything it trades goes
        /// through the real helpers, so the caller info is the compiler's own.
        /// </summary>
        private sealed class SourceProbe : WLStrategyBase
        {
            public WLBacktestReport Report => WLBacktestReport;
            public Symbol Symbol { get; private set; }
            public Queue<Action<BarHistory>> Script { get; } = new();
            public List<OrderTicket> Entries { get; } = new();
            public List<OrderTicket> Exits { get; } = new();
            public List<OrderTicket> Placed { get; } = new();
            public CapturingStatisticsService StatisticsService { get; } = new();

            /// <summary>The fake processor, so a placed order is also readable by id.</summary>
            public FakeOrderProcessor Processor { get; private set; }

            /// <summary>
            /// Registers the order a ticket submitted, which the fake processor does not do on its own.
            /// The transaction manager resolves order ids through it, which is how the closed-trade
            /// conversion finds the order's side and its recorded source.
            /// </summary>
            public OrderTicket Register(OrderTicket ticket)
            {
                if (ticket?.SubmitRequest != null && ticket.OrderId > 0)
                {
                    Processor.AddOrder(QuantConnect.Orders.Order.CreateOrder(ticket.SubmitRequest));
                }
                return ticket;
            }

            public void InitializeAlgorithm(bool enableTransactions = false)
            {
                SetAlgorithmId(nameof(SourceProbe));
                SetStartDate(2024, 1, 1);
                SetEndDate(2024, 12, 31);
                SubscriptionManager.SetDataManager(new DataManagerStub(this));
                SetCash(100000);
                SetLiveMode(false);
                Symbol = AddEquity("SPY", Resolution.Minute).Symbol;
                EnableWLScoreCard(new WLScoreCardOptions());
                SetFinishedWarmingUp();
                Processor = new FakeOrderProcessor { TransactionManager = Transactions };
                Transactions.SetOrderProcessor(Processor);
                SetStatisticsService(StatisticsService);
                if (enableTransactions)
                {
                    EnableWLTransactions(new WLTransactionOptions(new WLPortfolioRules()));
                }
            }

            public void Complete() => OnEndOfAlgorithm();

            public WLIntentState Intent(long intentId) => GetWLIntent(new WLIntentId(intentId));

            /// <summary>The ticket a queued intent submitted, resolved the way a strategy would see it.</summary>
            public OrderTicket TicketForIntent(long intentId)
            {
                var orderId = GetWLIntent(new WLIntentId(intentId))?.OrderId;
                return orderId.HasValue ? Transactions.GetOrderTicket(orderId.Value) : null;
            }

            public Order OrderById(int orderId) => Transactions.GetOrderById(orderId);

            /// <summary>The protective child the intent's submitted order carries, if it carried one.</summary>
            public OrderTicket ProtectiveChild(long intentId) =>
                Transactions.GetOrderTickets()
                    .Where(ticket => ticket.SubmitRequest?.OrderProperties is WLOrderProperties properties
                        && properties.IntentId == intentId
                        && properties.ProtectiveChild)
                    .OrderBy(ticket => ticket.OrderId)
                    .FirstOrDefault();

            /// <summary>Delivers one fill, which the engine reports to the strategy through its handler.</summary>
            public void Fill(OrderTicket ticket, decimal price)
            {
                var order = OrderById(ticket.OrderId);
                OnOrderEvent(new OrderEvent(
                    order.Id,
                    order.Symbol,
                    UtcTime,
                    OrderStatus.Filled,
                    order.Direction,
                    price,
                    order.Quantity,
                    OrderFee.Zero));
            }

            /// <summary>Places a market order the way framework code does: no caller info.</summary>
            public int PlaceFrameworkOrder()
            {
                SetHolding(1m);
                return Register(MarketOrder(Symbol, -1m)).OrderId;
            }

            /// <summary>Simulates the net holding a probe trade represents, without engine fills.</summary>
            private void SetHolding(decimal quantity)
            {
                Securities[Symbol].SetMarketPrice(new TradeBar(
                    Securities[Symbol].LocalTime, Symbol, 100m, 100m, 100m, 100m, 1000, TimeSpan.FromMinutes(1)));
                Securities[Symbol].Holdings.SetHoldings(100m, quantity);
            }

            /// <summary>Runs the pre-user-code transaction pass, where queued intents are submitted.</summary>
            public void Opening(DateTime utc, decimal price)
            {
                var local = new DateTime(utc.Year, utc.Month, utc.Day, 9, utc.Minute, 0);
                var bar = new TradeBar(local, Symbol, price, price, price, price, 1000, TimeSpan.FromMinutes(1));
                var slice = new Slice(local, new BaseData[] { bar }, utc);
                SetDateTime(utc);
                SetCurrentSlice(slice);
                Securities[Symbol].SetMarketPrice(bar);
                AfterOpeningScan(slice);
            }

            /// <summary>Delivers one real minute bar and runs the closing scan, as the engine does.</summary>
            public void Feed(DateTime utc, decimal price, Action<BarHistory> trade = null)
            {
                if (trade != null)
                {
                    Script.Enqueue(trade);
                }

                SetCash(100000);
                var local = new DateTime(utc.Year, utc.Month, utc.Day, 9, utc.Minute, 0);
                var bar = new TradeBar(local, Symbol, price, price, price, price, 1000, TimeSpan.FromMinutes(1));
                var slice = new Slice(local, new BaseData[] { bar }, utc);
                SetDateTime(utc);
                SetCurrentSlice(slice);
                Securities[Symbol].SetMarketPrice(bar);
                OnData(slice);
                Script.Clear();
                ((IBacktestSliceHooks)this).AfterClosingScan(slice);
            }

            protected override void Initialize(BarHistory bars)
            {
            }

            protected override void Execute(BarHistory bars, int idx)
            {
                if (Script.Count > 0)
                {
                    Script.Dequeue()(bars);
                }
            }

            public OrderTicket BuyFromMarkedLine(BarHistory bars)
            {
                // T10-PROBE-ENTRY
                var ticket = Register(PlaceTrade(bars, TransactionType.Buy, OrderType.Market, 1m, signalName: EntrySignal));
                Entries.Add(ticket);
                Placed.Add(ticket);
                return ticket;
            }

            public OrderTicket BuyFromTrailingSpaceMarkedLine(BarHistory bars)
            {
#line 1 "probe "
                var ticket = Register(PlaceTrade(bars, TransactionType.Buy, OrderType.Market, 1m, signalName: EntrySignal));
#line default
                Entries.Add(ticket);
                Placed.Add(ticket);
                return ticket;
            }

            public OrderTicket BuyFromSecondMarkedLine(BarHistory bars)
            {
                // T10-PROBE-ENTRY-SECOND
                var ticket = Register(PlaceTrade(bars, TransactionType.Buy, OrderType.Market, 1m, signalName: EntrySignal));
                Entries.Add(ticket);
                Placed.Add(ticket);
                return ticket;
            }

            public OrderTicket CloseFromMarkedLine(BarHistory bars)
            {
                // The position the strategy closes; ClosePosition reads the holding itself.
                SetHolding(1m);
                // T10-PROBE-EXIT
                var ticket = Register(ClosePosition(bars, ExitSignal));
                Exits.Add(ticket);
                Placed.Add(ticket);
                return ticket;
            }

            public OrderTicket SellPartFromMarkedLine(BarHistory bars)
            {
                // T10-PROBE-EXIT-PART
                var ticket = Register(PlaceTrade(bars, TransactionType.Sell, OrderType.Market, 1m, signalName: ExitSignal));
                Exits.Add(ticket);
                Placed.Add(ticket);
                return ticket;
            }

            public OrderTicket SellRestFromMarkedLine(BarHistory bars)
            {
                // T10-PROBE-EXIT-LAST
                var ticket = Register(PlaceTrade(bars, TransactionType.Sell, OrderType.Market, 1m, signalName: ExitSignal));
                Exits.Add(ticket);
                Placed.Add(ticket);
                return ticket;
            }

            public OrderTicket ReverseFromMarkedLine(BarHistory bars)
            {
                SetHolding(1m);
                // T10-PROBE-REVERSAL
                var ticket = Register(PlaceTrade(bars, TransactionType.Sell, OrderType.Market, 2m, signalName: ExitSignal));
                Placed.Add(ticket);
                return ticket;
            }

            public WLIntentId QueueFromMarkedLine(BarHistory bars)
            {
                // T10-PROBE-QUEUE
                return QueueWLTrade(
                    bars,
                    new WLTradeIntent(WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m, Tag: QueueSignal));
            }

            public WLIntentId QueueBracketFromMarkedLine(BarHistory bars)
            {
                // T10-PROBE-BRACKET
                return QueueWLTrade(
                    bars,
                    new WLTradeIntent(
                        WLIntentSide.Entry, TransactionType.Buy, OrderType.Market, 1m,
                        BracketStopLoss: 90m, Tag: QueueSignal));
            }
        }

        private sealed class CapturingStatisticsService : IStatisticsService
        {
            public Dictionary<string, string> Summary { get; } = new(StringComparer.Ordinal);

            public StatisticsResults StatisticsResults() => new();

            public void SetSummaryStatistic(string name, string value)
            {
                Summary[name] = value;
            }
        }

        private sealed class RecordingObjectStore : IObjectStore
        {
            private readonly Dictionary<string, byte[]> _items = new(StringComparer.Ordinal);

            public long MaxSize => long.MaxValue;
            public int MaxFiles => int.MaxValue;
            public ICollection<string> Keys => _items.Keys;

            public event EventHandler<ObjectStoreErrorRaisedEventArgs> ErrorRaised
            {
                add { }
                remove { }
            }

            public void Initialize(int userId, int projectId, string userToken, Controls controls, AlgorithmMode algorithmMode)
            {
            }

            public bool ContainsKey(string path) => _items.ContainsKey(path);
            public byte[] ReadBytes(string path) => _items[path];

            public bool SaveBytes(string path, byte[] contents)
            {
                _items[path] = contents;
                return true;
            }

            public bool Delete(string path) => _items.Remove(path);
            public string GetFilePath(string path) => path;
            public void Clear() => _items.Clear();
            public IEnumerator<KeyValuePair<string, byte[]>> GetEnumerator() => _items.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            public void Dispose()
            {
            }

            public string Text(string path) => System.Text.Encoding.UTF8.GetString(_items[path]);
        }
    }
}
