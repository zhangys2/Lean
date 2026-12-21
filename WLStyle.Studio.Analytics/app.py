from __future__ import annotations

import os
import re
from datetime import datetime
from html import escape

import streamlit as st
import streamlit.components.v1 as components

from analytics import (
    CURVE_SAMPLE_POINTS,
    DEFAULT_STUDIO_URL,
    ArtifactUnavailable,
    Page,
    StudioClient,
    StudioError,
    completed_runs,
    curve_frame,
    curve_page,
    format_metric,
    metric_rows,
    normalize_base_url,
    period_frame,
    trades_frame,
    trades_page,
)


@st.cache_data(ttl=15)
def _load_runs(base_url: str):
    return StudioClient(base_url).list_runs()


@st.cache_data(ttl=60)
def _load_result(base_url: str, run_id: str):
    return StudioClient(base_url).get_result(run_id)


class LiveData:
    def __init__(self, base_url: str):
        self.base_url = base_url

    def list_runs(self):
        return _load_runs(self.base_url)

    def get_result(self, run_id: str):
        return _load_result(self.base_url, run_id)


def _mapping(value) -> dict:
    return value if isinstance(value, dict) else {}


def _text(value) -> str:
    return re.sub(r"([\\`*_\[\]()#|>$])", r"\\\1", str(value))


def _source_value(value) -> str:
    source = _mapping(value)
    raw = source.get("value")
    return str(raw) if raw not in (None, "") else "not recorded"


def _run_label(run: dict) -> str:
    strategy = str(run.get("strategy") or "Unknown strategy").split(".")[-1]
    raw = str(run.get("completedUtc") or run.get("createdUtc") or "")
    completed = raw.replace("T", " ") if raw else "unknown time"
    return f"{strategy} · {completed} · {run['resultId']}"


def _page_caption(page: Page, loaded: int, noun: str, shown: int | None = None) -> str:
    shown = loaded if shown is None else shown
    label = noun if shown == 1 else f"{noun}s"
    text = f"Showing {shown:,} {label} · loaded {loaded:,} of {page.total:,}"
    if page.sampled:
        text += " · evenly spaced sample"
    elif page.truncated:
        text += " · first rows only"
    return text


def _clear_analytics_caches() -> None:
    _load_runs.clear()
    _load_result.clear()


_TABLE_STYLE = """
<style>
  :root { color-scheme: light dark; font: 14px/20px system-ui, sans-serif; }
  body { margin: 0; }
  .table-scroll { overflow-x: auto; max-width: 100%; max-height: 100vh; }
  table { width: 100%; border-spacing: 0; white-space: nowrap; font-variant-numeric: tabular-nums; }
  th, td { padding: 7px 10px; text-align: left; border-bottom: 1px solid #8886; }
  th { position: sticky; top: 0; background: Canvas; padding: 0; }
  button { background: transparent; color: inherit; border: 0; font: inherit; font-weight: 600;
           padding: 10px; width: 100%; text-align: left; cursor: pointer; }
  button:hover { background: #8882; }
  button:focus-visible { outline: 2px solid Highlight; outline-offset: -2px; }
  button::after { content: " ↕"; }
  [aria-sort=ascending] button::after { content: " ↑"; }
  [aria-sort=descending] button::after { content: " ↓"; }
</style>
"""

_TABLE_SORT = """
<script>
  const table = document.querySelector('table');
  const body = table.tBodies[0];
  for (const header of table.tHead.rows[0].cells) {
    header.querySelector('button').addEventListener('click', () => {
      const ascending = header.getAttribute('aria-sort') !== 'ascending';
      table.querySelector('th[aria-sort]')?.removeAttribute('aria-sort');
      header.setAttribute('aria-sort', ascending ? 'ascending' : 'descending');
      const rank = row => row.cells[header.cellIndex].dataset.rank;
      const rows = Array.from(body.rows);
      rows.sort((a, b) => {
        const x = rank(a), y = rank(b);
        if (x === undefined || y === undefined) return Number(x === undefined) - Number(y === undefined);
        return ascending ? x - y : y - x;
      });
      body.replaceChildren(...rows);
    });
  }
</script>
"""


