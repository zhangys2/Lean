# WL-style C# strategy adapter

`QuantConnect.Algorithm.WLStyle` provides a per-symbol, per-bar API over Lean's
existing `QCAlgorithm` lifecycle. It is a clean-room adapter, not a WealthLab
runtime and does not promise binary or arbitrary source compatibility.

Derive a strategy from `WLStrategyBase`, implement `Initialize(BarHistory)` and
`Execute(BarHistory, int)`, and use `BarHistory` plus `TimeSeries` for the
delivered bars. Lean's `PlotIndicator` remains available through
`QCAlgorithm`; `PlotTimeSeries` plots the current value of a history-aligned
series through Lean's chart pipeline. `WLSeries` creates native Lean-backed
SMA, EMA, RSI, ATR, Bollinger Bands, MACD (MACD, signal, histogram), ADX
(ADX, +DI, -DI), and Stochastic (fast %K, slow %K, slow %D)
series. Indicators consume each delivered bar once, including fill-forward bars,
and expose values when the native indicator is ready; every output of a
composite (all three MACD, ADX, and Stochastic outputs) stays NaN until the
whole indicator is ready, even if that component is ready earlier. `AddParameter` reads
values through `GetParameter`, so Lean's existing parameter overrides remain
the source of values. The declared minimum, maximum, and step validate
overrides locally. After a completed discovery backtest, a strategy may call
`ExportWLParameters(path, options)` from `BacktestComplete` to write a standalone
Lean optimizer config fragment using the registered ranges and native
`GridSearchOptimizationStrategy`. The export rejects empty or inconsistent
discovery, invalid optimizer objectives, CLI-incompatible parameter names, and
Cartesian grids above `MaximumGridRuns`; it never edits the caller's base
config. The strategy helper exports every registered range as an enabled step
dimension because `WLParameterRange` and `AddParameter` have no enabled flag;
callers of `WLParameterExport.Write` can set `Enabled = false` to fix a
dimension at its declared default (`min = max = default`), even when that
default lies off the enabled step grid. Declarations must remain identical
across symbols and data windows; declare unconditional parameters in regular
`Initialize()` when possible. Run optimization with the generated fragment
merged into a separate Lean config. `minStep` equals `step`; Euler search is
not exported as a presumed match for WealthLab's undocumented shrinking-window
schedule.

Each symbol has independent history and initialization state. `Initialize`
receives its first bar already appended; `Execute` receives the index of the
latest appended bar. `PreExecute` sees histories before the current slice is
appended, and `PostExecute` sees them afterward. Bars are processed in the
slice's collection order. A missing symbol bar adds no history row; a Lean
fill-forward bar is included and marked in `BarHistory.FillForward`. Fill-forward
bars also update streaming indicators and invoke `Execute`; check the current
flag before making decisions from a stale bar. A series can only be indexed
through its current history count, so it does not expose future bars.

## Orders and positions

`PlaceTrade` requires a positive decimal quantity on every call. `TransactionType`
sets direction; there is no implicit quantity or strategy-level sizing policy.
Market, limit, stop-market, stop-limit, market-on-open, and market-on-close
orders use Lean's native order tickets, fill models,
brokerage model, fee model, and portfolio accounting. Market orders are marked
asynchronous, but Lean's backtesting transaction handler processes the request
and scans orders synchronously during the submission call. The adapter's
signal-bar marker prevents a same-bar fill; the next real bar's scan may fill
the order at that bar's open. Do not assume backtest order submission is
nonblocking.

