from __future__ import annotations
import json, os, shutil, signal, socket, subprocess, tempfile, threading, time, unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.request import urlopen

ROOT = Path(__file__).resolve().parent
PYTHON = Path.home() / ".venvs/wlstyle-analytics/bin/python"

def free_port():
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return listener.getsockname()[1]

def wait_http(url, process):
    deadline = time.monotonic() + 40
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"temporary process exited: {process.returncode}")
        try:
            with urlopen(url, timeout=1):
                return
        except OSError:
            time.sleep(0.1)
    raise RuntimeError(f"temporary process did not start at {url}")

def row(start, end, value, reason=None):
    return {"periodStart": start, "periodEnd": end, "return": value, "reason": reason,
            "previousCloseTimeUtc": None, "previousCloseEquity": None, "closeTimeUtc": None,
            "closeEquity": None, "isPartial": False, "warnings": []}

class FakeStudio(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == "/api/runs":
            payload = [{"resultId": "browser-run", "status": "Completed", "strategy": "BrowserFixture"}]
        elif self.path == "/api/results/browser-run":
            payload = {"run": {"id": "browser-run", "status": "Completed"},
                "strategy": {"name": "BrowserFixture", "parameters": {}},
                "configuration": {"accountCurrency": "USD", "symbols": {"value": []}},
                "scoreCard": {"availability": "unavailable", "reason": "fixture only"},
                "monthlyReturns": {"availability": "partial", "unit": "fraction", "reason": "boundary gap",
                    "timeZoneId": "America/New_York", "enablementTimeZoneId": "America/New_York",
                    "tzdbVersion": "2025b", "provenance": "ScoreCard",
                    "coverage": {"configuredStartLocal": "2024-01-01", "configuredEndLocal": "2024-03-31"},
                    "periods": [row("2024-01-01", "2024-01-31", 0.12), row("2024-02-01", "2024-02-29", None, "missing-current-close"), row("2024-03-01", "2024-03-31", 0.03)]},
                "annualReturns": {"availability": "available", "unit": "fraction", "periods": [row("2024-01-01", "2024-12-31", 0.25)]}}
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
    def test_chromium_desktop_phone_layout_sorting_and_cleanup(self):
        cached = Path.home() / ".cache/ms-playwright/chromium-1255/chrome-linux64/chrome"
        chromium = os.environ.get("CHROME_BIN") or shutil.which("chromium") or (str(cached) if cached.is_file() else "/snap/bin/chromium")
        node = shutil.which("node")
        if not Path(chromium).is_file() or not node:
            self.skipTest("Chromium or Node.js not installed")
        with tempfile.TemporaryDirectory(prefix="prd006-", dir=os.environ.get("TMPDIR", str(Path.home() / "tmp"))) as temp:
            studio = ThreadingHTTPServer(("127.0.0.1", 0), FakeStudio)
            thread = threading.Thread(target=studio.serve_forever, daemon=True)
            thread.start()
            app_port = free_port()
            self.assertNotEqual(app_port, 8501)
            env = dict(os.environ, WLSTYLE_STUDIO_URL=f"http://127.0.0.1:{studio.server_port}", TMPDIR=temp)
            streamlit = subprocess.Popen([str(PYTHON), "-m", "streamlit", "run", str(ROOT / "app.py"),
                "--server.address", "127.0.0.1", "--server.port", str(app_port), "--server.headless", "true",
                "--server.enableCORS", "true", "--server.enableXsrfProtection", "true", "--browser.gatherUsageStats", "false"],
                cwd=ROOT, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
            browsers = []
            try:
                wait_http(f"http://127.0.0.1:{app_port}", streamlit)
                for scenario, width in (("desktop", 1600), ("phone", 400)):
                    port = free_port()
                    self.assertNotEqual(port, 8501)
                    browser = subprocess.Popen([chromium, "--headless=new", "--no-sandbox", "--disable-dev-shm-usage",
                        f"--user-data-dir={temp}/chrome-{scenario}", f"--remote-debugging-port={port}",
                        f"--window-size={width},1200", f"http://127.0.0.1:{app_port}"], stdout=subprocess.DEVNULL,
                        stderr=subprocess.DEVNULL, start_new_session=True)
                    browsers.append(browser)
                    wait_http(f"http://127.0.0.1:{port}/json/version", browser)
                    result = subprocess.run([node, str(ROOT / "browser_driver.mjs"), str(port), str(app_port), scenario],
                        cwd=ROOT, env=env, capture_output=True, text=True, timeout=60)
                    self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
                    self.assertIn(f"{width}px", result.stdout)
            finally:
                for process in (*browsers, streamlit):
                    if process.poll() is None:
                        try:
                            os.killpg(process.pid, signal.SIGTERM)
                            process.wait(timeout=8)
                        except (ProcessLookupError, subprocess.TimeoutExpired):
                            if process.poll() is None:
                                os.killpg(process.pid, signal.SIGKILL)
                                process.wait(timeout=5)
                studio.shutdown()
                studio.server_close()
                thread.join(timeout=5)
                self.assertTrue(all(process.poll() is not None for process in browsers), "Chromium survived cleanup")
                self.assertIsNotNone(streamlit.poll(), "Streamlit survived cleanup")

if __name__ == "__main__":
    unittest.main()
