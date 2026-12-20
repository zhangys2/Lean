from __future__ import annotations

import json
import sys
import unittest
from datetime import datetime, timezone
from decimal import Decimal
from pathlib import Path
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.request import Request

sys.path.insert(0, str(Path(__file__).resolve().parent))

from analytics import (
    ArtifactUnavailable,
    Page,
    StudioAPIError,
    StudioClient,
    StudioError,
    completed_runs,
    curve_frame,
    format_metric,
    metric_rows,
    normalize_base_url,
    trades_frame,
    valid_run_id,
)


class FakeResponse:
    def __init__(self, payload, headers=None, status=200):
        self.status = status
        self.headers = headers or {"Content-Type": "application/json"}
        self.body = payload if isinstance(payload, bytes) else json.dumps(payload).encode()

    def __enter__(self):
        return self

    def __exit__(self, *args):
        return False

    def close(self):
        pass

    def read(self, limit=-1):
        return self.body if limit < 0 else self.body[:limit]


class ClientTests(unittest.TestCase):
    def test_only_literal_loopback_base_urls_are_accepted(self):
        self.assertEqual(normalize_base_url(" http://127.0.0.1:5080/ "), "http://127.0.0.1:5080")
        self.assertEqual(normalize_base_url("http://localhost:5080"), "http://localhost:5080")
        self.assertEqual(normalize_base_url("https://[::1]:5080"), "https://[::1]:5080")
        for value in (
            "http://example.com", "http://127.0.0.1.evil.example", "http://user@127.0.0.1",
            "http://127.0.0.1:5080/api", "http://127.0.0.1:5080/?x=1", "file:///etc/passwd",
            "http://127.0.0.1:bad",
        ):
            with self.subTest(value=value), self.assertRaises(StudioError):
                normalize_base_url(value)

    def test_run_ids_cannot_change_the_request_path(self):
        self.assertTrue(valid_run_id("run-20261220-015657-0aaefd7475f1"))
        for value in ("../secret", "a/b", "", "a" * 65, "bad.id"):
            with self.subTest(value=value), self.assertRaises(StudioError):
                StudioClient("http://127.0.0.1:5080").get_result(value)

    def test_requests_are_get_only_and_bounded(self):
        captured = []

        def opener(request, timeout):
            captured.append((request, timeout))
            return FakeResponse({"ok": True})

        client = StudioClient("http://127.0.0.1:5080", opener=opener, timeout=3)
        self.assertEqual(client._get_json("/api/runs", 100), {"ok": True})
        request, timeout = captured[0]
        self.assertEqual(request.get_method(), "GET")
        self.assertIsNone(request.data)
        self.assertEqual(request.get_header("Accept"), "application/json")
        self.assertEqual(timeout, 3)

        with patch.object(client, "_opener", lambda *args, **kwargs: FakeResponse(b"x" * 101)):
            with self.assertRaisesRegex(StudioError, "exceeds"):
                client._get_json("/api/runs", 100)

    def test_page_headers_are_required_and_checked(self):
        headers = {
            "Content-Type": "application/json", "X-Total-Count": "1",
            "X-Offset": "0", "X-Limit": "1", "X-Availability": "available",
        }
        client = StudioClient(
            "http://127.0.0.1:5080",
            opener=lambda *args, **kwargs: FakeResponse([{"timeUtc": "2024-01-01T00:00:00Z"}], headers),
        )
        self.assertEqual(client._page("run-1", "curve", 0, 1).total, 1)
        client._opener = lambda *args, **kwargs: FakeResponse([], {"Content-Type": "application/json"})
        with self.assertRaisesRegex(StudioError, "X-Total-Count"):
            client._page("run-1", "curve", 0, 1)
        client._opener = lambda *args, **kwargs: FakeResponse([{}], {**headers, "X-Total-Count": "0"})
        with self.assertRaisesRegex(StudioError, "inconsistent"):
            client._page("run-1", "curve", 0, 1)

    def test_non_standard_json_numbers_are_rejected(self):
        client = StudioClient(
            "http://127.0.0.1:5080",
            opener=lambda *args, **kwargs: FakeResponse(b'{"value":NaN}'),
        )
        with self.assertRaisesRegex(StudioError, "malformed JSON"):
            client.list_runs()

    def test_http_errors_are_bounded_and_actionable(self):
        error = HTTPError(
            "http://127.0.0.1:5080/api/runs", 503, "unavailable", {},
            FakeResponse(b'{"error":"runner-unavailable"}'),
        )
        client = StudioClient("http://127.0.0.1:5080", opener=lambda *args, **kwargs: (_ for _ in ()).throw(error))
        with self.assertRaisesRegex(StudioAPIError, "503.*runner-unavailable"):
            client.list_runs()

    def test_missing_artifact_has_its_own_error(self):
        error = HTTPError(
            "http://127.0.0.1:5080/api/results/r/curve", 404, "missing", {},
            FakeResponse(b'{"error":"unavailable","section":"curve","reason":"not recorded"}'),
        )
        client = StudioClient("http://127.0.0.1:5080", opener=lambda *args, **kwargs: (_ for _ in ()).throw(error))
        with self.assertRaises(ArtifactUnavailable) as caught:
            client.get_curve("run-1")
        self.assertEqual(caught.exception.section, "curve")
        self.assertEqual(caught.exception.reason, "not recorded")


