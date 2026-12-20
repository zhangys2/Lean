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
from urllib.parse import quote, urlencode, urlsplit, urlunsplit
from urllib.request import Request, urlopen

DEFAULT_STUDIO_URL = "http://127.0.0.1:5080"
PAGE_SIZE = 200
MAX_PAGE_BYTES = 4 * 1024 * 1024
MAX_RESULT_BYTES = 32 * 1024 * 1024
MAX_TRADE_ROWS = 10_000
CURVE_SAMPLE_POINTS = 2_000
_RUN_ID = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")


class StudioError(Exception):
    """A safe, displayable Studio API or payload error."""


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


def normalize_base_url(value: str) -> str:
    try:
        parsed = urlsplit(value.strip())
        port = parsed.port
    except (ValueError, AttributeError) as error:
        raise StudioError("Studio URL is invalid.") from error
    host = parsed.hostname
    try:
        loopback = host == "localhost" or ip_address(host).is_loopback
    except ValueError:
        loopback = False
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


def _int_header(headers: Any, name: str) -> int:
    value = _header(headers, name)
    try:
        parsed = int(value) if value is not None else -1
    except ValueError as error:
        raise StudioError(f"Studio API returned an invalid {name} header.") from error
    if parsed < 0:
        raise StudioError(f"Studio API returned an invalid {name} header.")
    return parsed


