from __future__ import annotations

import json
import math
import re
from dataclasses import dataclass
from datetime import datetime, timezone
from decimal import Decimal, InvalidOperation, ROUND_HALF_UP
from ipaddress import ip_address
from typing import Any
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlsplit, urlunsplit
from urllib.request import HTTPRedirectHandler, ProxyHandler, Request, build_opener

DEFAULT_STUDIO_URL = "http://127.0.0.1:5080"
MAX_RUNS_BYTES = 64 * 1024 * 1024
MAX_RESULT_BYTES = 64 * 1024 * 1024
MAX_TRADE_ROWS = 10_000
CURVE_SAMPLE_POINTS = 2_000
_RUN_ID = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")


class StudioError(Exception):
    """A safe, displayable Studio API or payload error."""


class ResponseTooLarge(StudioError):
    pass


class StudioAPIError(StudioError):
    def __init__(self, message: str, status: int | None = None, payload: dict[str, Any] | None = None):
        super().__init__(message)
        self.status = status
        self.payload = payload or {}


class ArtifactUnavailable(StudioError):
    def __init__(self, section: str, reason: str):
        super().__init__(f"{section} unavailable: {reason}")
        self.section = section
        self.reason = reason


@dataclass
class Page:
    rows: list[dict[str, Any]]
    total: int
    truncated: bool = False
    sampled: bool = False


