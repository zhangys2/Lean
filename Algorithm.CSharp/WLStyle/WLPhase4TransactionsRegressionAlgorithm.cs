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
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Interfaces;
using QuantConnect.Orders;

namespace QuantConnect.Algorithm.CSharp.WLStyle
{
    /// <summary>
    /// Queues simultaneous SPY and IBM entries with a one-position cap, then records NSF without orders.
    /// </summary>
    public sealed class WLPhase4TransactionsRegressionAlgorithm : WLStrategyBase, IRegressionAlgorithmDefinition
    {
        private Symbol _spy;
        private Symbol _ibm;
        private bool _queued;
        private bool _exited;
        private int _fills;

        public override void Initialize()
        {
            SetStartDate(2013, 10, 7);
            SetEndDate(2013, 10, 7);
            _spy = AddEquity("SPY", Resolution.Minute).Symbol;
            _ibm = AddEquity("IBM", Resolution.Minute).Symbol;
            EnableWLTransactions(new WLTransactionOptions(new WLPortfolioRules(
                StartingCapital: 100000m,
                MaxOpenPositions: 1,
                RetainNsf: true)));
        }

        protected override void Initialize(BarHistory bars)
        {
        }

        protected override void PostExecute(DateTime time, List<BarHistory> bars)
        {
            if (_queued)
            {
                return;
            }

            var spy = bars.FirstOrDefault(history => history.Symbol == _spy);
            var ibm = bars.FirstOrDefault(history => history.Symbol == _ibm);
            if (spy == null || ibm == null)
            {
                return;
            }

            _queued = true;
            QueueWLTrade(spy, new WLTradeIntent(
                WLIntentSide.Entry,
                TransactionType.Buy,
                OrderType.Market,
                1m,
                Weight: 10m,
                Tag: "wl-spy"));
            QueueWLTrade(ibm, new WLTradeIntent(
                WLIntentSide.Entry,
                TransactionType.Buy,
                OrderType.Market,
                1m,
                Weight: 1m,
                Tag: "wl-ibm"));
        }

        protected override void Execute(BarHistory bars, int idx)
        {
            if (!_exited && bars.Symbol == _spy && HasOpenPosition(bars, PositionType.Long))
            {
                QueueWLTrade(bars, new WLTradeIntent(
                    WLIntentSide.Exit,
                    TransactionType.Sell,
                    OrderType.Market,
                    1m,
                    Tag: "wl-exit"));
                _exited = true;
            }
        }

        public override void OnOrderEvent(OrderEvent orderEvent)
        {
            base.OnOrderEvent(orderEvent);
            if (orderEvent.Status != OrderStatus.Filled)
            {
                return;
            }

            var order = Transactions.GetOrderById(orderEvent.OrderId);
            if (order?.Tag is "wl-spy" or "wl-exit")
            {
                _fills++;
            }
        }

        public override void OnEndOfAlgorithm()
        {
            Ensure(_fills == 2, $"Expected two fills, observed {_fills}.");
            Ensure(Transactions.GetOrders(order => order.Tag == "wl-spy").Count() == 1, "SPY was over-submitted.");
            Ensure(GetWLIntent(new WLIntentId(2)).Status == WLIntentStatus.Nsf, "IBM was not classified NSF.");
            Ensure(Transactions.GetOrders(order => order.Tag == "wl-ibm").Count() == 0, "NSF intent was submitted.");
            Ensure(Transactions.GetOrders(order => order.Tag == "wl-spy").Count() == 1, "SPY was not submitted.");
            base.OnEndOfAlgorithm();
        }

        public bool CanRunLocally => true;
        public List<Language> Languages => new() { Language.CSharp };
        public long DataPoints => 1575;
        public int AlgorithmHistoryDataPoints => 0;
        public AlgorithmStatus AlgorithmStatus => AlgorithmStatus.Completed;

        public Dictionary<string, string> ExpectedStatistics => new()
        {
            { "Total Orders", "2" },
            { "Total Fees", "$2.00" },
            { "OrderListHash", "39bdb4d7ab518355156ac4910ef2b6aa" }
        };

