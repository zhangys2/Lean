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

## ScoreCard trade excursions (T9)

Every row of the ScoreCard `closed-trades.json` artifact carries the maximum
adverse excursion (MAE) and maximum favourable excursion (MFE) of that trade.
They are `Mae` and `Mfe` in account currency and `MaePercent` and `MfePercent`
as percentage points of the entry price. With a security, the entry and exit
fill prices always seed both extremes, so a trade that saw no delivered bar
still stores numbers: `Mae` is the adverse move from the entry fill to the
exit fill (0 when the entry was the worst price). Null `Mae` and `Mfe` occur
only when that symbol has no security, so there is no multiplier or conversion
rate. A recorded 0 is a real excursion. An older artifact that predates these
fields omits the keys; that absence is not a 0. `MaePercent` and `MfePercent`
are also null when `EntryPrice` is not positive.

**Definition.** `Mae` is the worst and `Mfe` the best unrealized move away from
`EntryPrice` that the position actually saw while it was open, gross of fees:

- Long: `Mae = |Qty| × multiplier × conversionRate × (min − EntryPrice)`,
  `Mfe = |Qty| × multiplier × conversionRate × (max − EntryPrice)`.
- Short: the same with `max` for `Mae` and `min` for `Mfe`, which the side sign
  makes non-positive and non-negative in both cases.
- `MaePercent` and `MfePercent` are the same price moves as
  `100 × (price − EntryPrice) / EntryPrice`, signed the same way, and stay null
  when `EntryPrice` is not positive (`Mae` and `Mfe` are still reported).

`min` and `max` run over a price set that always contains the entry and exit
fill prices and, in addition, the low and high of every delivered trade bar the
position was open for. Fees are excluded, so `Mae` can be smaller in magnitude
than the reported net loss of the same trade.

**Which prices count, and why there is no look-ahead.** Lean stamps every fill at
`Security.LocalTime`, which is the end of the bar the fill happened in, but the
fill *price* comes from a point of that bar that depends on the order type:

| Fill | Priced at | Where the position was open |
| --- | --- | --- |
| market (`EquityFillModel.MarketFill`) | the security price, i.e. the bar's close | the whole bar |
| market on close (`MarketOnCloseFill`) | `tradeBar.Close` | the whole bar |
| market on open (`MarketOnOpenFill`) | `tradeBar.Open`, still stamped at the bar's end | an entry from the bar's open; an exit ends at its open |
| stop, limit, trailing | a price inside the bar, at an unknown time | not attributed — the bar is dropped rather than guessed |

The window therefore starts and ends at the instant the fill model implies, not
at the stamp, and a bar counts only when its whole interval sits inside it:

| Bar | Counted? | Reason |
| --- | --- | --- |
| entry bar, end-priced or interior fill | no — entry price only | the whole bar printed while the position was still flat |
| entry bar, market-on-open fill | yes, full low and high | the position was open from the bar's open |
| interior bars | yes, full low and high | fully inside the holding window |
| exit bar, end-priced fill | yes, full low and high | every price in it printed at or before the exit fill |
| exit bar, market-on-open or interior fill | no — exit price only | the bar printed after the position was closed, or at an unknown time |
| bar straddling either boundary | no | part of it belongs to flat time; not guessed at |
| fill-forward bar | no | repeats the previous prices, adds nothing new |

In code the test is `bar.StartTimeLocal >= entryBoundary` and
`bar.EndTimeLocal <= exitBoundary` in the security's exchange time zone, where a
market-on-open boundary is the start of the bar that ends at the stamp, and an
interior exit boundary is that bar's start as well so the bar is excluded. The
excursion never uses a price from outside the holding window, so a daily
market-on-open exit no longer contributes the rest of its day. This window is
intentionally narrower than the `BarsHeld` count, which keeps its own pinned
convention.

**Edge cases the same rule covers.**

- *Same-bar entry and exit*: no bar is fully inside the window, so both extremes
  come from the two fill prices. A round trip that closes at its entry price
  reports `0` for both, not a range it never held.
- *Partial exits*: each exported row is one fills-derived slice of the position
  with its own exit stamp, so the row that closed early measures only the bars
  up to that earlier exit; the remaining row keeps its own, longer window.
