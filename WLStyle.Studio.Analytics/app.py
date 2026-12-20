from __future__ import annotations

import os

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
    format_metric,
    metric_rows,
    normalize_base_url,
    trades_frame,
)


@st.cache_data(ttl=15, show_spinner=False)
def _load_runs(base_url: str):
    return StudioClient(base_url).list_runs()


@st.cache_data(ttl=60, show_spinner=False)
def _load_result(base_url: str, run_id: str):
    return StudioClient(base_url).get_result(run_id)


@st.cache_data(ttl=60, show_spinner=False)
def _load_curve(base_url: str, run_id: str) -> Page:
    return StudioClient(base_url).get_curve(run_id, CURVE_SAMPLE_POINTS)


@st.cache_data(ttl=60, show_spinner=False)
def _load_trades(base_url: str, run_id: str) -> Page:
    return StudioClient(base_url).get_trades(run_id)


class LiveData:
    def __init__(self, base_url: str):
        self.base_url = base_url

    def list_runs(self):
        return _load_runs(self.base_url)

    def get_result(self, run_id: str):
        return _load_result(self.base_url, run_id)

    def get_curve(self, run_id: str) -> Page:
        return _load_curve(self.base_url, run_id)

    def get_trades(self, run_id: str) -> Page:
        return _load_trades(self.base_url, run_id)


def _mapping(value) -> dict:
    return value if isinstance(value, dict) else {}


def _run_label(run: dict) -> str:
    strategy = str(run.get("strategy") or "Unknown strategy").split(".")[-1]
    completed = str(run.get("completedUtc") or run.get("createdUtc") or "unknown time")[:19].replace("T", " ")
    return f"{strategy} · {completed} · {run['resultId']}"


def _page_caption(page: Page, loaded: int, noun: str, shown: int | None = None) -> str:
    shown = loaded if shown is None else shown
    text = f"Showing {shown:,} {noun} · loaded {loaded:,} of {page.total:,}"
    if page.sampled:
        text += " · evenly spaced sample"
    elif page.truncated:
        text += " · truncated"
    return text


def _render_dashboard(data, base_url: str) -> None:
    st.title("WLStyle Analytics")
    st.caption(f"Read-only analytics · Studio: {base_url} · no strategy or run mutations")
    if st.button("Refresh", key="analytics-refresh"):
        st.cache_data.clear()
        st.rerun()

    try:
        runs = completed_runs(data.list_runs())
    except StudioError as error:
        st.error(str(error))
        return
    if not runs:
        st.info("No completed runs with a published result are available.")
        return

    labels = {run["resultId"]: _run_label(run) for run in runs}
    selected = st.selectbox("Completed run", options=list(labels), format_func=lambda run_id: labels[run_id])
    selected_run = next(run for run in runs if run["resultId"] == selected)
    try:
        result = data.get_result(selected)
        rows = metric_rows(result)
        formatted_metrics = [(row["label"], format_metric(row)) for row in rows]
    except (StudioError, ValueError, ArithmeticError) as error:
        st.error(f"Unable to load the result document: {error}")
        return

    run = _mapping(result.get("run"))
    strategy = _mapping(result.get("strategy"))
    configuration = _mapping(result.get("configuration"))
    strategy_name = strategy.get("name") or selected_run.get("strategy") or selected
    st.subheader(str(strategy_name))
    st.caption(
        f"`{selected}` · {run.get('status') or 'status not recorded'} · "
        f"{run.get('startedUtc') or 'start not recorded'} → {run.get('completedUtc') or 'end not recorded'}"
    )
    symbols = _mapping(configuration.get("symbols"))
    symbol_values = symbols.get("value") or []
    symbol_text = ", ".join(str(symbol) for symbol in symbol_values) or "not recorded"
    symbol_reason = f" · {symbols['reason']}" if symbols.get("reason") else ""
    st.caption(
        f"Symbols: {symbol_text}{symbol_reason} · "
        f"Currency: {configuration.get('accountCurrency') or 'not recorded'}"
    )

    if formatted_metrics:
        columns = st.columns(3)
        for index, (label, value) in enumerate(formatted_metrics):
            columns[index % 3].metric(label, value)
    else:
        score = _mapping(result.get("scoreCard"))
        st.warning(f"ScoreCard unavailable: {score.get('reason') or 'not recorded'}")

    st.header("Equity and drawdown")
    try:
        curve = data.get_curve(selected)
        if not curve.rows:
            st.info("No equity curve points are available for this run.")
        else:
            frame = curve_frame(curve.rows)
            st.caption(_page_caption(curve, len(frame), "curve points"))
            equity_column, drawdown_column = st.columns(2)
            equity_column.line_chart(frame[["Equity"]])
            drawdown_name = "Drawdown %" if frame["Drawdown %"].notna().any() else "Drawdown"
            drawdown_column.line_chart(frame[[drawdown_name]])
    except ArtifactUnavailable as error:
        st.info(str(error))
    except (StudioError, ValueError) as error:
        st.error(f"Unable to load the equity curve: {error}")

    st.header("Closed trades")
    try:
        trades = data.get_trades(selected)
        if not trades.rows:
            st.info("No closed trades are available for this run.")
        else:
            frame = trades_frame(trades.rows)
            symbols = sorted(str(symbol) for symbol in frame["Symbol"].unique())
            selected_symbols = st.multiselect("Symbol filter", options=symbols, default=symbols)
            filtered = frame[frame["Symbol"].isin(selected_symbols)]
            st.caption(_page_caption(trades, len(frame), "filtered trades", len(filtered)))
            st.dataframe(filtered, hide_index=True)
    except ArtifactUnavailable as error:
        st.info(str(error))
    except (StudioError, ValueError) as error:
        st.error(f"Unable to load closed trades: {error}")


def render_dashboard(data, base_url: str) -> None:
    st.set_page_config(page_title="WLStyle Analytics", layout="wide")
    _render_dashboard(data, base_url)


def main() -> None:
    st.set_page_config(page_title="WLStyle Analytics", layout="wide")
    try:
        base_url = normalize_base_url(os.environ.get("WLSTYLE_STUDIO_URL", DEFAULT_STUDIO_URL))
    except StudioError as error:
        st.error(str(error))
        return
    _render_dashboard(LiveData(base_url), base_url)


if __name__ == "__main__":
    main()