        private static void Ensure(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }
    }

    /// <summary>
    /// Signal-close size fits at the 10:12 close and is vetoed at the dispatch-bar close plus fee. The veto runs inside the engine fill.
    /// </summary>
    public sealed class WLPhase4TransactionsGapRegressionAlgorithm : WLStrategyBase, IRegressionAlgorithmDefinition
    {
        private Symbol _spy;
        private bool _queued;
        private bool _canceled;

        public override void Initialize()
        {
            SetStartDate(2013, 10, 7);
            SetEndDate(2013, 10, 7);
            _spy = AddEquity("SPY", Resolution.Minute).Symbol;
            // Signal cost ~146.309; dispatch close plus fee ~146.404. Cap sits strictly between.
            EnableWLTransactions(new WLTransactionOptions(new WLPortfolioRules(StartingCapital: 146.35m, MarginFactor: 1m)));
        }

        protected override void Initialize(BarHistory bars)
        {
        }

        protected override void Execute(BarHistory bars, int idx)
        {
            if (_queued || bars.Symbol != _spy)
            {
                return;
            }

            var time = bars.DateTimes[idx];
            if (time.Hour != 10 || time.Minute != 12)
            {
                return;
            }

            _queued = true;
            QueueWLTrade(bars, new WLTradeIntent(
                WLIntentSide.Entry,
                TransactionType.Buy,
                OrderType.Market,
                1m,
                BasisPrice: WLBasisPrice.SignalClose,
                Tag: "wl-gap"));
        }

        public override void OnOrderEvent(OrderEvent orderEvent)
        {
            base.OnOrderEvent(orderEvent);
            if (orderEvent.Status is OrderStatus.Canceled or OrderStatus.Invalid)
            {
                _canceled = true;
            }
        }

        public override void OnEndOfAlgorithm()
        {
            Ensure(_queued, "The 10:12 signal bar was not seen.");
            var intent = GetWLIntent(new WLIntentId(1));
            Ensure(intent.OrderId.HasValue, "The gapped entry was never submitted.");
            Ensure(intent.Status is WLIntentStatus.Nsf or WLIntentStatus.BrokerVeto,
                $"Expected a terminal fill veto, observed {intent.Status}.");
            Ensure(_canceled, "The vetoed order was not canceled by the engine.");
            Ensure(!Portfolio[_spy].Invested, "The vetoed fill was booked.");
            base.OnEndOfAlgorithm();
        }

        public bool CanRunLocally => true;
        public List<Language> Languages => new() { Language.CSharp };
        public long DataPoints => 795;
        public int AlgorithmHistoryDataPoints => 0;
        public AlgorithmStatus AlgorithmStatus => AlgorithmStatus.Completed;
        public Dictionary<string, string> ExpectedStatistics => new()
        {
            { "Total Orders", "1" },
            { "Total Fees", "$0.00" },
            { "OrderListHash", "30e6b62a285190f0b0d51927b8e7eeee" }
        };

        private static void Ensure(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }

    /// <summary>A market intent queued on the last bar of the session has no next real bar to fill.</summary>
    public sealed class WLPhase4TransactionsNoBarRegressionAlgorithm : WLStrategyBase, IRegressionAlgorithmDefinition
    {
        private Symbol _spy;
        private bool _queued;

        public override void Initialize()
        {
            SetStartDate(2013, 10, 7);
            SetEndDate(2013, 10, 7);
            _spy = AddEquity("SPY", Resolution.Minute).Symbol;
            EnableWLTransactions(new WLTransactionOptions(new WLPortfolioRules(StartingCapital: 100000m)));
        }

        protected override void Initialize(BarHistory bars)
        {
        }

        protected override void Execute(BarHistory bars, int idx)
        {
            if (_queued || bars.Symbol != _spy)
            {
                return;
            }

            var time = bars.DateTimes[idx];
            if (time.Hour != 16 || time.Minute != 0)
            {
                return;
            }

            _queued = true;
            QueueWLTrade(bars, new WLTradeIntent(
                WLIntentSide.Entry,
                TransactionType.Buy,
                OrderType.Market,
                1m,
                Tag: "wl-last"));
        }