class _NoRedirectHandler(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


_DEFAULT_OPENER = build_opener(ProxyHandler({}), _NoRedirectHandler())


def normalize_base_url(value: str) -> str:
    try:
        parsed = urlsplit(value.strip())
        port = parsed.port
        host = parsed.hostname
        loopback = ip_address(host).is_loopback
    except (ValueError, TypeError, AttributeError) as error:
        raise StudioError("Studio URL must use a literal loopback IP address.") from error
    if (
        parsed.scheme not in {"http", "https"}
        or not loopback
        or parsed.username is not None
        or parsed.password is not None
        or parsed.path not in {"", "/"}
        or parsed.query
        or parsed.fragment
        or port is not None and not 1 <= port <= 65535
    ):
        raise StudioError("Studio URL must be a literal loopback HTTP(S) root without credentials or a path.")
    return urlunsplit((parsed.scheme, parsed.netloc, "", "", ""))


def valid_run_id(value: Any) -> bool:
    return isinstance(value, str) and _RUN_ID.fullmatch(value) is not None


def _require_run_id(value: Any) -> str:
    if not valid_run_id(value):
        raise StudioError("Invalid run id.")
    return value


def _header(headers: Any, name: str) -> str | None:
    value = headers.get(name)
    if value is not None:
        return str(value)
    for key, candidate in headers.items():
        if key.lower() == name.lower():
            return str(candidate)
    return None


def _reject_json_constant(value: str):
    raise ValueError(f"Invalid JSON constant: {value}")


def _error_payload(raw: bytes) -> dict[str, Any]:
    try:
        payload = json.loads(raw[:4096], parse_constant=_reject_json_constant)
    except (ValueError, UnicodeDecodeError):
        return {}
    return payload if isinstance(payload, dict) else {}


def _error_detail(payload: dict[str, Any], status: int) -> str:
    detail = payload.get("error") or payload.get("reason")
    suffix = f": {str(detail)[:300]}" if detail else ""
    return f"Studio API returned HTTP {status}{suffix}"


class StudioClient:
    def __init__(self, base_url: str = DEFAULT_STUDIO_URL, *, timeout: float = 10, opener=None):
        self.base_url = normalize_base_url(base_url)
        self.timeout = timeout
        self._opener = _DEFAULT_OPENER.open if opener is None else opener

    def _get_json(self, path: str, max_bytes: int) -> Any:
        request = Request(self.base_url + path, headers={"Accept": "application/json"}, method="GET")
        try:
            with self._opener(request, timeout=self.timeout) as response:
                content_type = _header(response.headers, "Content-Type") or ""
                raw = response.read(max_bytes + 1)
                status = getattr(response, "status", 200)
        except HTTPError as error:
            try:
                raw = error.read(4097) or b""
            finally:
                error.close()
            payload = _error_payload(raw)
            raise StudioAPIError(_error_detail(payload, error.code), error.code, payload) from error
        except (URLError, TimeoutError, OSError) as error:
            raise StudioError(f"Studio API is unreachable: {error}") from error
        if len(raw) > max_bytes:
            raise ResponseTooLarge(f"Studio API response exceeds the {max_bytes}-byte limit.")
        if status != 200:
            payload = _error_payload(raw)
            raise StudioAPIError(_error_detail(payload, status), status, payload)
        if not content_type.lower().startswith("application/json"):
            raise StudioError("Studio API returned a non-JSON response.")
        try:
            return json.loads(raw, parse_float=Decimal, parse_constant=_reject_json_constant)
        except (ValueError, UnicodeDecodeError) as error:
            raise StudioError("Studio API returned malformed JSON.") from error

    def list_runs(self) -> list[dict[str, Any]]:
        try:
            payload = self._get_json("/api/runs", MAX_RUNS_BYTES)
        except ResponseTooLarge as error:
            raise StudioError("Studio run list exceeds 64 MiB; open Workspace to select a run.") from error
        if not isinstance(payload, list) or any(not isinstance(row, dict) for row in payload):
            raise StudioError("Studio API returned an invalid run list.")
        return payload

    def get_result(self, run_id: str) -> dict[str, Any]:
        run_id = _require_run_id(run_id)
        try:
            payload = self._get_json(f"/api/results/{quote(run_id, safe='')}", MAX_RESULT_BYTES)
        except ResponseTooLarge as error:
            raise StudioError(
                f"Result {run_id} exceeds 64 MiB including embedded curve, trades, and period rows; open Workspace for paged artifacts."
            ) from error
        if not isinstance(payload, dict):
            raise StudioError("Studio API returned an invalid result document.")
        return payload


def _even_sample(rows: list[dict[str, Any]], count: int) -> list[dict[str, Any]]:
    if len(rows) <= count:
        return list(rows)
    if count == 1:
        return [rows[0]]
    indices = sorted({i * (len(rows) - 1) // (count - 1) for i in range(count)})
    return [rows[index] for index in indices]


def _artifact_page(result: dict[str, Any], key: str, label: str, limit: int, sample: bool) -> Page:
    if limit < 1:
        raise ValueError("Artifact limit must be positive")
    if not isinstance(result, dict) or not isinstance(result.get("scoreCard"), dict):
        raise StudioError("Invalid ScoreCard payload.")
    score = result["scoreCard"]
    if score.get("availability") != "available":
        raise ArtifactUnavailable(label, str(score.get("reason") or "ScoreCard unavailable"))
    if key not in score or not isinstance(score[key], dict):
        raise StudioError(f"Missing or invalid {label} section.")
    section = score[key]
    if section.get("availability") != "available":
        raise ArtifactUnavailable(label, str(section.get("reason") or "not recorded"))
    rows = section.get("value")
    if not isinstance(rows, list) or any(not isinstance(row, dict) for row in rows):
        raise StudioError(f"Invalid {label} payload.")
    required = {
        "equityAndDrawdownCurve": ("timeUtc", "equity", "drawdown"),
        "closedTrades": ("symbol", "entryTimeUtc", "exitTimeUtc", "quantity", "entryPrice", "exitPrice", "fees", "netProfit", "barsHeld"),
    }[key]
    if any(any(field not in row for field in required) for row in rows):
        raise StudioError(f"Invalid {label} payload: required fields are missing.")
    total = len(rows)
    if total <= limit:
        return Page(list(rows), total)
    if sample:
        return Page(_even_sample(rows, limit), total, truncated=True, sampled=True)
    return Page(list(rows[:limit]), total, truncated=True)


def curve_page(result: dict[str, Any], max_points: int = CURVE_SAMPLE_POINTS) -> Page:
    return _artifact_page(result, "equityAndDrawdownCurve", "curve", max_points, sample=True)


def trades_page(result: dict[str, Any], max_rows: int = MAX_TRADE_ROWS) -> Page:
    return _artifact_page(result, "closedTrades", "trades", max_rows, sample=False)


def _timestamp(value: Any) -> datetime:
    try:
        parsed = datetime.fromisoformat(str(value).replace("Z", "+00:00"))
        return (parsed.replace(tzinfo=timezone.utc) if parsed.tzinfo is None else parsed).astimezone(timezone.utc)
    except (ValueError, TypeError):
        return datetime.min.replace(tzinfo=timezone.utc)


def completed_runs(runs: list[dict[str, Any]]) -> list[dict[str, Any]]:
    eligible = [
        run for run in runs
        if isinstance(run, dict)
        and str(run.get("status", "")).lower() == "completed"
        and valid_run_id(run.get("resultId"))
    ]
    return sorted(eligible, key=lambda run: _timestamp(run.get("completedUtc") or run.get("createdUtc")), reverse=True)


_METRICS = (
    ("netProfit", "Net profit", "currency"),
    ("netProfitPercent", "Net profit %", "percent"),
    ("maximumDrawdown", "Max drawdown", "currency"),
    ("maximumDrawdownPercent", "Max drawdown %", "percent"),
    ("sharpeRatio", "Sharpe ratio", "ratio"),
    ("sortinoRatio", "Sortino ratio", "ratio"),
    ("profitFactor", "Profit factor", "ratio"),
    ("tradeCount", "Trades", "count"),
    ("winRatePercent", "Win rate", "percent"),
)


def metric_rows(result: dict[str, Any]) -> list[dict[str, Any]]:
    if not isinstance(result, dict) or not isinstance(result.get("scoreCard"), dict):
        raise StudioError("Invalid ScoreCard payload.")
    score = result["scoreCard"]
    if score.get("availability") != "available":
        return []
    configuration = result.get("configuration") or {}
    if not isinstance(configuration, dict):
        raise StudioError("Invalid result configuration.")
    currency = str(configuration.get("accountCurrency") or "")
    return [
        {"key": key, "label": label, "value": score.get(key), "unit": unit, "currency": currency}
        for key, label, unit in _METRICS
    ]


def _rounded(number: Decimal, places: int) -> Decimal:
    return number.quantize(Decimal(1).scaleb(-places), rounding=ROUND_HALF_UP)


def format_metric(row: dict[str, Any]) -> str:
    value = row.get("value")
    if value is None:
        return "not recorded"
    try:
        number = value if isinstance(value, Decimal) else Decimal(str(value))
        if not number.is_finite():
            raise InvalidOperation
        unit = row["unit"]
        if unit == "count":
            return f"{int(number):,}" if number == int(number) else str(number)
        if unit == "percent":
            return f"{_rounded(number, 2):,.2f}%"
        if unit == "ratio":
            return f"{_rounded(number, 4):,.4f}"
        rounded = _rounded(number, 2)
        currency = row.get("currency") or ""
        if currency == "USD":
            sign = "-" if rounded < 0 else ""
            return f"{sign}${abs(rounded):,.2f} {currency}"
        return f"{rounded:,.2f} {currency}".strip()
    except (InvalidOperation, ValueError, KeyError, OverflowError) as error:
        raise StudioError("Invalid metric value.") from error


def _finite_float(value: Any) -> float:
    number = float(value)
    if not math.isfinite(number):
        raise ValueError("Non-finite numeric value")
    return number


def curve_frame(rows: list[dict[str, Any]]):
    import pandas as pd

    try:
        index = pd.to_datetime([row["timeUtc"] for row in rows], utc=True, errors="raise")
        frame = pd.DataFrame(
            {
                "Equity": [_finite_float(row["equity"]) for row in rows],
                "Drawdown": [_finite_float(row["drawdown"]) for row in rows],
                "Drawdown %": [None if row.get("drawdownPercent") is None else _finite_float(row["drawdownPercent"]) for row in rows],
            },
            index=index,
        )
    except (KeyError, TypeError, ValueError, OverflowError) as error:
        raise ValueError("Invalid curve payload") from error
    frame.index.name = "Time (UTC)"
    return frame.sort_index()


def _check_utc(record: dict, *fields: str) -> None:
    for field in fields:
        value = record.get(field)
        if value is not None and (
            not isinstance(value, str) or "T" not in value or not value.endswith(("Z", "+00:00"))
            or datetime.fromisoformat(value).tzinfo != timezone.utc
        ):
            raise ValueError(f"{field} must be UTC")


def _period_number(value: Any, field: str) -> Decimal | None:
    if value is None:
        return None
    if isinstance(value, bool):
        raise ValueError(f"{field} is not numeric")
    number = value if isinstance(value, Decimal) else Decimal(str(value))
    if not number.is_finite():
        raise ValueError(f"{field} is not finite")
    return number


def period_frame(section: dict[str, Any], *, annual: bool = False):
    import pandas as pd

    try:
        if not isinstance(section, dict):
            raise ValueError("section is not an object")
        availability = section.get("availability")
        unit = section.get("unit")
        if availability not in {"available", "partial", "unavailable"} or unit not in {"fraction", "percent"}:
            raise ValueError("invalid availability or unit")
        coverage = section.get("coverage") or {}
        _check_utc(coverage, "observedStartTimeUtc", "observedEndTimeUtc", "startingEquityTimeUtc")
        diagnostics = coverage.get("diagnostics") or {}
        for rejected in diagnostics.get("rejectedTimestamps", []):
            _check_utc(rejected, "timeUtc")

        periods = section.get("periods", [])
        if not isinstance(periods, list):
            raise ValueError("periods must be an array")
        values = section.get("values", [])
        if not isinstance(values, list) or (availability == "unavailable" and values):
            raise ValueError("invalid values for series availability")
        rows = periods or values
        required = ("periodStart", "return")
        if periods:
            required += (
                "periodEnd", "reason", "previousCloseTimeUtc", "previousCloseEquity",
                "closeTimeUtc", "closeEquity", "isPartial", "warnings",
            )

        records = []
        has_numeric = False
        partial = False
        for row in rows:
            if not isinstance(row, dict) or any(key not in row for key in required):
                raise ValueError("required row fields are missing")
            period = datetime.strptime(row["periodStart"], "%Y-%m-%d").date()
            end = datetime.strptime(row.get("periodEnd", row["periodStart"]), "%Y-%m-%d").date()
            if period.isoformat() != row["periodStart"] or end.isoformat() != row.get("periodEnd", row["periodStart"]):
                raise ValueError("period dates must use ISO format")
            if end < period:
                raise ValueError("period bounds are reversed")
            value = _period_number(row["return"], "return")
            if value is not None:
                if not math.isfinite(float(value) * (100 if unit == "fraction" else 1)):
                    raise ValueError("return is not a finite display percentage")
                has_numeric = True
            elif not periods:
                raise ValueError("legacy return is null")
            reason = row.get("reason")
            if value is None and (not isinstance(reason, str) or not reason.strip()):
                raise ValueError("N/A return requires a reason")
            if value is not None and reason is not None:
                raise ValueError("numeric return cannot have a reason")
            if periods:
                if not isinstance(row["isPartial"], bool) or not isinstance(row["warnings"], list):
                    raise ValueError("partial/warnings fields are invalid")
                if any(not isinstance(warning, str) or not warning.strip() for warning in row["warnings"]):
                    raise ValueError("warnings are invalid")
                partial |= value is None or row["isPartial"] or bool(row["warnings"])
                _check_utc(row, "previousCloseTimeUtc", "closeTimeUtc")
            records.append({
                "Period": row["periodStart"][:4 if annual else 7], "Return": value, "Reason": reason,
                "Period end": end, "Partial": row.get("isPartial", False), "Warnings": ", ".join(row.get("warnings", [])),
                "Close (UTC)": row.get("closeTimeUtc"),
                "Close equity": _period_number(row.get("closeEquity"), "closeEquity"),
                "Previous close (UTC)": row.get("previousCloseTimeUtc"),
                "Previous equity": _period_number(row.get("previousCloseEquity"), "previousCloseEquity"),
            })
        if periods:
            expected = "unavailable" if not has_numeric else "partial" if partial else "available"
            if availability != expected:
                raise ValueError(f"series availability does not match rows (expected {expected})")
        return pd.DataFrame(records, dtype=object, columns=[
            "Period", "Return", "Reason", "Period end", "Partial", "Warnings", "Close (UTC)",
            "Close equity", "Previous close (UTC)", "Previous equity",
        ])
    except (AttributeError, KeyError, TypeError, ValueError, InvalidOperation, OverflowError) as error:
        raise StudioError(f"Period data-quality error: {error}") from error


def _bars_held(value: Any) -> int:
    parsed = int(value)
    if parsed != value:
        raise ValueError("Bars held must be an integer")
    return parsed


def trades_frame(rows: list[dict[str, Any]]):
    import pandas as pd

    required = ("symbol", "entryTimeUtc", "exitTimeUtc", "quantity", "entryPrice", "exitPrice", "fees", "netProfit", "barsHeld")
    try:
        if any(any(key not in row for key in required) for row in rows):
            raise KeyError("missing trade field")
        frame = pd.DataFrame(
            {
                "Symbol": [row["symbol"] for row in rows],
                "Entry (UTC)": pd.to_datetime([row["entryTimeUtc"] for row in rows], utc=True, errors="raise"),
                "Exit (UTC)": pd.to_datetime([row["exitTimeUtc"] for row in rows], utc=True, errors="raise"),
                "Quantity": [_finite_float(row["quantity"]) for row in rows],
                "Entry price": [_finite_float(row["entryPrice"]) for row in rows],
                "Exit price": [_finite_float(row["exitPrice"]) for row in rows],
                "Fees": [_finite_float(row["fees"]) for row in rows],
                "Net profit": [_finite_float(row["netProfit"]) for row in rows],
                "Bars held": [_bars_held(row["barsHeld"]) for row in rows],
            }
        )
        frame["Return %"] = pd.array(
            [None if row.get("returnPercent") is None else _finite_float(row["returnPercent"]) for row in rows],
            dtype="object",
        )
    except (KeyError, TypeError, ValueError, OverflowError) as error:
        raise ValueError("Invalid trade payload") from error
    return frame[["Symbol", "Entry (UTC)", "Exit (UTC)", "Quantity", "Entry price", "Exit price", "Fees", "Net profit", "Return %", "Bars held"]]