def _return_table(frame, unit: str, name: str) -> str:
    # Rank typed values before formatting; JS numbers cannot distinguish every Studio Decimal.
    ranks = {}
    for column, series in frame.items():
        values = {value for value in series if value is not None and value != ""}
        key = datetime.fromisoformat if column.endswith("(UTC)") else None
        ranks[column] = {value: rank for rank, value in enumerate(sorted(values, key=key))}

    def cell(column, value):
        if value is None or value == "":
            return "<td>N/A</td>"
        text = str(value)
        if column == "Return":
            text = f"{value:,.2%}" if unit == "fraction" else f"{value:,.2f}%"
        return f'<td data-rank="{ranks[column][value]}">{escape(text)}</td>'

    headers = "".join(
        f'<th scope="col"><button type="button" tabindex="0">{escape(column)}</button></th>'
        for column in frame.columns
    )
    rows = "".join(
        "<tr>" + "".join(cell(column, value) for column, value in zip(frame.columns, row)) + "</tr>"
        for row in frame.itertuples(index=False, name=None)
    )
    return (
        f'<!doctype html><html lang="en"><head><meta charset="utf-8"><title>{escape(name)}</title>'
        f'{_TABLE_STYLE}</head><body><div class="table-scroll" tabindex="0">'
        f'<table aria-label="{escape(name)}"><thead><tr>{headers}</tr></thead><tbody>{rows}</tbody>'
        f'</table></div>{_TABLE_SORT}</body></html>'
    )


def _coverage_details(coverage: dict):
    for key, value in coverage.items():
        if value is None or value == "":
            continue
        if key == "monthlyRiskFreeReturns" and isinstance(value, (dict, list)):
            yield f"{key}: {len(value)} entries"
        elif isinstance(value, dict):
            yield f"{key}: " + "; ".join(_coverage_details(value))
        elif key == "rejectedTimestamps" and isinstance(value, list):
            yield f"{key}: {len(value)}"
            for rejected in value[:5]:
                yield ", ".join(_coverage_details(_mapping(rejected)))
            if len(value) > 5:
                yield f"{len(value) - 5} more rejected timestamps"
        elif isinstance(value, list):
            yield f"{key}: " + ", ".join(value) if all(isinstance(v, str) for v in value) else f"{key}: {len(value)} entries"
        else:
            yield f"{key}: {value}"


def _render_period_section(section, *, annual: bool) -> None:
    noun = "annual return" if annual else "monthly return"
    name = noun.capitalize() + "s"
    st.header(name)
    if section is None:
        st.info(f"{name} unavailable: not recorded.")
        return
    if not isinstance(section, dict):
        st.error(f"{name} data-quality error: section is malformed.")
        return
    if section.get("availability") == "unavailable":
        st.info(_text(f"{name} unavailable: {section.get('reason') or 'not recorded'}"))
    try:
        frame = period_frame(section, annual=annual)
    except StudioError as error:
        st.error(_text(error))
        return
    detail = [
        f"{key}: {section[key]}" for key in
        ("unit", "timeZoneId", "enablementTimeZoneId", "tzdbVersion", "provenance", "reason")
        if section.get(key) not in (None, "")
    ]
    detail.extend(_coverage_details(_mapping(section.get("coverage"))))
    st.caption(_text(" · ".join(detail)))
    if frame.empty:
        st.info(f"No {noun} rows are available for this run.")
        return
    components.html(_return_table(frame, section["unit"], name), height=64 + 35 * min(len(frame), 12), tab_index=0)