- *Gaps and missing bars*: with no bar in the gap the window simply contributes
  nothing; the fill prices still bound both extremes, so no excursion is missing
  and no interpolation is invented.
- *Reversals*: a fill that flips the net position closes one row and opens the
  next in the same bar. The closing row is measured against the old hold, and the
  new hold starts its own window at that bar, as every open position does.
- *Multi-symbol trades*: the bars of the first symbol in the row are used, the
  same representative symbol as the row's entry basis and bars held.
- *Out-of-order or duplicated bars*: a bar is only kept when it is newer than the
  retained one, so a repeated or stale bar cannot widen an excursion.
- *Unknown or absent order records*: a fill whose order cannot be classified
  attributes no bar range (`BarInterior`), which can only understate an excursion
  and never invents one.

Excursions are per trade and per artifact row. They add no `WL_*` summary
statistic and change no existing metric, so pinned `OrderListHash` values and
the summary statistics of earlier runs are unaffected. They are also not Lean's
own `Trade.MAE`/`Trade.MFE`, which are derived from fills only and do not see
bar extremes; a consumer comparing the two should expect them to differ.

**Retained state and cost.** `WLScoreCardExcursionWindow` keeps the bars of one
open hold per symbol. A symbol that is flat retains nothing, and the window is
dropped when its position closes, so the retained bars are bounded by the open
holds rather than by the length of the run. A hold ends only when the units open
before a slice are gone or the net position flips: a pyramid is one hold of its
total size, so closing one of its tranches keeps the window and the bars the
tranche still open will need. Each delivered bar is folded once
into running low and high, so the per-bar cost is one fold. A closing row is
constant work when it entered at the window's episode start and closed on the
newest bar; it otherwise scans its own window, which is what a pyramided slice
(its own later entry) or a row converted after its window moved on needs. The
window's bars are also the sequence `BarsHeld` counts, so bars held keeps its
pinned meaning.

This is a bound on the excursion path, not a claim that a whole backtest is
linear: `TradeBuilder.ClosedTrades` returns a copy of the entire closed-trade
list, and the sampler still reads it once per sampled slice, so per-slice cost
keeps that pre-existing term proportional to the number of closed trades.

## ScoreCard order sources (T10)

Every row of `closed-trades.json` may also carry `EntrySource` and `ExitSource`:
`{File, Line}`, the strategy source location that placed the first entry order
and the last closing order of that row. A Studio run then shows the place as
text (`SmaCrossWLStyle.cs:42`) in the Trades table and the trade inspector. This
is a note about a fill, not a link: nothing here opens the editor or navigates.

**Where the location comes from.** The order helpers take optional
`[CallerFilePath]` and `[CallerLineNumber]` parameters, so the compiler passes
the *caller's* file and line and no caller has to write them:

- `PlaceTrade(...)` and `ClosePosition(...)`, and `QueueWLTrade(...)`, which
  forwards its own caller's location to the intents it queues. `PlaceTrade`
  overloads forward the parameters they were given, so a location is the line a
  strategy itself wrote.
- A queued intent passes its location to every order it submits, including
  deferred and re-sized submissions, and to the protective bracket children that
  intent's parent fill creates.
- An omitted argument uses the compiler's location; an explicit argument is
  used instead, and only its file name is recorded, after the name check
  described under "What is published".
  Python, reflection, a non-positive line and an empty path record nothing.

**Where it is kept.** In a strategy-private `ConcurrentDictionary<int,
WLOrderSource>` keyed by order id. The location never enters the order tag, the
order properties, `OrderListHash`, the statistics, the order events or any other
existing output: it is not part of an order at all, only of the report the
ScoreCard writes afterwards. The dictionary is written on the submitting thread
and the order-event thread, and the record for a given order id is written once
(the first writer wins), so a repeated event cannot move a row to another line.

