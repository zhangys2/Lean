from __future__ import annotations

import json
import os
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

ROOT = Path(__file__).resolve().parent
LIVE_PORTS = {5080, 8501}


def wait_port(process, path, pattern):
    deadline = time.monotonic() + 40
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"temporary process exited ({process.returncode}) before publishing {path.name}")
        if path.exists():
            match = re.search(pattern, path.read_text())
            if match:
                port = int(match[1])
                if not port or port in LIVE_PORTS:
                    raise RuntimeError(f"unsafe temporary port: {port}")
                return port
        time.sleep(0.05)
    raise RuntimeError(f"temporary process did not publish a port in {path.name}")


def stop_process(process):
    for sig, timeout in ((signal.SIGTERM, 8), (signal.SIGKILL, 5)):
        if process.poll() is not None:
            return
        try:
            os.killpg(process.pid, sig)
        except ProcessLookupError:
            pass
        except PermissionError:
            process.send_signal(sig)
        try:
            process.wait(timeout=timeout)
            return
        except subprocess.TimeoutExpired:
            if sig == signal.SIGKILL:
                raise


def row(start, end, value, reason=None):
    return {"periodStart": start, "periodEnd": end, "return": value, "reason": reason,
            "previousCloseTimeUtc": None, "previousCloseEquity": None, "closeTimeUtc": None,
            "closeEquity": None, "isPartial": False, "warnings": []}


class FakeStudio(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == "/api/runs":
            payload = [{"resultId": "browser-run", "status": "Completed", "strategy": "BrowserFixture"}]
        elif self.path == "/api/results/browser-run":
            payload = {
                "run": {"id": "browser-run", "status": "Completed"},
                "strategy": {"name": "BrowserFixture", "parameters": {}},
                "configuration": {"accountCurrency": "USD", "symbols": {"value": []}},
                "scoreCard": {"availability": "unavailable", "reason": "fixture only"},
                "monthlyReturns": {
                    "availability": "partial", "unit": "fraction", "reason": "boundary gap",
                    "timeZoneId": "America/New_York", "enablementTimeZoneId": "America/New_York",
                    "tzdbVersion": "2025b", "provenance": "ScoreCard",
                    "coverage": {"configuredStartLocal": "2024-01-01", "configuredEndLocal": "2024-05-31"},
                    "periods": [
                        row("2024-01-01", "2024-01-31", 0.12),
                        row("2024-02-01", "2024-02-29", None, "missing-current-close"),
                        row("2024-03-01", "2024-03-31", -0.05),
                        row("2024-04-01", "2024-04-30", 0.10),
                        row("2024-05-01", "2024-05-31", 0.09),
                    ],
                },
                "annualReturns": {
                    "availability": "partial", "unit": "fraction",
                    "periods": [
                        row("2023-01-01", "2023-12-31", 0.09),
                        row("2024-01-01", "2024-12-31", 0.25),
                        row("2025-01-01", "2025-12-31", None, "missing-current-close"),
                    ],
                },
            }
        else:
            self.send_error(404)
            return
        body = json.dumps(payload).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *_args):
        pass


class BrowserHarnessTests(unittest.TestCase):
    def launch(self, args, env, stdout=subprocess.DEVNULL):
        process = subprocess.Popen(args, cwd=ROOT, env=env, stdout=stdout, stderr=subprocess.STDOUT,
                                   start_new_session=True)
        self.addCleanup(stop_process, process)
        return process

    def test_chromium_desktop_phone_layout_sorting_and_cleanup(self):
        cache = Path.home() / ".cache/ms-playwright"
        chromium = os.environ.get("CHROME_BIN") or shutil.which("chromium") or shutil.which("google-chrome")
        if not chromium:
            chromium = next((str(p) for p in sorted(cache.glob("chromium-*/chrome-linux*/chrome"), reverse=True)
                             if os.access(p, os.X_OK)), "/snap/bin/chromium")
        self.assertTrue(shutil.which(chromium), "Chromium required: install it or set CHROME_BIN")
        node = shutil.which("node")
        self.assertIsNotNone(node, "Node.js 22+ required for Chromium verification")
        temp = Path(self.enterContext(tempfile.TemporaryDirectory(
            prefix="prd006-", dir=os.environ.get("TMPDIR", Path.home() / "tmp"))))
        studio = self.enterContext(ThreadingHTTPServer(("127.0.0.1", 0), FakeStudio))
        thread = threading.Thread(target=studio.serve_forever, daemon=True)
        try:
            thread.start()
            self.assertNotIn(studio.server_port, LIVE_PORTS)
            env = dict(os.environ, WLSTYLE_STUDIO_URL=f"http://127.0.0.1:{studio.server_port}", TMPDIR=str(temp))
            log = temp / "streamlit.log"
            with log.open("w") as output:
                streamlit = self.launch([
                    sys.executable, "-u", "-m", "streamlit", "run", str(ROOT / "app.py"),
                    "--server.address", "127.0.0.1", "--server.port", "0", "--server.headless", "true",
                    "--server.enableCORS", "true", "--server.enableXsrfProtection", "true",
                    "--browser.gatherUsageStats", "false",
                ], env, output)
            app_port = wait_port(streamlit, log, r"http://127\.0\.0\.1:(\d+)")
            for scenario, width in (("desktop", 1600), ("phone", 400)):
                profile = temp / f"chrome-{scenario}"
                browser = self.launch([
                    chromium, "--headless=new", "--no-sandbox", "--disable-dev-shm-usage",
                    f"--user-data-dir={profile}", "--remote-debugging-port=0", f"--window-size={width},1200",
                    "about:blank",
                ], env)
                port = wait_port(browser, profile / "DevToolsActivePort", r"^(\d+)\n")
                result = subprocess.run([node, str(ROOT / "browser_driver.mjs"), str(port), str(app_port), scenario],
                                        cwd=ROOT, env=env, capture_output=True, text=True, timeout=60)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertIn(f"{width}px", result.stdout)
                print(result.stdout, end="")
        finally:
            if thread.ident is not None:
                studio.shutdown()
                thread.join(timeout=5)
        self.assertFalse(thread.is_alive(), "fake Studio survived shutdown")


if __name__ == "__main__":
    unittest.main()