def _render_dashboard(data, base_url: str) -> None:
    st.title("WLStyle Analytics")
    st.caption(_text(f"Read-only analytics · Studio: {base_url} · no strategy or run mutations"))
    if st.button("Refresh", key="analytics-refresh"):
        _clear_analytics_caches()
        st.rerun()

    try:
        runs = completed_runs(data.list_runs())
    except StudioError as error:
        st.error(_text(error))
        return
    if not runs:
        st.info("No completed runs with a published result are available.")
        return

    labels = {run["resultId"]: _run_label(run) for run in runs}
    selected = st.selectbox("Completed run", options=list(labels), format_func=lambda run_id: labels[run_id])
    selected_run = next(run for run in runs if run["resultId"] == selected)
    try:
        result = data.get_result(selected)
        run = _mapping(result.get("run"))
        if run.get("id") != selected:
            raise StudioError("Result identity does not match the selected run.")
        rows = metric_rows(result)
        formatted_metrics = [(row["label"], format_metric(row)) for row in rows]
    except (StudioError, ValueError, ArithmeticError) as error:
        st.error(_text(f"Unable to load the result document: {error}"))
        return

    strategy = _mapping(result.get("strategy"))
    configuration = _mapping(result.get("configuration"))
    strategy_name = strategy.get("name") or selected_run.get("strategy") or selected
    st.subheader(_text(strategy_name))
    st.caption(_text(
        f"{selected} · {run.get('status') or 'status not recorded'} · "
        f"{run.get('startedUtc') or 'start not recorded'} → {run.get('completedUtc') or 'end not recorded'}"
    ))
    symbols = _mapping(configuration.get("symbols"))
    symbol_values = symbols.get("value") or []
    symbol_text = ", ".join(str(symbol) for symbol in symbol_values) or "not recorded"
    symbol_reason = f" · {symbols['reason']}" if symbols.get("reason") else ""
    st.caption(_text(
        f"Symbols: {symbol_text}{symbol_reason} · Currency: {configuration.get('accountCurrency') or 'not recorded'} · "
        f"Dataset: {_source_value(configuration.get('dataset'))} · Resolution: {_source_value(configuration.get('resolution'))}"
    ))
    capital = _source_value(configuration.get("startingCapital"))
    currency = configuration.get("accountCurrency") or ""
    capital_text = f"{capital} {currency}".strip() if capital != "not recorded" else capital
    st.caption(_text(
        f"Window: {configuration.get('startDate') or 'not recorded'} → {configuration.get('endDate') or 'not recorded'} · "
        f"Reported start equity: {capital_text}"
    ))
    parameters = strategy.get("parameters")
    if isinstance(parameters, dict) and parameters:
        with st.expander("Recorded parameters"):
            st.json(parameters)

    if formatted_metrics:
        columns = st.columns(3)
        for index, (label, value) in enumerate(formatted_metrics):
            columns[index % 3].metric(label, value)
    else:
        score = _mapping(result.get("scoreCard"))
        st.warning(_text(f"ScoreCard unavailable: {score.get('reason') or 'not recorded'}"))

    st.header("Equity and drawdown")
    try:
        curve = curve_page(result, CURVE_SAMPLE_POINTS)
        if not curve.rows:
            st.info("No equity curve points are available for this run.")
        else:
            frame = curve_frame(curve.rows)
            st.caption(_page_caption(curve, len(frame), "curve point"))
            equity_column, drawdown_column = st.columns(2)
            equity_column.line_chart(frame[["Equity"]])
            drawdown_name = "Drawdown %" if frame["Drawdown %"].notna().any() else "Drawdown"
            drawdown_column.line_chart(frame[[drawdown_name]])
    except ArtifactUnavailable as error:
        st.info(_text(error))
    except (StudioError, ValueError) as error:
        st.error(_text(f"Unable to load the equity curve: {error}"))

    st.header("Closed trades")
    try:
        trades = trades_page(result)
        if not trades.rows:
            st.info("No closed trades are available for this run.")
        else:
            frame = trades_frame(trades.rows)
            symbols = sorted(str(symbol) for symbol in frame["Symbol"].unique())
            selected_symbols = st.multiselect("Symbol filter", options=symbols, default=symbols)
            filtered = frame[frame["Symbol"].isin(selected_symbols)]
            st.caption(_page_caption(trades, len(frame), "trade row", len(filtered)))
            st.dataframe(filtered, hide_index=True)
    except ArtifactUnavailable as error:
        st.info(_text(error))
    except (StudioError, ValueError) as error:
        st.error(_text(f"Unable to load closed trades: {error}"))

    _render_period_section(result.get("monthlyReturns"), annual=False)
    _render_period_section(result.get("annualReturns"), annual=True)


def render_dashboard(data, base_url: str) -> None:
    st.set_page_config(page_title="WLStyle Analytics", layout="wide")
    _render_dashboard(data, base_url)


def main() -> None:
    try:
        base_url = normalize_base_url(os.environ.get("WLSTYLE_STUDIO_URL", DEFAULT_STUDIO_URL))
    except StudioError as error:
        st.set_page_config(page_title="WLStyle Analytics", layout="wide")
        st.error(_text(error))
        return
    render_dashboard(LiveData(base_url), base_url)


if __name__ == "__main__":
    main()