**What is published.** Only `Path.GetFileName` of the recorded path and the
line number, and only for an order this strategy placed through one of those
helpers, and only when the name passes the same rule the Studio importer
applies to artifact file names (`IsPlainFileName` in
`WLStyle.Studio/Results/ResultImporter.cs`): a name it would reject - too long,
`.` or `..`, a leading or trailing space, an unpaired surrogate, a separator or
a listed lookalike, a control, format, private-use or unassigned character - is
recorded as no source, so a run of this build never writes a name that makes
the closed-trades section unavailable. A row whose first entry or last closing
order has no record (a liquidation, a framework order, an order from another
file path) reports no source rather than a guess. The directory a build ran in
can therefore never appear in an artifact. The recorded label is the base name
the compiler supplied for the call site, which a `#line` directive can change:
it is a label for a human reader, not a trust boundary, and nothing downstream
opens or resolves it.

**Cost.** One small record per order this strategy places, kept for the run.
It is not pruned, and it is dwarfed by the closed-trade list the same report
already materialises.

## Per-symbol Studio chart artifacts (P5-F)

Chart capture is opt-in for any `WLStrategyBase` backtest. When `wl-charts` is
absent the end-of-run path is one null check: no capture object, indicator,
parameter lookup or object-store write is created, and deterministic outputs are
unchanged. Chart switches are read **only** from the algorithm's own parameter
map (`GetParameter`); process-global config text is never searched, so an
unrelated parameter value containing the substring `wl-charts` cannot enable or
fail a chart-off run. No input may fail late: every key is validated once in
`PostInitialize`, after the engine has applied job dates and its out-of-sample
cap but before the first bar, and invalid input aborts initialization. All keys
are backtest-only; a supplied `wl-charts` in live mode fails immediately.
Subordinate keys are ignored when the switch is absent or explicitly `false`.

| Key | Value | Default |
| --- | --- | --- |
| `wl-charts` | `true` / `false` (case-insensitive) | absent = off |
| `wl-charts-symbols` | 1–`wl-charts-max-symbols` comma-separated US equity tickers or SID strings (no duplicates) | required when enabled |
| `wl-charts-start` | exchange-local `yyyy-MM-dd` or `yyyy-MM-ddTHH:mm:ss`, inside the run window | run start date at 00:00 |
| `wl-charts-end` | same format, inside the run window | run end date at 23:59:59.9999999 |
| `wl-charts-indicators` | comma subset of `SMA`,`EMA`,`BB`,`RSI`,`MACD`,`ATR` | none |
| `wl-charts-max-bars` | 1–100000 emitted bars per symbol | 2000 |
| `wl-charts-max-markers` | 0–100000 fill markers per symbol | 500 |
| `wl-charts-max-indicators` | 0–200000 indicator values per symbol | 4000 |
| `wl-charts-max-points` | 1–500000 combined points per symbol | 10000 |
| `wl-charts-max-symbols` | 1–64 configured symbols | 8 |
| `wl-charts-max-bytes` | 256–67108864 UTF-8 bytes per artifact | 2097152 |
| `wl-charts-max-run-points` | 1–1000000 combined points for all artifacts | 50000 |
| `wl-charts-max-run-bytes` | 256–268435456 UTF-8 bytes for all artifacts | 8388608 |

Budgets follow one deterministic admission order: **price rows first** (up to
`max-bars` / `max-points`, never dropped for overlays); if the price-only
document exceeds `max-bytes`, binary-search the **longest oldest-first prefix**
that fits (reject when even one bar cannot fit); then **indicator series** only
for surviving bar timestamps (**whole family** or nothing for the remaining
byte/point room); then **markers** with leftover points and bytes. After that
admission, a final UTF-8 measure may shed markers first and then whole indicator
families if the packed document is still over `max-bytes` (never a restore of
earlier overlays). A document that is **still** over `max-bytes` after that is
re-measured **price-only** and may binary-search a **shorter oldest-first prefix**
(reject when even one bar cannot fit). `truncations[].bytes.kept` equals the final size.
`wl-charts-max-indicators` is a single per-symbol total across every family and
component. Tag text is capped at 128 characters. **Every** saved payload counts
toward the run byte budget, including fixed-size `status: "rejected"` documents
(keyed by SID, capped at **512** UTF-8 bytes — the same `RejectionPayloadBytes`
constant the producer and tests assert). Once the run budget cannot admit
another write, the producer saves one fixed-size run-level
`wl-studio-chart/budget-exhausted.json` marker (pre-reserved) and writes nothing
more. Chart I/O or build failures after initialization record
`status: "unavailable"` when possible and never fail the backtest or skip the
final results flush. Run point/byte budgets are charged only after a save that
lands; a failed chart save that writes the fallback `unavailable` document
charges that document's UTF-8 length (0 points).