class StudioClient:
    def __init__(
        self,
        base_url: str = DEFAULT_STUDIO_URL,
        *,
        timeout: float = 10,
        page_size: int = PAGE_SIZE,
        opener=urlopen,
    ):
        self.base_url = normalize_base_url(base_url)
        if not 1 <= page_size <= PAGE_SIZE:
            raise ValueError("page_size must be between 1 and 200")
        self.timeout = timeout
        self.page_size = page_size
        self._opener = opener

    def _get_response(self, path: str, max_bytes: int) -> tuple[Any, Any]:
        request = Request(
            self.base_url + path,
            headers={"Accept": "application/json"},
            method="GET",
        )
        try:
            with self._opener(request, timeout=self.timeout) as response:
                content_type = _header(response.headers, "Content-Type") or ""
                raw = response.read(max_bytes + 1)
                status = getattr(response, "status", 200)
                headers = response.headers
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
            raise StudioError(f"Studio API response exceeds the {max_bytes}-byte limit.")
        if status != 200:
            payload = _error_payload(raw)
            raise StudioAPIError(_error_detail(payload, status), status, payload)
        if not content_type.lower().startswith("application/json"):
            raise StudioError("Studio API returned a non-JSON response.")
        try:
            return json.loads(raw, parse_float=Decimal, parse_constant=_reject_json_constant), headers
        except (ValueError, UnicodeDecodeError) as error:
            raise StudioError("Studio API returned malformed JSON.") from error

    def _get_json(self, path: str, max_bytes: int) -> Any:
        return self._get_response(path, max_bytes)[0]

    def list_runs(self) -> list[dict[str, Any]]:
        payload = self._get_json("/api/runs", MAX_PAGE_BYTES)
        if not isinstance(payload, list) or any(not isinstance(row, dict) for row in payload):
            raise StudioError("Studio API returned an invalid run list.")
        return payload

    def get_result(self, run_id: str) -> dict[str, Any]:
        run_id = _require_run_id(run_id)
        payload = self._get_json(f"/api/results/{quote(run_id, safe='')}", MAX_RESULT_BYTES)
        if not isinstance(payload, dict):
            raise StudioError("Studio API returned an invalid result document.")
        return payload

    def _page(self, run_id: str, section: str, offset: int, limit: int) -> Page:
        if section not in {"curve", "trades"}:
            raise ValueError("Unknown artifact section")
        run_id = _require_run_id(run_id)
        query = urlencode({"offset": offset, "limit": limit})
        path = f"/api/results/{quote(run_id, safe='')}/{section}?{query}"
        try:
            payload, headers = self._get_response(path, MAX_PAGE_BYTES)
        except StudioAPIError as error:
            if error.status == 404:
                section_name = str(error.payload.get("section") or section)
                reason = str(error.payload.get("reason") or error.payload.get("error") or "not recorded")
                raise ArtifactUnavailable(section_name, reason) from error
            raise
        if not isinstance(payload, list) or any(not isinstance(row, dict) for row in payload):
            raise StudioError(f"Studio API returned an invalid {section} page.")
        total = _int_header(headers, "X-Total-Count")
        returned_offset = _int_header(headers, "X-Offset")
        returned_limit = _int_header(headers, "X-Limit")
        if (
            returned_offset != offset
            or not 1 <= returned_limit <= limit
            or len(payload) > returned_limit
            or len(payload) > total
            or offset + len(payload) > total
        ):
            raise StudioError(f"Studio API returned inconsistent {section} pagination headers.")
        return Page(payload, total)

    def _collect_sequential(self, run_id: str, section: str, first: Page, max_rows: int) -> Page:
        target = min(first.total, max_rows)
        rows = list(first.rows[:target])
        while len(rows) < target:
            page = self._page(run_id, section, len(rows), min(self.page_size, target - len(rows)))
            if page.total != first.total:
                raise StudioError(f"Studio {section} total changed during pagination.")
            if not page.rows:
                raise StudioError(f"Studio {section} pagination made no progress.")
            rows.extend(page.rows[: target - len(rows)])
        return Page(rows, first.total, truncated=first.total > len(rows))

    def get_trades(self, run_id: str, max_rows: int = MAX_TRADE_ROWS) -> Page:
        if max_rows < 1:
            raise ValueError("max_rows must be positive")
        first = self._page(run_id, "trades", 0, min(self.page_size, max_rows))
        return self._collect_sequential(run_id, "trades", first, max_rows)

    def get_curve(self, run_id: str, max_points: int = CURVE_SAMPLE_POINTS) -> Page:
        if max_points < 1:
            raise ValueError("max_points must be positive")
        first = self._page(run_id, "curve", 0, min(self.page_size, max_points))
        if first.total <= max_points:
            return self._collect_sequential(run_id, "curve", first, max_points)
        page_count = max(2, math.ceil(max_points / self.page_size))
        last_start = max(0, first.total - self.page_size)
        offsets = sorted({i * last_start // (page_count - 1) for i in range(page_count)})
        indexed_rows: dict[int, dict[str, Any]] = {}
        for offset in offsets:
            page = first if offset == 0 else self._page(run_id, "curve", offset, self.page_size)
            if page.total != first.total:
                raise StudioError("Studio curve total changed during sampling.")
            for index, row in enumerate(page.rows, start=offset):
                previous = indexed_rows.setdefault(index, row)
                if previous != row:
                    raise StudioError("Studio curve rows changed during sampling.")
        rows = [indexed_rows[index] for index in sorted(indexed_rows)]
        return Page(_even_sample(rows, max_points), first.total, truncated=True, sampled=True)


def _even_sample(rows: list[dict[str, Any]], count: int) -> list[dict[str, Any]]:
    if len(rows) <= count:
        return list(rows)
    if count == 1:
        return [rows[0]]
    indices = sorted({i * (len(rows) - 1) // (count - 1) for i in range(count)})
    return [rows[index] for index in indices]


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
    return sorted(
        eligible,
        key=lambda run: _timestamp(run.get("completedUtc") or run.get("createdUtc")),
        reverse=True,
    )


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
    if not isinstance(result, dict):
        raise StudioError("Invalid result document.")
    score = result.get("scoreCard")
    if not isinstance(score, dict):
        raise StudioError("Invalid ScoreCard payload.")
    if score.get("availability") != "available":
        return []
    configuration = result.get("configuration") or {}
    if not isinstance(configuration, dict):
        raise StudioError("Invalid result configuration.")
    currency = configuration.get("accountCurrency") or ""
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
    except (InvalidOperation, ValueError, KeyError) as error:
        raise StudioError("Invalid metric value.") from error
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
    except (KeyError, TypeError, ValueError) as error:
        raise ValueError("Invalid curve payload") from error
    frame.index.name = "Time (UTC)"
    return frame.sort_index()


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
    except (KeyError, TypeError, ValueError) as error:
        raise ValueError("Invalid trade payload") from error
    return frame[["Symbol", "Entry (UTC)", "Exit (UTC)", "Quantity", "Entry price", "Exit price", "Fees", "Net profit", "Return %", "Bars held"]]


def _bars_held(value: Any) -> int:
    parsed = int(value)
    if parsed != value:
        raise ValueError("Bars held must be an integer")
    return parsed