Market orders use an adapter fill-model wrapper to fill at the open of the next
non-fill-forward TradeBar, applying Lean's configured slippage model. Limit,
stop-market, and stop-limit orders use the security's configured native fill
model on the next real bar. For stop-limit, `stopPrice` is the trigger and
`price` is the limit; it shares the one-real-bar expiry rule. Stop-market uses
`price` as its stop trigger. Lean scans that bar before `OnData`; if the order
is still open,
the adapter requests cancellation in that bar's callback before the following
bar can be scanned. This remains true across sessions: a market order submitted
on the last real bar of a session fills at the open of the next session's
first real bar, with a fill time on that next day. For limit and stop-market
orders, that first real bar of the next session is the single eligible bar and
counts toward expiry; Lean scans it for a fill before the adapter cancels an
untouched order in that bar's callback. Fill-forward bars extend history and
invoke `Execute`, but are not eligible for fills or expiration (Lean does not
cache fill-forward bars, so the fill model sees the last real bar, which is not
later than the order's submission time). The fill model's `IsFillForward` check
is kept as a defence only; the engine cannot reach it. A missing
symbol bar does not advance its history or expiry. When a tradable bar gaps
through a stop, the native fill model applies its stop-market gap pricing; a
marketable limit uses the native limit fill price. Slippage, fees, buying power,
and brokerage restrictions remain Lean behavior.

Market-on-open and market-on-close orders map directly to Lean's corresponding
native order types and are not subject to adapter one-bar expiry. Lean controls
their eligible session open/close and submission cut-offs: an MOO submitted
before a weekend or holiday remains pending until the next session open. Lean
rejects a market-on-open order submitted while the regular session is open
(unless the symbol has only daily data) and returns an invalid ticket; the adapter
does not pre-check this. Submit it from the session's closing bar or from an
extended-hours bar. A
MOO submitted on a date with no session has no `Execute` call to submit it.
Lean rejects a market-on-close order submitted after its configured cutoff;
the adapter does not defer it.

`ClosePosition`, `HasOpenPosition`, and `OpenPositions(bars)` read current Lean
holdings for that symbol, not order intent. `LastPosition(bars)` is Lean's most
recently closed trade for that symbol, generated from fills; it is `null` until
that symbol has a closed trade. Partial fills, trade grouping, and realized
accounting follow Lean's trade builder. The adapter wraps the security fill
model only for orders submitted by `PlaceTrade`; all other orders continue
through the configured native fill model unchanged. It copies only
`DefaultOrderProperties.TimeInForce`; extra fields from a
brokerage-specific order-properties subclass are not preserved. The wrapper
captures the security's current fill model on the first `PlaceTrade` call for
that symbol. Call `SetFillModel` before the first adapter trade; calling it
afterward replaces the adapter wrapper, and later adapter orders then use
Lean's native same-bar timing. These next-bar and one-bar limit/stop rules are
backtest adapter semantics; they do not guarantee live brokerage execution or
timing.

## Portfolio strategies

Use `Execute` to collect per-symbol signals and `PostExecute` to coordinate
them after all bars in the current slice have been appended. `Execute` runs
symbol by symbol and is not a cross-symbol barrier: while one symbol's
`Execute` runs, a later symbol's history may still lack the current bar even
though Lean's security cache already holds it. Do not compute a cross-symbol
signal or submit a pairs leg from `Execute`.

A rotation can rank the latest aligned, real bars in `PostExecute` and submit
target changes there. For cross-symbol strategies, compare each history's
latest `DateTimes` and skip fill-forward or stale symbols.

`Portfolio`, `OpenPositions`, and `ClosePosition` see filled holdings only.
`PostExecute` can allocate a portfolio-level exposure cap, but the strategy
must count its own pending orders (for example through
`Transactions.GetOpenOrderTickets()`); otherwise a repeated signal can stack a
second order, and `ClosePosition` does nothing for an entry that has not filled.
Pairs can submit both legs from one `PostExecute` call when both real bars are
aligned. The legs are separate Lean orders, not an atomic fill: each leg needs
its own next real bar, so a market leg on an untraded symbol fills later at a
different price, and limit or stop legs expire independently, which can leave
one leg filled and the other canceled. Check both legs' fills and unwind or
complete the pair yourself.

For a symbol with only daily data, Lean converts a market order submitted while
the market is closed (including from the bar ending at the close) into a
market-on-open order, so it follows market-on-open rules and fills at the next
session open.

## Runnable example

`Algorithm.CSharp.WLStyle.SmaCrossWLStyle` demonstrates a per-bar SMA crossover
with Lean optimizer parameters `Fast` and `Slow`. It submits an explicit one-share
buy on a bullish cross and closes the actual filled holding on a bearish cross.
Run it with the normal C# Launcher by setting `algorithm-type-name` to
`SmaCrossWLStyle`; for example, `--parameters Fast:8,Slow:25` overrides the
defaults. The example's dates and SPY subscription are a small local-data smoke
scenario, not a recommendation or a new sizing policy.

## Example: dual momentum

`Algorithm.CSharp.WLStyle.DualMomentumRotationWLStyle` ranks SPY, QQQ, and IWM
by trailing 12-month adjusted return at each month end, holds the strongest
positive-return ETF, and otherwise stays in cash. It reimplements the rules in
Gary Antonacci, “Risk Premia Harvesting Through Dual Momentum” (2013,
[SSRN 2042750](https://papers.ssrn.com/sol3/papers.cfm?abstract_id=2042750));
it uses ETF proxies plus cash, not the paper's MSCI indices or Treasury bills.

Rule details and limits of this example:

- Returns compare Lean's default adjusted (split- and dividend-adjusted) daily
  closes: the last real close of the decision month against the last real close
  of the same month a year earlier. This approximates total return.
- The absolute-momentum test is a 12-month return above zero, because cash earns
  nothing in this backtest; the paper compares against Treasury-bill returns.
  Ties go to the earlier symbol in the order SPY, QQQ, IWM.
- The decision runs after the close of each month's last session. Lean converts
  the market orders to market-on-open orders. The old holding is exited first,
  and the new entry is submitted only after the exit fills, so it fills one
  session later.
- The local QQQ daily file has no bars from 2004-12-01 to 2011-03-22. QQQ is
  excluded from the decisions for December 2004 through February 2012, so those
  months rank only SPY and IWM.
- Positions are one share, so the statistics are not a performance estimate.
  The final decision submits an MOO for 2021-04-01, after the data ends, so it
  never fills (76 orders, 75 fills).

## Example: Bollinger squeeze

`Algorithm.CSharp.WLStyle.BollingerSqueezeWLStyle` buys one share of SPY when daily
Bollinger bandwidth makes a 126-session low and the close is inside the bands.
It reimplements the principles in John Bollinger, *Bollinger on Bollinger Bands*
(2001), and his public [Bollinger Band Rules](https://www.bollingerbands.com/bollinger-band-rules),
rules 6–9 and 19. The stop, limit, window, and exit below are an explicit
adaptation of those principles for this adapter. No strategy code was copied.

Rule details and limits of this example:

- Bands are Lean's BB(20, 2) on the close, and ATR is Lean's Wilder ATR(14), both
  through `WLSeries`. Bandwidth is `(Upper − Lower) / Middle`. Lean's own
  bandwidth series multiplies that ratio by 100, so the example does not use it.
  A setup needs the current bandwidth to equal the minimum of the last 126
  delivered values, including itself: an earlier tie in that window still counts.
  The close is inside only when it is strictly between the bands.
- The entry is a one-share buy stop-limit. The stop is the signal bar's high plus
  one equity tick, from Lean's price-variation model ($0.01 when that high is at
  least $1). The limit is the stop plus half an ATR. Lean's brokerage model then
  rounds that limit to the equity tick. The adapter cancels the
  order if it is still open after the next real bar. A triggered order fills only
  when Lean's native stop-limit model can fill it within the limit.
- A filled long exits on a later real close below the middle band, submitted as a
  market order for the actual holding. The fill bar itself is not an exit bar.
  On daily data Lean converts that market order into a market-on-open order.
- The example trades raw SPY daily bars from `Data/equity/usa/daily/spy.zip`,
  from 2000-01-03 through 2021-03-31, with 126 warm-up sessions. Bandwidth is
  not available until BB(20) is ready, so the first bar that can have 126
  bandwidth values is after that warm-up. No new entry is submitted while a
  long position or a strategy order is open. The position is one share, so the
  statistics are not a performance estimate. Over this sample the example
  submits 78 stop-limits: 37 fill, 33 are canceled untouched after one real
  bar, and 8 trigger without filling inside the limit. All 37 exits fill.

## Phase 4: WealthLab parity

Phase 4 adds opt-in pieces that aim for functional parity with WealthLab 8's
**published** position-sizing, portfolio/NSF, and optimizer-parameter docs. It is
still a clean-room adapter: no WealthLab binaries, source, assets, or logins.
Defaults keep Phase 1–3 behavior and their pinned `OrderListHash` values.

### Position sizers (T2)

`WLPositionSizing` implements amount-based modes documented by WealthLab's public
[PositionSize](https://www.wealth-lab.com/Support/ApiReference/PositionSize) /
[PositionSizer](https://www.wealth-lab.com/Support/ExtensionApi/PositionSizer)
material: `Quantity`, `FixedValue`, `PercentEquity`, and `MaxRiskPercent`.

**WL-documented:** percent-of-equity and max-risk formulas that divide a dollar
budget by basis (or by `abs(basis − stop)` for risk).

**Our convention:** sizers are pure math; call `Calculate` then `Constrain`, then
pass the unsigned quantity to `PlaceTrade` (explicit quantity remains mandatory).
There is no implicit strategy-level sizing until a future transaction layer opts
in. Margin factor never multiplies equity size. Risk sizing requires an explicit
stop on the correct side of the basis; it does not place that stop for you.

```csharp
var qty = WLPositionSizing.Calculate(
    new WLSizeRule(WLSizeMode.MaxRiskPercent, riskPct),
    new WLSizeContext(WLTradeSide.Long, equity, cash: null, basis, riskStop: stop));
qty = WLPositionSizing.Constrain(qty, lotSize: 1m, roundLotSize: null, null, null);
PlaceTrade(bars, TransactionType.Buy, OrderType.Market, qty);
```

### Portfolio rules and NSF (T3)

`WLPortfolioRules` / `WLPortfolioAdmission` cover starting capital, a margin
overlay factor, max open positions, and per-bar signal/entry caps. NSF is counted
only for buying-power and max-open rejections (see public WL NSF discussions).

**WL-documented:** starting capital, leverage-style capacity, and “not sufficient
funds” when an entry cannot be taken.

**Our convention:** admission is opt-in and fed by the strategy (Lean holdings +
pending reservations via `RestorePending`). Exits never become NSF. Retention of
NSF rows never changes Lean holdings. Settled-cash and other native buying-power
failures stay broker vetoes, not NSF. Call `Apply(algorithm)` after securities
exist so capital/leverage are applied once.

### Optimizer parameter export (T6)

`AddParameter` still validates locally through `GetParameter`. After a completed
discovery backtest, `ExportWLParameters` writes a standalone Lean
`GridSearchOptimizationStrategy` config fragment from the registered ranges.

**WL-documented:** named parameters with min/max/step used by an exhaustive grid.

**Our convention:** export is opt-in from `BacktestComplete`; it never edits the
caller's base config; disabled dimensions fix at the declared default;
`minStep = step`; CLI-incompatible names are rejected. Euler/shrinking schedules
are not claimed as WealthLab matches.

### Runnable demo

`Algorithm.CSharp.WLStyle.WLParityDemo` runs SPY/QQQ/IWM daily from 2010-01-01
through 2020-12-31. Each month-end it ranks eligible names by `lookback` return
and keeps the top two as pending candidates. If a holding must change, the exit
is submitted first; the intended entry and the second candidate's NSF admission
run only on a later bar after the exit has filled and the book is flat. The
month is stamped after that attempt finishes. Runtime statistics record the
decision date, actual exit fill and actual entry fill for each completed
transition (76 in the pinned run).

**QQQ data hole (documented deviation):** the bundled `qqq.zip` has no bars
from 2004-11-30 through 2011-03-22. Early ranks therefore contain only SPY and
IWM; the first NSF is IWM under `MaxOpen`, not a three-name comparison. QQQ
first becomes rank-eligible on 2011-04-29 in the pinned run. The 2010 start is
kept so the documented hand check still applies.

**End handling:** the last decision month is 2020-11. No exit is submitted in
December 2020, because a market-on-open exit on the final session could not
fill inside the sample; the December holding is simply marked to market.
This is a demo convention, not a WealthLab rule.

The admitted name is sized with `MaxRiskPercent` (`riskPct` / `stopPct`);
`MaxOpenPositions = 1` makes the second candidate NSF. `riskPct`, `stopPct` and
`lookback` are exported to a run-local path (override with the
`wl-parity-export-path` config key); no shared profile file is deleted. The
pinned run has 77 admitted entries, 77 NSF events, `OrderListHash`
`89116a398c2d4a5c9ad345784daed23c`, and a first SPY entry of 465 shares from
the adjusted 2010-01-29 close `85.97480958` with a 5% stop. The hand-check log
prints the session date (2010-01-29), not the Friday bar's end timestamp.

## Per-symbol Studio chart artifacts (P5-F)

Chart capture is opt-in for any `WLStrategyBase` backtest and is controlled only
by Lean parameters. No parameter means no capture: no histories are copied, no
indicator is created, no object-store key is written, and the existing regression
pins are unchanged. A present but malformed value fails fast and names its key.
All keys are backtest-only; supply them only to UI-launched or local backtests.

| Key | Value | Effect |
| --- | --- | --- |
| `wl-charts` | exactly `true` or `false` (case-insensitive) | Master switch. Absent or `false` is off; any other value is rejected. |
| `wl-charts-symbols` | comma-separated equity tickers matching `^[A-Z0-9][A-Z0-9.\-]{0,15}$`, no duplicates | Required when enabled. Only these symbols get artifacts; a configured symbol with no delivered bars gets a `missing` artifact instead of invented data. |
| `wl-charts-start` | local `yyyy-MM-dd` or `yyyy-MM-ddTHH:mm:ss` | Optional inclusive lower boundary; a date-only value starts at 00:00. Cannot precede the run's start date. |
| `wl-charts-end` | local `yyyy-MM-dd` or `yyyy-MM-ddTHH:mm:ss` | Optional inclusive upper boundary; a date-only value includes the whole day. Cannot extend past the run's end date. |
| `wl-charts-max-points` | integer 1–100000 (default 20000) | Combined bar + marker + emitted indicator-value budget per symbol. Exceeding it stops appending bar/indicator points and records a `truncated` / `over-budget` notice instead of exhausting memory. Real fill markers are never dropped. |
| `wl-charts-indicators` | comma subset of `SMA`, `EMA`, `BB`, `RSI`, `MACD`, `ATR` | Optional bounded visualization series. Absent means no indicators. Fixed Lean-native parameters: SMA(20), EMA(20), BB(20,2), RSI(14), MACD(12,26,9), ATR(14, Wilder). |

Bars come from the adapter's per-symbol `BarHistory`, which is appended by the
existing lifecycle. `timeLocal` is the bar's **end** time in the security's
exchange time zone (the same time Lean uses for chart points); `timeUtc` is the
same instant in UTC. OHLCV and the fill-forward flag are index-aligned with that
history. Only bars whose end time is inside the configured range are emitted.
Bars delivered before the lower boundary (warm-up bars) are still fed to the
indicators so they warm up with the same data as the run, but they never appear
in the artifact and are never emitted as indicator values. Indicators are pure
Lean-native indicator instances (`SimpleMovingAverage`,
`ExponentialMovingAverage`, `BollingerBands`, `RelativeStrengthIndex`,
`MovingAverageConvergenceDivergence`, `AverageTrueRange`); values stay absent
until Lean reports the indicator ready. Nothing computed here is returned to
`Execute`, `PostExecute`, order sizing, or any other strategy code, and this is
not a WealthLab numerical-parity claim. Composite families emit three named
component series: `BBUpper`/`BBMiddle`/`BBLower` and
`MACD`/`MACDSignal`/`MACDHistogram`.

Markers are read from the engine's real `OrderTicket.OrderEvents` with status
`Filled` or `PartiallyFilled` for the configured symbol and time range. They
carry the order id, unique event id, local/UTC time, side, quantity, fill price,
order type, status, tag and fee. No signal is recomputed and submitted-but-unfilled
orders never produce a marker. Markers are sorted by UTC time, then order id and
event id, so the JSON is deterministic; they are retained even when the bar
budget truncates the price series.

Points are accumulated in memory during the run and serialized exactly once
from the single `FinalizeWLStudioCharts()` call in `OnEndOfAlgorithm()`. The
object-store key is `wl-studio-chart/<symbol>.json` (the ticker is the only
variable part). One `SaveString` per configured symbol occurs at run end; no
growing artifact is rewritten on any bar. With P5-B's per-run object-store root
of `<run>/storage`, Studio reads the artifact from
`<run>/storage/wl-studio-chart/<symbol>.json`.

### Proposed artifact contract (v1, subject to Studio P5-F API review)

```json
{
  "schemaVersion": 1,
  "symbol": "SPY",
  "symbolId": "SPY R735QTJ8XC9X",
  "resolution": "Minute",
  "status": "complete",
  "range": {
    "startLocal": "2013-10-07T00:00:00",
    "endLocal": "2013-10-07T23:59:59.9999999",
    "timeZone": "America/New_York"
  },
  "budget": {
    "maxPoints": 20000,
    "usedPoints": 767,
    "barCount": 390,
    "markerCount": 2,
    "truncated": false
  },
  "notices": [],
  "bars": [
    {
      "timeLocal": "2013-10-07T09:31:00",
      "timeUtc": "2013-10-07T13:31:00Z",
      "open": 144.799016702,
      "high": 144.799016702,
      "low": 144.799016702,
      "close": 144.799016702,
      "volume": 100,
      "fillForward": false
    }
  ],
  "markers": [
    {
      "timeLocal": "2013-10-07T09:32:00",
      "timeUtc": "2013-10-07T13:32:00Z",
      "orderId": 1,
      "eventId": 2,
      "symbol": "SPY",
      "side": "Buy",
      "quantity": 1,
      "fillPrice": 144.79,
      "fillPriceCurrency": "USD",
      "orderType": "Market",
      "status": "Filled",
      "tag": "studio-chart-entry",
      "fee": 2.0,
      "feeCurrency": "USD"
    }
  ],
  "indicators": [
    {
      "name": "SMA",
      "parameters": "SMA(20)",
      "series": [
        {
          "name": "SMA",
          "parameters": "SMA(20)",
          "values": [
            { "timeLocal": "2013-10-07T09:50:00", "timeUtc": "2013-10-07T13:50:00Z", "value": 144.12 }
          ]
        }
      ]
    }
  ]
}
```

`status` is `complete`, `missing` (configured symbol never delivered a bar in
the range) or `truncated` (bar/indicator budget exhausted). A `notices` entry
with `kind: "missing"` or `kind: "truncated"` explains the non-complete state;
`truncated` carries `reason: "over-budget"`, `maxPoints` and `droppedBars`.
Indicators are an empty array when no indicator key is supplied, and a family's
series are omitted entirely until Lean reports them ready.

The Studio API/UI side (`WLStyle.Studio/MarketData/`, `Api/MarketData*.cs`,
`wwwroot/market-chart/`) is deferred until P5-B lands and is not part of this
engine-side change. This section is a proposed wire contract for that owner,
not an edit to `StudioResultDocument` v1.