### Warmup, identity and time

Warmup is tracked independently of the chart window. `OnWarmupFinished`
records the delivered-bar count per symbol; those indices may feed indicators
but are never emitted. Bars outside the inclusive exchange-local chart window
are excluded separately. The configured range is always validated to be inside
the run window, and both boundaries are serialized as exchange-local timestamps
**with their numeric UTC offset** plus authoritative UTC. Local wall times are
converted with NodaTime: unambiguous times use their single mapping, repeated
times use the earlier offset, and skipped times use the earlier resolver result.
This makes DST folds/gaps explicit rather than reconstructed at read time. Fills
carry Lean's authoritative UTC instant and are converted to local for display.

Symbols are resolved to unambiguous US-equity SIDs **during setup**. A
configured entry may be a display ticker or an SID string; aliases that share a
canonical SID (`SPY` and `SPY R735QTJ8XC9X`) are deduplicated to one artifact
before emission and budget accounting. Malformed raw input (for example `A/B`)
fails at Initialize with a field error and is never normalized into a colliding
key. A resolved symbol with no delivered bars produces `status: "missing"` (still
keyed by SID) with no invented bars. Every outcome—including rejections—keeps
`symbolId` / `keyIdentity` as the SID. The object-store key uses the SID:
`wl-studio-chart/<SID>.json` (non-alphanumeric SID characters become `_`).
`symbol` is the display ticker. With P5-B's per-run object-store root this is
`<run>/storage/wl-studio-chart/<SID>.json`.

### Dense ranges and buckets

If the in-range bar count fits `wl-charts-max-bars`, the bucket span is the
smallest observed positive bar interval (the data's native resolution: minute,
hour, or day), so each bucket is one delivered bar. Otherwise the smallest
fixed, local-time-aligned span at least as large as that native interval (up
through 1 day) whose occupancy fits the budget is chosen. Each bucket aggregates first open, maximum high, minimum low,
last close, summed volume and a fill-forward flag (`sourceBars` records how many
bars were merged). Bucket boundaries are aligned by tick division from local
midnight, so they are deterministic. Fill markers are never cut off: each one
keeps its exact UTC/local time, signed fill quantity, price, fee and event
identity. Each marker's `bucketLocal` always references a bucket that exists in
the emitted price series, or is JSON `null` with `attachmentReason:
"no-price-data"` when there is no price series (never a default year-1
timestamp). On the fit path (no downsample), a fill whose timestamp equals a published bar
end attaches with `attachment: "exact"`; otherwise it attaches to the nearest
published bucket with `attachment: "nearest"` and keeps its original timestamp.
On the downsample path, an exact floor match uses `attachment: "exact"`, and a
missing floor (open print, gap, or a dropped candle) uses nearest. Indicator
values are **downsampled by last-ready-value per component per bucket**; they
are not recomputed on aggregated bars. All values are emitted only when the
native Lean indicator is ready after replaying every delivered bar including
warmup.

### Truncation record

`truncations` is an array; an entry exists only when at least one eligible point
was actually dropped. Each entry names the budget (`bars`, `markers`,
`indicators`, `points`, or `bytes`), its `limit`, `kept`, `dropped`, and the
inclusive range covered in both local (with offset) and UTC. For `bytes`,
`kept` is the UTF-8 length of the artifact that is saved (equal to
`budget.usedBytes`, and always `<= max-bytes` when status is not `rejected`);
`dropped` remains a row-count of items removed for the byte gate.
`points.dropped` counts price rows removed for the point cap **and** indicator
values removed for that same point remainder; marker overflows for the point
cap appear on `markers` as well. A pure byte-prefix cut of newest bars does
**not** emit a `bars` truncation (those drops are on `bytes` only). Exact
capacity is not truncation: `kept == limit` with `dropped == 0` leaves the array
empty. When `truncations` is non-empty the root `status` is `truncated` (not
`complete`). Only in-range, post-warmup bars are candidates.