class PaginationTests(unittest.TestCase):
    def setUp(self):
        self.client = StudioClient("http://127.0.0.1:5080", page_size=2)

    def install_pages(self, total, fail_stall=False, change_total=False):
        calls = []

        def page(run_id, section, offset, limit):
            calls.append((offset, limit))
            if fail_stall and offset:
                return Page([], total)
            row_total = total + 1 if change_total and offset else total
            rows = [{"n": n} for n in range(offset, min(offset + limit, total))]
            return Page(rows, row_total)

        self.client._page = page
        return calls

    def test_trades_are_paginated_and_cap_is_explicit(self):
        calls = self.install_pages(5)
        page = self.client.get_trades("run-1", max_rows=10)
        self.assertEqual([row["n"] for row in page.rows], [0, 1, 2, 3, 4])
        self.assertEqual(calls, [(0, 2), (2, 2), (4, 1)])
        self.assertFalse(page.truncated)

        self.install_pages(5)
        page = self.client.get_trades("run-1", max_rows=3)
        self.assertEqual(len(page.rows), 3)
        self.assertEqual(page.total, 5)
        self.assertTrue(page.truncated)
        self.assertFalse(page.sampled)

    def test_curve_sample_spans_the_whole_series(self):
        self.client = StudioClient("http://127.0.0.1:5080", page_size=100)
        calls = self.install_pages(1000)
        page = self.client.get_curve("run-1", max_points=200)
        self.assertEqual(calls, [(0, 100), (900, 100)])
        self.assertEqual(len(page.rows), 200)
        self.assertEqual(page.rows[0]["n"], 0)
        self.assertEqual(page.rows[-1]["n"], 999)
        self.assertEqual(page.total, 1000)
        self.assertTrue(page.truncated)
        self.assertTrue(page.sampled)

    def test_overlapping_curve_pages_are_deduplicated(self):
        self.client = StudioClient("http://127.0.0.1:5080", page_size=200)
        self.install_pages(201)
        page = self.client.get_curve("run-1", max_points=200)
        indices = [row["n"] for row in page.rows]
        self.assertEqual(len(indices), 200)
        self.assertEqual(len(set(indices)), 200)
        self.assertEqual(indices[0], 0)
        self.assertEqual(indices[-1], 200)

    def test_small_curve_is_loaded_without_sampling(self):
        calls = self.install_pages(3)
        page = self.client.get_curve("run-1", max_points=10)
        self.assertEqual(len(page.rows), 3)
        self.assertEqual(calls, [(0, 2), (2, 1)])
        self.assertFalse(page.sampled)
        self.assertFalse(page.truncated)

    def test_stalled_or_changed_pages_are_rejected(self):
        self.install_pages(5, fail_stall=True)
        with self.assertRaisesRegex(StudioError, "no progress"):
            self.client.get_trades("run-1")
        self.install_pages(5, change_total=True)
        with self.assertRaisesRegex(StudioError, "changed"):
            self.client.get_trades("run-1")


