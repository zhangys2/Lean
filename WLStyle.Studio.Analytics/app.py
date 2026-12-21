from __future__ import annotations

import os
import re

import streamlit as st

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


def _display_return_frame(frame, unit: str):
    if unit != "fraction":
        return frame
    return frame.style.format(
        {"Return": lambda value: "N/A" if value is None else f"{float(value * 100):,.2f}%"},
        na_rep="N/A",
    )


def _render_period_section(name: str, section, noun: str) -> None:
    st.header(name)
    if section is None:
        st.info(f"{name} unavailable: not recorded.")
        return
    if not isinstance(section, dict):
        st.error(f"{name} data-quality error: section is malformed.")
        return
    coverage = _mapping(section.get("coverage"))
    metadata = (
        section.get("timeZoneId"), section.get("enablementTimeZoneId"), section.get("tzdbVersion"),
        section.get("provenance"),
    )
    detail = [str(value) for value in metadata if value not in (None, "")]
    detail.extend(
        f"{key}: {value}" for key, value in coverage.items()
        if key != "warnings" and value not in (None, "")
    )
    warnings = coverage.get("warnings")
    if isinstance(warnings, list):
        detail.extend(str(value) for value in warnings)
    if section.get("reason"):
        detail.append(str(section["reason"]))
    if detail:
        st.caption(_text(" · ".join(detail)))
    if section.get("availability") == "unavailable":
        st.info(_text(f"{name} unavailable: {section.get('reason') or 'not recorded'}"))
        return
    try:
        frame = period_frame(section)
    except StudioError as error:
        st.error(_text(error))
        return
    if frame.empty:
        st.info(f"No {noun} rows are available for this run.")
        return
    st.dataframe(_display_return_frame(frame, section["unit"]), hide_index=True, width="stretch")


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


    _render_period_section(
        "Monthly returns", result.get("monthlyReturns", {"availability": "unavailable", "unit": "percent"}),
        "monthly return",
    )
    _render_period_section(
        "Annual returns", result.get("annualReturns", {"availability": "unavailable", "unit": "percent"}),
        "annual return",
    )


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