### Exact v1 wire contract

Root object (all field names are exact; `null` means JSON `null`):

| Field | Type | Notes |
| --- | --- | --- |
| `schemaVersion` | int | always `1` |
| `status` | string | `complete`, `missing`, `truncated`, `rejected`, `unavailable`, `budget-exhausted` |
| `symbol` | string | display ticker |
| `symbolId` | string | Lean `Symbol.ID.ToString()` (always set; configured symbols resolve at setup) |
| `keyIdentity` | string | same SID used in the object-store key |
| `resolution` | string or null | `Security.Resolution` when resolved |
| `warmupBars` | int | delivered bars recorded at `OnWarmupFinished` |
| `range.startLocal`, `range.endLocal` | string | `yyyy-MM-ddTHH:mm:ss±HH:mm` exchange local |
| `range.timeZone` | string | NodaTime zone id |
| `range.bucketSpanTicks` | long | fixed aligned bucket span in ticks |
| `budget.*` | int | `maxBars`,`maxMarkers`,`maxIndicators`,`maxPoints`,`maxBytes`,`usedPoints`,`usedBytes`,`barCount`,`markerCount`,`indicatorCount` |
| `truncations[]` | array | exact entries as described above |
| `bars[]`, `markers[]`, `indicators[]` | arrays | may be empty; never fabricated |

Bar row: `timeLocal` (string with offset), `timeUtc` (`...Z`), `open`, `high`,
`low`, `close`, `volume` (each a **canonical decimal string** via
`CultureInfo.InvariantCulture`, never a JSON number), `fillForward` (bool),
`sourceBars` (int). Prices and volume are Lean decimals, never recomputed
signals and never widened through IEEE double on the wire. Consumers must parse
these decimal fields as strings (the importer's canonical-decimal-string
convention); treating them as JSON numbers loses precision.

Marker row: `timeLocal`, `timeUtc`, `orderId` (int), `eventId` (int, unique only
per order; identity is the pair), `symbol` (string), `side` (`Buy`/`Sell`, from
the signed fill quantity), `quantity` / `fillPrice` / `fee` (canonical decimal
strings), `fillPriceCurrency` (string), `orderType` (string or null), `status`
(`Filled` or `PartiallyFilled`), `tag` (string or null, the final ticket tag
truncated to 128 characters), `feeCurrency` (string), `bucketLocal` (string with
offset, or `null`), `attachment` (`exact` / `nearest` / `null`),
`attachmentReason` (string or `null`, e.g. `no-price-data`). Only real non-zero
fills are markers; submitted, canceled and rejected events are not. The
run-level `budget-exhausted` document uses `status: "budget-exhausted"` with
`reason`, `maxRunBytes` and `usedRunBytes`.

Indicator family: `name`, `parameters`, `series[]`; each series has `name`,
`parameters` and `values[]` of `{timeLocal,timeUtc,value}` where `value` is a
canonical decimal string. Composite families emit `BBUpper`/`BBMiddle`/`BBLower`
and `MACD`/`MACDSignal`/`MACDHistogram`.

Example (`wl-studio-chart/SPY_R735QTJ8XC9X.json`, abbreviated):