class ViewTests(unittest.TestCase):
    def test_completed_runs_are_filtered_and_sorted(self):
        runs = [
            {"id": "old", "status": "completed", "resultId": "old", "completedUtc": "2024-01-01T00:00:00Z"},
            {"id": "running", "status": "running", "resultId": "running"},
            {"id": "new", "status": "Completed", "resultId": "new", "completedUtc": "2025-01-01T00:00:00+00:00"},
            {"id": "no-result", "status": "completed", "resultId": ""},
        ]
        self.assertEqual([run["id"] for run in completed_runs(runs)], ["new", "old"])

    def test_metrics_preserve_missing_values_and_units(self):
        result = {
            "configuration": {"accountCurrency": "USD"},
            "scoreCard": {
                "availability": "available", "netProfit": Decimal("-12.345"),
                "netProfitPercent": None, "maximumDrawdown": Decimal("-20"),
                "sharpeRatio": Decimal("1.23456"), "tradeCount": 0,
            },
        }
        rows = metric_rows(result)
        values = {row["key"]: row for row in rows}
        self.assertEqual(format_metric(values["netProfit"]), "-$12.35 USD")
        self.assertEqual(format_metric(values["netProfitPercent"]), "not recorded")
        self.assertEqual(format_metric(values["tradeCount"]), "0")
        self.assertEqual(format_metric(values["sharpeRatio"]), "1.2346")

        result["scoreCard"] = {"availability": "unavailable", "reason": "artifact missing"}
        self.assertEqual(metric_rows(result), [])

    def test_non_finite_and_fractional_values_are_rejected(self):
        with self.assertRaisesRegex(StudioError, "Invalid metric"):
            format_metric({"value": Decimal("NaN"), "unit": "ratio"})
        with self.assertRaisesRegex(ValueError, "curve"):
            curve_frame([{
                "timeUtc": "2024-01-01T00:00:00Z", "equity": Decimal("Infinity"),
                "drawdown": Decimal("0"), "drawdownPercent": Decimal("0"),
            }])
        row = dict(populated_data().trades.rows[0])
        row["barsHeld"] = Decimal("1.5")
        with self.assertRaisesRegex(ValueError, "trade"):
            trades_frame([row])

    def test_frames_validate_and_convert_source_rows(self):
        curve = curve_frame([
            {"timeUtc": "2024-01-01T00:00:00Z", "equity": Decimal("100.5"), "drawdown": Decimal("0"), "drawdownPercent": Decimal("0")},
            {"timeUtc": "2024-01-01T01:00:00Z", "equity": Decimal("99.5"), "drawdown": Decimal("-1"), "drawdownPercent": Decimal("-0.99")},
        ])
        self.assertEqual(list(curve.columns), ["Equity", "Drawdown", "Drawdown %"])
        self.assertEqual(curve.iloc[0]["Equity"], 100.5)
        self.assertEqual(str(curve.index.tz), "UTC")

        trades = trades_frame([{
            "symbol": "SPY R735QTJ8XC9X", "entryTimeUtc": "2024-01-01T00:00:00Z",
            "exitTimeUtc": "2024-01-01T01:00:00Z", "quantity": Decimal("1"),
            "entryPrice": Decimal("100"), "exitPrice": Decimal("99"), "fees": Decimal("1"),
            "netProfit": Decimal("-2"), "returnPercent": None, "barsHeld": 3,
        }])
        self.assertEqual(trades.iloc[0]["Symbol"], "SPY R735QTJ8XC9X")
        self.assertIsNone(trades.iloc[0]["Return %"])

        with self.assertRaisesRegex(ValueError, "curve"):
            curve_frame([{"timeUtc": "2024-01-01T00:00:00Z"}])
        with self.assertRaisesRegex(ValueError, "trade"):
            trades_frame([{"symbol": "SPY"}])


class FakeData:
    def __init__(self, runs=None, result=None, curve=None, trades=None, error=None):
        self.runs = runs or []
        self.result = result or {}
        self.curve = curve or Page([], 0)
        self.trades = trades or Page([], 0)
        self.error = error

    def list_runs(self):
        if self.error:
            raise self.error
        return self.runs

    def get_result(self, run_id):
        return self.result

    def get_curve(self, run_id):
        if isinstance(self.curve, Exception):
            raise self.curve
        return self.curve

    def get_trades(self, run_id):
        if isinstance(self.trades, Exception):
            raise self.trades
        return self.trades