        public override void OnEndOfAlgorithm()
        {
            Ensure(_queued, "The 16:00 bar was not seen.");
            Ensure(GetWLIntent(new WLIntentId(1)).Status == WLIntentStatus.Queued, "The intent was dispatched without a later bar.");
            Ensure(Transactions.GetOrders(_ => true).Count() == 0, "An order was submitted after the last bar.");
            base.OnEndOfAlgorithm();
        }

        public bool CanRunLocally => true;
        public List<Language> Languages => new() { Language.CSharp };
        public long DataPoints => 795;
        public int AlgorithmHistoryDataPoints => 0;
        public AlgorithmStatus AlgorithmStatus => AlgorithmStatus.Completed;
        public Dictionary<string, string> ExpectedStatistics => new()
        {
            { "Total Orders", "0" },
            { "Total Fees", "$0.00" },
            { "OrderListHash", "d41d8cd98f00b204e9800998ecf8427e" }
        };

        private static void Ensure(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }

    /// <summary>Friday's daily signal waits through the weekend and fills on Monday's real bar.</summary>
    public sealed class WLPhase4TransactionsSparseRegressionAlgorithm : WLStrategyBase, IRegressionAlgorithmDefinition
    {
        private Symbol _spy;
        private bool _queued;
        private DateTime _fillTime;

        public override void Initialize()
        {
            SetStartDate(2013, 10, 4);
            SetEndDate(2013, 10, 7);
            _spy = AddEquity("SPY", Resolution.Daily).Symbol;
            EnableWLTransactions(new WLTransactionOptions(new WLPortfolioRules(StartingCapital: 100000m)));
        }

        protected override void Initialize(BarHistory bars)
        {
        }

        protected override void Execute(BarHistory bars, int idx)
        {
            if (_queued || bars.Symbol != _spy || bars.DateTimes[idx].Date != new DateTime(2013, 10, 4))
            {
                return;
            }

            _queued = true;
            QueueWLTrade(bars, new WLTradeIntent(
                WLIntentSide.Entry,
                TransactionType.Buy,
                OrderType.Market,
                1m,
                Tag: "wl-sparse"));
        }

        public override void OnOrderEvent(OrderEvent orderEvent)
        {
            base.OnOrderEvent(orderEvent);
            if (orderEvent.Status == OrderStatus.Filled)
            {
                _fillTime = Time;
            }
        }

        public override void OnEndOfAlgorithm()
        {
            Ensure(_queued, "Friday's bar was not seen.");
            Ensure(_fillTime.Date == new DateTime(2013, 10, 7), $"Expected the Monday bar, filled at {_fillTime:u}.");
            Ensure(Transactions.GetOrders(_ => true).Count() == 1, "Sparse dispatch submitted more than the one real-bar order.");
            base.OnEndOfAlgorithm();
        }

        public bool CanRunLocally => true;
        public List<Language> Languages => new() { Language.CSharp };
        public long DataPoints => 24;
        public int AlgorithmHistoryDataPoints => 0;
        public AlgorithmStatus AlgorithmStatus => AlgorithmStatus.Completed;
        public Dictionary<string, string> ExpectedStatistics => new()
        {
            { "Total Orders", "1" },
            { "Total Fees", "$1.00" },
            { "OrderListHash", "1843f00c15e178643b741ab5c6b1275a" }
        };

        private static void Ensure(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }

    /// <summary>A market entry with a target above the day's rally fills the bracket child.</summary>
    public sealed class WLPhase4TransactionsBracketRegressionAlgorithm : WLStrategyBase, IRegressionAlgorithmDefinition
    {
        private Symbol _spy;
        private bool _queued;
        private int _fills;

        public override void Initialize()
        {
            SetStartDate(2013, 10, 7);
            SetEndDate(2013, 10, 7);
            _spy = AddEquity("SPY", Resolution.Minute).Symbol;
            EnableWLTransactions(new WLTransactionOptions(new WLPortfolioRules(StartingCapital: 100000m)));
        }

        protected override void Initialize(BarHistory bars)
        {
        }