```json
{
  "schemaVersion": 1,
  "status": "complete",
  "symbol": "SPY",
  "symbolId": "SPY R735QTJ8XC9X",
  "keyIdentity": "SPY R735QTJ8XC9X",
  "resolution": "Minute",
  "warmupBars": 0,
  "range": {
    "startLocal": "2013-10-07T00:00:00-04:00",
    "endLocal": "2013-10-07T23:59:59-04:00",
    "timeZone": "America/New_York",
    "bucketSpanTicks": 600000000
  },
  "budget": {
    "maxBars": 2000, "maxMarkers": 500, "maxIndicators": 4000,
    "maxPoints": 10000, "maxBytes": 2097152, "usedPoints": 393,
    "usedBytes": 61000, "barCount": 390, "markerCount": 2, "indicatorCount": 0
  },
  "truncations": [],
  "bars": [
    {
      "timeLocal": "2013-10-07T09:31:00-04:00",
      "timeUtc": "2013-10-07T13:31:00Z",
      "open": "144.764431638", "high": "144.842248032",
      "low": "144.747139106", "close": "144.773077904",
      "volume": "944284", "fillForward": false, "sourceBars": 1
    }
  ],
  "markers": [
    {
      "timeLocal": "2013-10-07T09:32:00-04:00",
      "timeUtc": "2013-10-07T13:32:00Z",
      "orderId": 1, "eventId": 2, "symbol": "SPY", "side": "Buy",
      "quantity": "1", "fillPrice": "144.799016702",
      "fillPriceCurrency": "USD", "orderType": "Market", "status": "Filled",
      "tag": "studio-chart-entry", "fee": "1", "feeCurrency": "USD",
      "bucketLocal": "2013-10-07T09:31:00-04:00"
    }
  ],
  "indicators": []
}
```

### Chart known limits

- Unfiltered `GetOrderTickets()` / full `OrderEvents` copies for marker scan are
  not streaming-bounded; keep `wl-charts-max-markers` modest on huge ticket books.
- Authoritative bar UTC across DST fold second occurrences is not separately
  stored on the double-backed history path beyond NodaTime's earlier-offset rule.
- A half-day chart window is inclusive exchange-local bounds only; it does not
  consult the exchange early-close calendar by itself.
- Indicator replay still feeds the double OHLC series (and ATR as a one-minute
  `TradeBar`); plotted overlays may differ from decimals in `bars[]`.

The Studio API/UI side (`WLStyle.Studio/MarketData/`, `Api/MarketData*.cs`,
`wwwroot/market-chart/`) remains a separate consumer of this engine contract.

## Studio run-setting overrides (P5-G)

`WLStrategyBase` reads optional run settings from Lean's parameter dictionary
(the values themselves come from `GetParameter`). A key that is absent changes
nothing and a strategy without overrides keeps its Phase 1–4 behavior and pinned
hashes. A supplied key with a null, empty or malformed value fails immediately
and names the key; there is no silent fallback. All keys are backtest-only: if
`LiveMode` is true and any one is supplied, initialization fails before anything
is mutated or consumed.

Engine-level settings (dates, cash, margin, commission, slippage) are honoured by
every strategy. They are applied once from `WLStrategyBase.PostInitialize()`,
after the engine has applied job dates, job cash and its out-of-sample cap and
before warmup; a setter is called only when the current value differs. A
walk-forward child requested with `wl-wf-start`/`wl-wf-end` is (re)applied at
that same point, intersected with the job window and its cap, so a broader job
period cannot overwrite it. `wl-cash` compares the account-currency cash-book
balance, not aggregate converted cash. An override can shorten the window but
never move `wl-start` before the effective lower bound or `wl-end` past the
intersection of the engine's allowed end (including its out-of-sample cap) and
any walk-forward child; the effective pair must still start strictly before it
ends. Errors name the offending key and the bound. `wl-start`/`wl-end` accept
ISO `yyyy-MM-dd` only; a present null or empty value is an error. Walk-forward
dates accept only exact `yyyyMMdd`, with no surrounding whitespace.

`wl-symbols` and the sizer pair are opt-in. A derived strategy declares
`StudioCapabilities = WLStudioCapabilities.SymbolsAndSizer`, resolves values
before subscribing/sizing with `WLSymbolsOrDefault(params string[] defaults)` and
`WLSizeRuleOrDefault(WLSizeRule defaultRule)`, and calls
`ValidateWLStudioCapabilities()`. Dates and cash may be read with
`WLStartDateOrDefault`, `WLEndDateOrDefault` and `WLCashOrDefault`, but the
strategy must not write them to the engine early: the base owns that single
write. Supplying either opt-in key to a strategy that does not honour it is
rejected from `ApplyStudioOverrides()` in `PostInitialize`, after the derived
constructor and `Initialize` have completed (a base constructor would read an
uninitialized virtual capability). Nothing is overridden or warmed up before
that rejection; a declaration without helper consumption is rejected in the
same call. `StudioSmaCrossWLStyle` is the
shipped opt-in example: it keeps `SmaCrossWLStyle`'s minute bars and real
SMA(10/30) crossover, with no synthetic entry. Existing strategies are
deliberately unchanged.

