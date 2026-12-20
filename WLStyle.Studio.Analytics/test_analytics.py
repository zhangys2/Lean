from __future__ import annotations

import copy
import inspect
import json
import os
import sys
import unittest
from decimal import Decimal
from pathlib import Path
from unittest.mock import call, patch
from urllib.error import HTTPError
from urllib.request import HTTPHandler, HTTPRedirectHandler, ProxyHandler

sys.path.insert(0, str(Path(__file__).resolve().parent))

from analytics import (
    ArtifactUnavailable,
    ResponseTooLarge,
    StudioAPIError,
    StudioClient,
    StudioError,
    completed_runs,
    curve_frame,
    curve_page,
    format_metric,
    metric_rows,
    normalize_base_url,
    trades_frame,
    trades_page,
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
    def test_only_loopback_ip_literals_are_accepted(self):
        self.assertEqual(normalize_base_url(" http://127.0.0.1:5080/ "), "http://127.0.0.1:5080")
        self.assertEqual(normalize_base_url("https://[::1]:5080"), "https://[::1]:5080")
        for value in (
            "http://localhost:5080", "http://example.com", "http://127.0.0.1.evil.example",
            "http://user@127.0.0.1", "http://127.0.0.1:5080/api", "http://127.0.0.1:5080/?x=1",
            "file:///etc/passwd", "http://127.0.0.1:bad",
        ):
            with self.subTest(value=value), self.assertRaises(StudioError):
                normalize_base_url(value)

    def test_default_opener_disables_proxies_and_redirects(self):
        client = StudioClient("http://127.0.0.1:5080")
        director = client._opener.__self__
        for handler in director.handlers:
            if isinstance(handler, ProxyHandler):
                self.assertEqual(handler.proxies, {})
        self.assertTrue(any(isinstance(handler, HTTPHandler) for handler in director.handle_open["http"]))
        self.assertFalse(any(type(handler) is HTTPRedirectHandler for handler in director.handlers))
        redirect = next(handler for handler in director.handlers if type(handler).__name__ == "_NoRedirectHandler")
        self.assertIsNone(redirect.redirect_request(None, None, 302, None, None, "http://example.com"))

    def test_client_exposes_no_mutation_methods(self):
        methods = {
            name for name, member in inspect.getmembers(StudioClient, inspect.isfunction)
            if not name.startswith("_")
        }
        self.assertEqual(methods, {"list_runs", "get_result"})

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

    def test_oversized_run_list_has_an_actionable_error(self):
        client = StudioClient("http://127.0.0.1:5080")
        with patch.object(client, "_get_json", side_effect=ResponseTooLarge("too large")):
            with self.assertRaisesRegex(StudioError, "Workspace"):
                client.list_runs()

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

    def test_result_json_preserves_decimal_values(self):
        client = StudioClient(
            "http://127.0.0.1:5080",
            opener=lambda *args, **kwargs: FakeResponse(b'{"configuration":{"accountCurrency":"USD"},"scoreCard":{"availability":"available","netProfit":-12.345}}'),
        )
        result = client.get_result("run-1")
        row = next(row for row in metric_rows(result) if row["key"] == "netProfit")
        self.assertIsInstance(row["value"], Decimal)
        self.assertEqual(format_metric(row), "-$12.35 USD")


class ArtifactTests(unittest.TestCase):
    def result(self, curve_rows, trade_rows):
        curve_rows = [
            {"timeUtc": "2025-01-01T00:00:00Z", "equity": Decimal(0), "drawdown": Decimal(0), **row}
            for row in curve_rows
        ]
        trade_rows = [
            {
                "symbol": "SPY", "entryTimeUtc": "2025-01-01T00:00:00Z", "exitTimeUtc": "2025-01-01T01:00:00Z",
                "quantity": Decimal(1), "entryPrice": Decimal(1), "exitPrice": Decimal(1),
                "fees": Decimal(0), "netProfit": Decimal(0), "barsHeld": 1, **row,
            }
            for row in trade_rows
        ]
        return {
            "scoreCard": {
                "availability": "available",
                "equityAndDrawdownCurve": {"availability": "available", "reason": None, "value": curve_rows},
                "closedTrades": {"availability": "available", "reason": None, "value": trade_rows},
            }
        }

    def test_curve_sample_is_evenly_spaced_across_the_full_series(self):
        rows = [{"n": n} for n in range(1000)]
        page = curve_page(self.result(rows, []), max_points=200)
        self.assertEqual([row["n"] for row in page.rows], [i * 999 // 199 for i in range(200)])
        self.assertEqual(page.total, 1000)
        self.assertTrue(page.sampled)
        self.assertTrue(page.truncated)

    def test_small_curve_is_not_sampled(self):
        page = curve_page(self.result([{"n": 1}, {"n": 2}], []), max_points=200)
        self.assertEqual(len(page.rows), 2)
        self.assertFalse(page.sampled)
        self.assertFalse(page.truncated)

    def test_trade_cap_is_explicit(self):
        page = trades_page(self.result([], [{"n": n} for n in range(5)]), max_rows=3)
        self.assertEqual([row["n"] for row in page.rows], [0, 1, 2])
        self.assertEqual(page.total, 5)
        self.assertTrue(page.truncated)
        self.assertFalse(page.sampled)

    def test_required_fields_are_checked_before_sampling(self):
        result = self.result([{"n": 1}], [])
        del result["scoreCard"]["equityAndDrawdownCurve"]["value"][0]["equity"]
        with self.assertRaisesRegex(StudioError, "required fields"):
            curve_page(result, max_points=1)

    def test_unavailable_and_malformed_artifacts_are_distinct(self):
        result = self.result([], [])
        result["scoreCard"]["equityAndDrawdownCurve"] = {"availability": "unavailable", "reason": "not recorded"}
        with self.assertRaises(ArtifactUnavailable) as caught:
            curve_page(result)
        self.assertEqual(caught.exception.reason, "not recorded")
        result["scoreCard"]["closedTrades"]["value"] = None
        with self.assertRaisesRegex(StudioError, "trades"):
            trades_page(result)
        result["scoreCard"] = {"availability": "unavailable", "reason": "artifact missing"}
        with self.assertRaisesRegex(ArtifactUnavailable, "artifact missing"):
            trades_page(result)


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
        values = {row["key"]: row for row in metric_rows(result)}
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
        row = dict(populated_data().result["scoreCard"]["closedTrades"]["value"][0])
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
        trades = trades_frame(populated_data().result["scoreCard"]["closedTrades"]["value"])
        self.assertEqual(trades.iloc[0]["Symbol"], "SPY R735QTJ8XC9X")
        with self.assertRaisesRegex(ValueError, "curve"):
            curve_frame([{"timeUtc": "2024-01-01T00:00:00Z"}])
        with self.assertRaisesRegex(ValueError, "trade"):
            trades_frame([{"symbol": "SPY"}])


class FakeData:
    def __init__(self, runs=None, result=None, error=None, results=None):
        self.runs = runs or []
        self.result = result or {}
        self.results = results or {}
        self.error = error
        self.run_calls = []
        self.result_calls = []

    def list_runs(self):
        self.run_calls.append("runs")
        if self.error:
            raise self.error
        return self.runs

    def get_result(self, run_id):
        self.result_calls.append(run_id)
        return self.results.get(run_id, self.result)


def populated_data():
    run_id = "run-1"
    curve = [
        {"timeUtc": "2025-01-01T00:00:00Z", "equity": Decimal("100"), "drawdown": Decimal("0"), "drawdownPercent": Decimal("0")},
        {"timeUtc": "2025-01-01T01:00:00Z", "equity": Decimal("112.345"), "drawdown": Decimal("0"), "drawdownPercent": Decimal("0")},
    ]
    trades = [{
        "symbol": "SPY R735QTJ8XC9X", "entryTimeUtc": "2025-01-01T00:00:00Z",
        "exitTimeUtc": "2025-01-01T01:00:00Z", "quantity": Decimal("1"),
        "entryPrice": Decimal("100"), "exitPrice": Decimal("112"), "fees": Decimal("1"),
        "netProfit": Decimal("11"), "returnPercent": Decimal("10"), "barsHeld": 3,
    }]
    return FakeData(
        runs=[{
            "id": run_id, "resultId": run_id, "status": "completed",
            "strategy": "WorkspaceStrategies.Smoke", "completedUtc": "2025-01-01T00:00:00Z",
        }],
        result={
            "run": {"id": run_id, "status": "Completed", "startedUtc": "2025-01-01T00:00:00Z", "completedUtc": "2025-01-01T01:00:00Z"},
            "strategy": {"name": "Smoke", "parameters": {"Fast": "12"}},
            "configuration": {
                "accountCurrency": "USD", "symbols": {"value": ["SPY"], "reason": "derived"},
                "dataset": {"value": "local-lean"}, "resolution": {"value": "Minute"},
                "startDate": "2025-01-01T00:00:00Z", "endDate": "2025-01-02T00:00:00Z",
                "startingCapital": {"value": "100000"},
            },
            "scoreCard": {
                "availability": "available", "netProfit": Decimal("12.345"), "tradeCount": 1, "sharpeRatio": Decimal("1.5"),
                "equityAndDrawdownCurve": {"availability": "available", "reason": None, "value": curve},
                "closedTrades": {"availability": "available", "reason": None, "value": trades},
            },
        },
    )


class AppTests(unittest.TestCase):
    def module_for(self, data):
        from types import ModuleType
        module = ModuleType(f"_wlstyle_analytics_test_data_{id(data)}")
        module.data = data
        sys.modules[module.__name__] = module
        self.addCleanup(sys.modules.pop, module.__name__, None)
        return module

    def run_script(self, script):
        from streamlit.testing.v1 import AppTest
        app = AppTest.from_string(script, default_timeout=15)
        app.run()
        self.assertFalse(app.exception, [item.value for item in app.exception])
        return app

    def run_app(self, data):
        module = self.module_for(data)
        return self.run_script(f"""
import sys
from app import render_dashboard
render_dashboard(sys.modules["{module.__name__}"].data, "http://127.0.0.1:5080")
""")

    def test_populated_dashboard(self):
        data = populated_data()
        app = self.run_app(data)
        self.assertEqual(app.title[0].value, "WLStyle Analytics")
        self.assertGreaterEqual(len(app.metric), 3)
        self.assertEqual(app.selectbox[0].value, "run-1")
        self.assertGreaterEqual(len(app.dataframe), 1)
        self.assertEqual(data.result_calls, ["run-1"])
        self.assertTrue(any("$12.35 USD" in metric.value for metric in app.metric))
        captions = "\n".join(item.value.replace("\\", "") for item in app.caption)
        for expected in ("Dataset: local-lean", "Resolution: Minute", "derived", "Reported start equity: 100000 USD"):
            self.assertIn(expected, captions)

    def test_dynamic_url_caption_is_not_corrupted(self):
        app = self.run_app(populated_data())
        captions = [item.value for item in app.caption]
        self.assertTrue(any("http://127.0.0.1:5080" in value for value in captions))
        self.assertFalse(any("\\0" in value for value in captions))

    def test_no_completed_runs(self):
        app = self.run_app(FakeData())
        self.assertTrue(any("No completed runs" in item.value for item in app.info))

    def test_unavailable_artifacts_are_explicit(self):
        data = populated_data()
        data.result["scoreCard"] = {"availability": "unavailable", "reason": "artifact missing"}
        app = self.run_app(data)
        messages = [item.value for item in app.info] + [item.value for item in app.warning]
        self.assertTrue(any("artifact missing" in message for message in messages))
        self.assertTrue(any("curve unavailable" in message for message in messages))
        self.assertTrue(any("trades unavailable" in message for message in messages))

    def test_selected_run_metadata_and_identity_are_checked(self):
        data = populated_data()
        other = dict(data.runs[0])
        other.update(id="run-0", resultId="run-0", strategy="Other.Strategy", completedUtc="2024-01-01T00:00:00Z")
        data.runs.insert(0, other)
        data.result["strategy"]["name"] = None
        app = self.run_app(data)
        self.assertEqual(app.selectbox[0].value, "run-1")
        self.assertEqual(data.result_calls, ["run-1"])
        self.assertTrue(any("WorkspaceStrategies.Smoke" in item.value.replace("\\", "") for item in app.subheader))
        data.result["run"]["id"] = "different-run"
        app = self.run_app(data)
        self.assertTrue(any("identity" in item.value for item in app.error))
        del data.result["run"]["id"]
        app = self.run_app(data)
        self.assertTrue(any("identity" in item.value for item in app.error))

    def test_selecting_a_non_first_run_loads_its_own_document(self):
        data = populated_data()
        other_run = dict(data.runs[0])
        other_run.update(id="run-0", resultId="run-0", strategy="Other.Strategy", completedUtc="2024-01-01T00:00:00Z")
        data.runs.append(other_run)
        other_result = copy.deepcopy(data.result)
        other_result["run"]["id"] = "run-0"
        other_result["strategy"]["name"] = "Other"
        other_result["scoreCard"]["netProfit"] = Decimal("99")
        data.results["run-0"] = other_result
        app = self.run_app(data)
        app.selectbox[0].set_value("run-0").run()
        self.assertFalse(app.exception)
        self.assertEqual(data.result_calls[-1], "run-0")
        self.assertTrue(any("Other" in item.value for item in app.subheader))
        self.assertTrue(any("$99.00 USD" in metric.value for metric in app.metric))

    def test_empty_embedded_artifacts_have_explicit_states(self):
        data = populated_data()
        data.result["scoreCard"]["equityAndDrawdownCurve"]["value"] = []
        data.result["scoreCard"]["closedTrades"]["value"] = []
        app = self.run_app(data)
        messages = [item.value for item in app.info]
        self.assertTrue(any("No equity curve points" in message for message in messages))
        self.assertTrue(any("No closed trades" in message for message in messages))

    def test_symbol_filter_updates_the_trade_table(self):
        app = self.run_app(populated_data())
        app.multiselect[0].set_value([]).run()
        self.assertFalse(app.exception)
        self.assertTrue(app.dataframe[0].value.empty)
        app.multiselect[0].set_value(["SPY R735QTJ8XC9X"]).run()
        self.assertFalse(app.exception)
        self.assertEqual(len(app.dataframe[0].value), 1)

    def test_refresh_clears_real_cached_loaders(self):
        data = populated_data()
        module = self.module_for(data)
        app = self.run_script(f"""
import sys
import streamlit as st
from app import render_dashboard
fake = sys.modules["{module.__name__}"].data
@st.cache_data(ttl=60)
def load_runs():
    return fake.list_runs()
@st.cache_data(ttl=60)
def load_result(run_id):
    return fake.get_result(run_id)
class Data:
    def list_runs(self):
        return load_runs()
    def get_result(self, run_id):
        return load_result(run_id)
render_dashboard(Data(), "http://127.0.0.1:5080")
""")
        self.assertEqual(len(data.run_calls), 1)
        app.selectbox[0].set_value("run-1").run()
        self.assertEqual(len(data.run_calls), 1)
        app.button[0].click().run()
        self.assertFalse(app.exception)
        self.assertEqual(len(data.run_calls), 2)

    def test_main_uses_environment_and_live_data_wiring(self):
        data = populated_data()
        module = self.module_for(data)
        script = f"""
import sys
import app
fake = sys.modules["{module.__name__}"].data
fake.base_urls = []
def load_runs(base_url):
    fake.base_urls.append(("runs", base_url))
    return fake.list_runs()
def load_result(base_url, run_id):
    fake.base_urls.append(("result", base_url))
    return fake.get_result(run_id)
app._load_runs = load_runs
app._load_result = load_result
app.main()
"""
        with patch.dict(os.environ, {"WLSTYLE_STUDIO_URL": "http://[::1]:5080"}):
            app = self.run_script(script)
        self.assertEqual(app.title[0].value, "WLStyle Analytics")
        self.assertEqual(data.result_calls, ["run-1"])
        self.assertEqual(data.base_urls, [("runs", "http://[::1]:5080"), ("result", "http://[::1]:5080")])
        captions = "\n".join(item.value.replace("\\", "") for item in app.caption)
        self.assertIn("http://[::1]:5080", captions)

    def test_loader_bodies_construct_clients_with_the_supplied_url(self):
        import app
        self.addCleanup(app.st.cache_data.clear)
        app.st.cache_data.clear()
        with patch("app.StudioClient") as client_type:
            client_type.return_value.list_runs.return_value = []
            client_type.return_value.get_result.return_value = {}
            app._load_runs("http://127.0.0.1:5081")
            app._load_result("http://127.0.0.1:5082", "run-1")
        self.assertEqual(
            client_type.call_args_list,
            [call("http://127.0.0.1:5081"), call("http://127.0.0.1:5082")],
        )

    def test_main_rejects_a_remote_environment_url(self):
        with patch.dict(os.environ, {"WLSTYLE_STUDIO_URL": "http://example.com"}):
            app = self.run_script("import app\napp.main()")
        self.assertTrue(any("loopback" in item.value for item in app.error))

    def test_api_error_is_displayed(self):
        app = self.run_app(FakeData(error=StudioAPIError("Studio API returned HTTP 503", 503)))
        self.assertTrue(any("503" in item.value for item in app.error))


if __name__ == "__main__":
    unittest.main()