        protected override void Execute(BarHistory bars, int idx)
        {
            if (_queued || bars.Symbol != _spy)
            {
                return;
            }

            _queued = true;
            QueueWLTrade(bars, new WLTradeIntent(
                WLIntentSide.Entry,
                TransactionType.Buy,
                OrderType.Market,
                1m,
                BracketStopLoss: 140m,
                BracketTakeProfit: 145.20m,
                Tag: "wl-bracket"));
        }

        public override void OnOrderEvent(OrderEvent orderEvent)
        {
            base.OnOrderEvent(orderEvent);
            if (orderEvent.Status == OrderStatus.Filled)
            {
                _fills++;
            }
        }

        public override void OnEndOfAlgorithm()
        {
            Ensure(_queued, "The entry was not queued.");
            Ensure(_fills >= 2, $"Expected the entry and a bracket fill, observed {_fills}.");
            Ensure(Transactions.GetOrders(order => order.Type == OrderType.Limit && order.Status == OrderStatus.Filled).Count() == 1,
                "The take-profit child did not fill.");
            base.OnEndOfAlgorithm();
        }

        public bool CanRunLocally => true;
        public List<Language> Languages => new() { Language.CSharp };
        public long DataPoints => 795;
        public int AlgorithmHistoryDataPoints => 0;
        public AlgorithmStatus AlgorithmStatus => AlgorithmStatus.Completed;
        public Dictionary<string, string> ExpectedStatistics => new()
        {
            { "Total Orders", "3" },
            { "Total Fees", "$2.00" },
            { "OrderListHash", "caac86dddf90b9e3a0fe9c0ae91e38e4" }
        };

        private static void Ensure(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }

    /// <summary>
    /// The dispatch bar and the following bar both cross the stop and the target. The protective
    /// children take the native delayed path and fill on the following bar; the stop still wins.
    /// </summary>
    public sealed class WLPhase4TransactionsCrossedRegressionAlgorithm : WLStrategyBase, IRegressionAlgorithmDefinition
    {
        private Symbol _spy;
        private bool _queued;
        private bool _stopFilled;
        private bool _targetFilled;
        private OrderType? _firstProtective;
        private DateTime _protectiveFillTime;

        public override void Initialize()
        {
            SetStartDate(2013, 10, 7);
            SetEndDate(2013, 10, 7);
            _spy = AddEquity("SPY", Resolution.Minute).Symbol;
            EnableWLTransactions(new WLTransactionOptions(new WLPortfolioRules(StartingCapital: 100000m)));
        }

        protected override void Initialize(BarHistory bars)
        {
        }

        protected override void Execute(BarHistory bars, int idx)
        {
            if (_queued || bars.Symbol != _spy)
            {
                return;
            }

            var time = bars.DateTimes[idx];
            if (time.Hour != 9 || time.Minute != 32)
            {
                return;
            }

            _queued = true;
            QueueWLTrade(bars, new WLTradeIntent(
                WLIntentSide.Entry,
                TransactionType.Buy,
                OrderType.Market,
                1m,
                BracketStopLoss: 144.64m,
                BracketTakeProfit: 144.70m,
                Tag: "wl-cross"));
        }

        public override void OnOrderEvent(OrderEvent orderEvent)
        {
            base.OnOrderEvent(orderEvent);
            if (orderEvent.Status != OrderStatus.Filled)
            {
                return;
            }

            var order = Transactions.GetOrderById(orderEvent.OrderId);
            if (order?.Type == OrderType.StopMarket)
            {
                _stopFilled = true;
                _firstProtective ??= OrderType.StopMarket;
                _protectiveFillTime = orderEvent.Time;
            }

            if (order?.Type == OrderType.Limit)
            {
                _targetFilled = true;
                _firstProtective ??= OrderType.Limit;
                _protectiveFillTime = orderEvent.Time;
            }
        }