| Key | Value | Effect |
| --- | --- | --- |
| `wl-symbols` | comma-separated tickers matching `^[A-Z0-9][A-Z0-9.\-]{0,15}$`, with no `.`/`..` component | Ordered tickers for `WLSymbolsOrDefault`; the opt-in strategy deduplicates resolved identities and trades the first one. |
| `wl-start` | ISO `yyyy-MM-dd` | Effective start date; before 1900, future dates, a start before the job's lower bound, and a start at/after the effective end are rejected. |
| `wl-end` | ISO `yyyy-MM-dd` | Effective end date; cannot extend past the engine's out-of-sample cap or job end. |
| `wl-cash` | positive decimal | Replaces the account-currency cash-book balance, not aggregate converted cash. |
| `wl-margin-factor` | decimal at least 1 | Equity leverage on current and later-added securities. `GetLeverage` must equal the requested factor in both an open and a closed session (the security's original clock is restored): models whose leverage changes with the session, or that ignore `SetLeverage` (for example the default pattern-day-trading model, 2x closed / 4x open), are rejected. Above 1 needs a margin account; a contradictory P4 admission factor is rejected (a null admission factor means 1). |
| `wl-sizer` | exactly `Quantity`, `FixedValue`, `PercentEquity` or `MaxRiskPercent` (case-insensitive; no numbers or composites) | Phase 4 `WLSizeMode`; must be paired with `wl-sizer-amount`. |
| `wl-sizer-amount` | non-negative decimal | `WLSizeRule.Amount`: a share/contract count for `Quantity`, account currency for `FixedValue`, percentage points for the two percent modes (e.g. `3.5` = 3.5%). Alone it is an error. |
| `wl-commission` | non-negative decimal | Flat fee per order in the algorithm's account currency via Lean's `ConstantFeeModel`, applied to every security type (equities, futures, forex, and later additions), not only equities. |
| `wl-slippage` | decimal from 0 to 1 | Constant slippage fraction via Lean's `ConstantSlippageModel` on every security type; `0.001` means 0.1%. Adapter fills at the open reference the exact filled bar's open, so the slippage is `open × fraction`, not `close × fraction` or another cached datum's open. |

`MaxRiskPercent` needs a stop on the correct side of the basis; the example
supplies one (5% below the bar close). Commission and slippage are native Lean
models, not new Phase 4 models. Margin and execution models are applied once per
security instance at `PostInitialize` and to later additions through an
unfiltered view of `OnSecuritiesChanged`. If a security is reinitialized without
a visible change (a same-step `RemoveSecurity`/`AddEquity`), the installed model
instances no longer match; the adapter appends its own security initializer, so
the overrides are reapplied inside that re-add before any order or WL admission
check runs, and again before every WL admission evaluation and at order entry.
No window exists in which the reset brokerage models can be observed.
Base-managed WL transactions have their `WLPortfolioRules.MarginFactor`
updated to follow the override. A separately constructed `WLPortfolioAdmission`
cannot be rewritten from the base: a strategy using one should override
`WLStudioAdmissionMarginFactor`, and a contradictory factor is rejected rather
than allowing Lean buying power and P4 admission to disagree. That check inspects
fields and properties on every type in the hierarchy, so a private admission book
declared on a base type is found too; a null `MarginFactor` counts as 1x. A
member that cannot be read fails setup closed: an unreadable admission book is
never treated as "no book".

Override state travels with the security instance, not its symbol. A universe
removal that does not reset the security leaves the overrides and wrappers in
place, and a repeated add/install cannot stack wrappers: installation inspects
the attached fill-model chain and is idempotent. Reinitialization replaces the
brokerage model instances; that is detected by comparing the installed models
and the overrides are reapplied around the new native fill model, including a
same-step `RemoveSecurity` + `AddEquity` that produces no removal callback. No
symbol-keyed rewrap intent is retained, so removed securities are not kept alive
by the adapter. `wl-commission` and `wl-slippage` are deliberately applied to
non-equity securities as well (they have no equity-only meaning); leverage from
`wl-margin-factor` remains equity-only.

Unsupported strategy-level keys are rejected from `ApplyStudioOverrides()` rather
than from the `WLStrategyBase` constructor. The capability declaration is virtual,
so reading it in a base constructor can observe uninitialized derived fields; by
`PostInitialize` the derived constructor has completed and the declaration is
reliable. The rejection still happens before any override is applied or warmup
starts.

Each key has a regression that changes execution, asserted with typed fill
records (symbol, timestamp, quantity, price and fee). The opt-in strategy's
symbol swap subscribes and fills a real crossover name; a no-crossover window
does not trade. Dates change the window and the recorded last bar, cash changes
starting equity and filled quantity, both sizer modes and amounts have distinct
exact quantities, leverage admits an otherwise rejected order, and fee/slippage
change the booked fee and fill price. The 13 Phase 1–3
`WLStyle*RegressionAlgorithm` `OrderListHash` pins remain unchanged with no key
set; each is executed with no parameters and its realized hash is compared to
the declared constant. `StudioSmaCrossWLStyle` uses IBM for the symbol-swap
execution test because this checkout has no QQQ minute data; QQQ remains valid
for daily-resolution strategies. P5-B runner wiring and the run manifest are
separate deferred work; this adapter only defines the contract.

### Known limits

- Stale override detection compares the fee and slippage models by reference and
  the buying-power model by reference and by value (`GetLeverage`). A strategy that
  mutates the installed buying-power model in place (for example an in-place
  `SetLeverage` on the same `IBuyingPowerModel` instance) is therefore detected and
  the override is reapplied; a model that still returns the requested factor has
  nothing to reapply, and one that ignores `SetLeverage` is rejected when the factor
  is applied. Re-adding the security or replacing the model instance also restores
  the override.
- Leverage verification needs a closed instant in the exchange's published
  regular session. An always-open (24/7) exchange has none, so
  `wl-margin-factor` is rejected for such a security.

## Known limits

These are paths the real backtest handler cannot produce (live-only or
exception-only). They are explicitly not guarantees of live cancel behavior;
the exit reservation is only released by a terminal acknowledgment.

- **Refused expiry cancel or brokerage rejection (item 1):** live-only — a backtest's `BacktestingBrokerage`/`BacktestingTransactionHandler` accepts a working expiry cancel and acknowledges it (`BrokerageTransactionHandler.CancelOrder`, `HandleCancelOrderRequest`), but a live refusal leaves the intent `Expired` while the exit row stays reserved.
- **Entry buying power released at cancel request (item 2):** live-only — a backtest drains the acknowledgment before the next scan and `AdmitFill` re-checks fills, but a live fill that beats the ack or a rejected cancel is not re-checked, so a replacement and the original entry can both fill.
- **Partial delivered after the expiry acknowledgment (item 3):** live-only — a backtest removes the canceled order from the pending scan, but a late live partial can relabel the intent `Partial` after `Expired`; `CancelWLIntent` then returns false against the closed ticket.
- **Exception after the ticket is registered (item 4):** exception-only — no live guarantee that an exceptional submit drains a deferred cancel or installs expiry; the intent can stay `Submitted` with `DeferredCancel` set and no pending cancel.
- **Exceptional binding with a partial and deferred cancel (pi M1):** exception-only — a recovered ticket is not guaranteed to preserve `Partial`, drain the pending cancel, or register its expiry row.
- **Uncertain submit at the processor boundary (pi M2):** exception-only — a hand-off with no successful response, or a failed ticket lookup, can be treated as pre-acceptance `Invalid` and release both reservations even if the order is live.

One reachable transient state is a deliberate choice rather than a limit:

- **Pending cancel during submission keeps the signal slot (item 5):** a promoted entry whose cancel is only `CancelPending` when `SubmitOrderRequest` returns still holds the dispatch bar's signal slot, so a second promoted entry in the same dispatch is rejected with `MaxSignals` and the order is `Canceled` before the next scan; the slot is left free only when the cancel is already terminal (`Canceled`/`Expired`) at return, so `MaxSignalsPerBar` is never exceeded.