def populated_data():
    run_id = "run-1"
    return FakeData(
        runs=[{
            "id": run_id, "resultId": run_id, "status": "completed",
            "strategy": "WorkspaceStrategies.Smoke", "completedUtc": "2025-01-01T00:00:00Z",
        }],
        result={
            "run": {"id": run_id, "status": "Completed", "startedUtc": "2025-01-01T00:00:00Z", "completedUtc": "2025-01-01T01:00:00Z"},
            "strategy": {"name": "Smoke"},
            "configuration": {"accountCurrency": "USD", "symbols": {"value": ["SPY"]}},
            "scoreCard": {"availability": "available", "netProfit": Decimal("12.345"), "tradeCount": 1, "sharpeRatio": Decimal("1.5")},
        },
        curve=Page([
            {"timeUtc": "2025-01-01T00:00:00Z", "equity": Decimal("100"), "drawdown": Decimal("0"), "drawdownPercent": Decimal("0")},
            {"timeUtc": "2025-01-01T01:00:00Z", "equity": Decimal("112.345"), "drawdown": Decimal("0"), "drawdownPercent": Decimal("0")},
        ], 2),
        trades=Page([{
            "symbol": "SPY R735QTJ8XC9X", "entryTimeUtc": "2025-01-01T00:00:00Z",
            "exitTimeUtc": "2025-01-01T01:00:00Z", "quantity": Decimal("1"),
            "entryPrice": Decimal("100"), "exitPrice": Decimal("112"), "fees": Decimal("1"),
            "netProfit": Decimal("11"), "returnPercent": Decimal("10"), "barsHeld": 3,
        }], 1),
    )


class AppTests(unittest.TestCase):
    def run_app(self, data):
        from types import ModuleType
        from streamlit.testing.v1 import AppTest

        module = ModuleType(f"_wlstyle_analytics_test_data_{id(data)}")
        module.data = data
        sys.modules[module.__name__] = module
        self.addCleanup(sys.modules.pop, module.__name__, None)
        script = f"""
import sys
from app import render_dashboard
render_dashboard(sys.modules["{module.__name__}"].data, "http://127.0.0.1:5080")
"""
        app = AppTest.from_string(script, default_timeout=15)
        app.run()
        self.assertFalse(app.exception, [item.value for item in app.exception])
        return app

    def test_populated_dashboard(self):
        app = self.run_app(populated_data())
        self.assertEqual(app.title[0].value, "WLStyle Analytics")
        self.assertGreaterEqual(len(app.metric), 3)
        self.assertEqual(app.selectbox[0].value, "run-1")
        self.assertGreaterEqual(len(app.dataframe), 1)

    def test_no_completed_runs(self):
        app = self.run_app(FakeData())
        self.assertTrue(any("No completed runs" in item.value for item in app.info))

    def test_unavailable_artifacts_are_explicit(self):
        data = populated_data()
        data.result["scoreCard"] = {"availability": "unavailable", "reason": "artifact missing"}
        data.curve = ArtifactUnavailable("curve", "not recorded")
        data.trades = ArtifactUnavailable("closedTrades", "not recorded")
        app = self.run_app(data)
        messages = [item.value for item in app.info] + [item.value for item in app.warning]
        self.assertTrue(any("artifact missing" in message for message in messages))
        self.assertTrue(any("curve unavailable" in message for message in messages))
        self.assertTrue(any("closedTrades unavailable" in message for message in messages))

    def test_selected_run_metadata_does_not_use_the_first_run(self):
        data = populated_data()
        other = dict(data.runs[0])
        other.update(id="run-0", resultId="run-0", strategy="Other.Strategy", completedUtc="2024-01-01T00:00:00Z")
        data.runs.insert(0, other)
        data.result["strategy"] = {}
        app = self.run_app(data)
        self.assertEqual(app.selectbox[0].value, "run-1")
        self.assertTrue(any("WorkspaceStrategies.Smoke" in item.value for item in app.subheader))

    def test_symbol_filter_updates_the_trade_table(self):
        app = self.run_app(populated_data())
        app.multiselect[0].set_value([]).run()
        self.assertFalse(app.exception)
        self.assertTrue(app.dataframe[0].value.empty)
        app.multiselect[0].set_value(["SPY R735QTJ8XC9X"]).run()
        self.assertFalse(app.exception)
        self.assertEqual(len(app.dataframe[0].value), 1)

    def test_api_error_is_displayed(self):
        app = self.run_app(FakeData(error=StudioAPIError("Studio API returned HTTP 503", 503)))
        self.assertTrue(any("503" in item.value for item in app.error))


if __name__ == "__main__":
    unittest.main()