        public override void OnEndOfAlgorithm()
        {
            Ensure(_queued, "The 09:32 signal was not seen.");
            Ensure(_stopFilled, "The crossed bar did not fill the stop.");
            Ensure(_firstProtective == OrderType.StopMarket,
                $"Expected the stop to win the dual touch, observed {_firstProtective?.ToString() ?? "none"}.");
            // Both this bar and the dispatch bar span both levels. Pin the bar actually used so
            // stop-first is proved on a real dual-touch bar rather than by an unspecified bar.
            Ensure(_protectiveFillTime == new DateTime(2013, 10, 7, 9, 34, 0).ConvertToUtc(TimeZones.NewYork),
                $"Expected the protective fill on the 09:34 bar, observed {_protectiveFillTime:O}.");
            base.OnEndOfAlgorithm();
        }

        public bool CanRunLocally => true;
        public List<Language> Languages => new() { Language.CSharp };
        public long DataPoints => 795;
        public int AlgorithmHistoryDataPoints => 0;
        public AlgorithmStatus AlgorithmStatus => AlgorithmStatus.Completed;
        public Dictionary<string, string> ExpectedStatistics => new()
        {
            { "Total Orders", "3" },
            { "Total Fees", "$2.00" },
            { "OrderListHash", "7d82a2d90afb3bff3de6c6b94b00f389" }
        };

        private static void Ensure(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }

    /// <summary>
    /// A NextRealOpen market order is sized on the dispatch open and must fill on that same bar.
    /// </summary>
    public sealed class WLPhase4TransactionsNextOpenRegressionAlgorithm : WLStrategyBase, IRegressionAlgorithmDefinition
    {
        private Symbol _spy;
        private bool _queued;
        private bool _filled;
        private DateTime _fillTime;
        private decimal _fillPrice;

        public override void Initialize()
        {
            SetStartDate(2013, 10, 7);
            SetEndDate(2013, 10, 7);
            _spy = AddEquity("SPY", Resolution.Minute).Symbol;
            EnableWLTransactions(new WLTransactionOptions(new WLPortfolioRules(StartingCapital: 100000m)));
        }

        protected override void Initialize(BarHistory bars)
        {
        }

        protected override void Execute(BarHistory bars, int idx)
        {
            if (_queued || bars.Symbol != _spy)
            {
                return;
            }

            var time = bars.DateTimes[idx];
            if (time.Hour != 9 || time.Minute != 31)
            {
                return;
            }

            _queued = true;
            QueueWLTrade(bars, new WLTradeIntent(
                WLIntentSide.Entry,
                TransactionType.Buy,
                OrderType.Market,
                1m,
                BasisPrice: WLBasisPrice.NextRealOpen,
                Tag: "wl-next-open"));
        }

        public override void OnOrderEvent(OrderEvent orderEvent)
        {
            base.OnOrderEvent(orderEvent);
            if (orderEvent.Status == OrderStatus.Filled
                && Transactions.GetOrderById(orderEvent.OrderId)?.Tag == "wl-next-open")
            {
                _filled = true;
                _fillTime = orderEvent.Time;
                _fillPrice = orderEvent.FillPrice;
            }
        }

        public override void OnEndOfAlgorithm()
        {
            Ensure(_queued, "The 09:31 signal bar was not seen.");
            Ensure(_filled, "The next-open entry did not fill on the dispatch bar.");
            Ensure(_fillTime == new DateTime(2013, 10, 7, 9, 32, 0).ConvertToUtc(TimeZones.NewYork),
                $"Unexpected fill time {_fillTime:O}.");
            // Algorithm bar 09:32 is the 09:31 file bar; its open is 144.799016702 adjusted.
            Ensure(Math.Abs(_fillPrice - 144.799016702m) < 0.000001m,
                $"Unexpected fill price {_fillPrice}.");
            base.OnEndOfAlgorithm();
        }

        public bool CanRunLocally => true;
        public List<Language> Languages => new() { Language.CSharp };
        public long DataPoints => 795;
        public int AlgorithmHistoryDataPoints => 0;
        public AlgorithmStatus AlgorithmStatus => AlgorithmStatus.Completed;
        public Dictionary<string, string> ExpectedStatistics => new()
        {
            { "Total Orders", "1" },
            { "OrderListHash", "720402b94d1c5879ef4815fcd7a9d7c1" }
        };

        private static void Ensure(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}