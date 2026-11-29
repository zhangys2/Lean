#!/usr/bin/env bash
# P5-B fix-round-1 headless smoke: drives the real form submit and Cancel button in Chromium,
# watches live structured SSE phases, opens the result, and verifies CSRF/origin denials.
# Local-only, not a CI dependency. Writes only under $HOME/tmp/lean-p5.
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHROME=/snap/bin/chromium
DOTNET="$HOME/.dotnet/dotnet"
DLL="$REPO/WLStyle.Studio/bin/Release/net10.0/QuantConnect.WLStyle.Studio.dll"
TESTDATA="$REPO/WLStyle.Studio.Tests/TestData/backtest"
OUT="$HOME/tmp/lean-p5/smoke-b"
BODY='{"strategy":"QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ScoreCardRegressionAlgorithm","dataset":"local-lean","symbols":["SPY"],"resolution":"Minute","startDate":"2013-10-07","endDate":"2013-10-07","startingCapital":100000,"marginFactor":1,"sizer":"Quantity","commissionPerShare":0,"slippagePercent":0,"parameters":{}}'

if [[ ! -x "$CHROME" || ! -f "$DLL" ]]; then
  echo "chromium or Studio build output missing" >&2
  exit 2
fi
rm -rf "$OUT"
mkdir -p "$OUT"

read -r BASE_PORT CANCEL_PORT < <(python3 - <<'PY'
import socket
ports = []
for _ in range(2):
    s = socket.socket()
    s.bind(('127.0.0.1', 0))
    ports.append(s.getsockname()[1])
    s.close()
print(*ports)
PY
)
BASE="http://127.0.0.1:${BASE_PORT}"
CANCEL_BASE="http://127.0.0.1:${CANCEL_PORT}"

stage() {
  local root="$1"
  mkdir -p "$root/content" "$root/results" "$root/lean/fixtures" "$root/strategies" \
    "$root/data/equity/usa/minute/spy" "$root/data/equity/usa/daily"
  cp "$TESTDATA"/* "$root/lean/fixtures/"
  cp "$REPO/Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll" "$root/lean/fixtures/"
  cp "$TESTDATA"/*.parameter-export.json "$root/strategies/"
  cp "$REPO/Data/equity/usa/minute/spy/20131007_trade.zip" "$root/data/equity/usa/minute/spy/" 2>/dev/null || true
  cp "$REPO/Data/equity/usa/minute/spy/20131007_quote.zip" "$root/data/equity/usa/minute/spy/" 2>/dev/null || true
  cp -a "$REPO/WLStyle.Studio/wwwroot" "$root/content/"
}

start_host() {
  local root="$1" port="$2" launcher="$3" log="$4"
  (
    cd "$root/content"
    exec env Studio__Bind=127.0.0.1 Studio__Port="$port" Studio__RemoteAccessEnabled=false \
      Studio__Roots__LeanCheckout="$root/lean" \
      Studio__Roots__StrategyWorkspace="$root/strategies" \
      Studio__Roots__Data="$root/data" \
      Studio__Roots__Results="$root/results" \
      Studio__Backtests__LauncherKind=executable \
      Studio__Backtests__LauncherAssembly="fixtures/$launcher" \
      Studio__Backtests__AlgorithmAssembly="fixtures/QuantConnect.Algorithm.CSharp.dll" \
      Studio__Backtests__WorkingDirectory=fixtures \
      Studio__Backtests__TimeoutSeconds=120 \
      TMPDIR="$HOME/tmp" DOTNET_ROOT="$HOME/.dotnet" "$DOTNET" "$DLL" > "$log" 2>&1
  ) &
  echo $! > "$OUT/host-$port.pid"
  for attempt in $(seq 1 30); do
    if curl -sf "http://127.0.0.1:${port}/api/health" > "$OUT/health-$port.json"; then return 0; fi
    sleep 1
  done
  echo "host on port $port did not start" >&2
  return 1
}

csrf_cookie() {
  curl -s -c "$OUT/cookies-$1.txt" "http://127.0.0.1:$1/" > /dev/null
  local raw
  raw="$(awk '$6 == "studio-csrf" { print $7 }' "$OUT/cookies-$1.txt")"
  python3 -c 'import sys,urllib.parse; print(urllib.parse.unquote(sys.argv[1]))' "$raw"
}

post_json() {
  local port="$1" path="$2" body="$3"
  local token
  token="$(csrf_cookie "$port")"
  curl -s -b "$OUT/cookies-$port.txt" \
    -H "Origin: http://127.0.0.1:$port" -H "X-CSRF-Token: $token" \
    -H 'Content-Type: application/json' -X POST --data "$body" "http://127.0.0.1:$port$path"
}

run_id() { python3 -c 'import json,sys; print(json.load(sys.stdin)["id"])'; }
run_status() {
  curl -s "http://127.0.0.1:$1/api/runs/$2" | python3 -c 'import json,sys; print(json.load(sys.stdin)["status"])'
}

stage "$OUT/complete"
stage "$OUT/cancel"
start_host "$OUT/complete" "$BASE_PORT" complete-launcher.py "$OUT/host-complete.log"
start_host "$OUT/cancel" "$CANCEL_PORT" hang-launcher.py "$OUT/host-cancel.log"
trap 'for f in "$OUT"/host-*.pid; do kill "$(cat "$f")" 2>/dev/null || true; done' EXIT

# --- CSRF / origin denials ---
TOKEN="$(csrf_cookie "$BASE_PORT")"
NO_ORIGIN="$(curl -s -o /dev/null -w '%{http_code}' -b "$OUT/cookies-$BASE_PORT.txt" \
  -H "X-CSRF-Token: $TOKEN" -H 'Content-Type: application/json' -X POST --data "$BODY" \
  "$BASE/api/backtests")"
[[ "$NO_ORIGIN" == 403 ]] || { echo "origin guard failed: $NO_ORIGIN" >&2; exit 3; }
BAD_CSRF="$(curl -s -o /dev/null -w '%{http_code}' -b "$OUT/cookies-$BASE_PORT.txt" \
  -H "Origin: $BASE" -H 'X-CSRF-Token: not-the-cookie' -H 'Content-Type: application/json' \
  -X POST --data "$BODY" "$BASE/api/backtests")"
[[ "$BAD_CSRF" == 403 ]] || { echo "CSRF guard failed: $BAD_CSRF" >&2; exit 3; }

# --- real form submit + live structured SSE in Chromium ---
"$CHROME" --headless --no-sandbox --disable-gpu --disable-dev-shm-usage \
  --virtual-time-budget=12000 --dump-dom \
  "$BASE/backtest/index.html?smoke=start&strategy=QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ScoreCardRegressionAlgorithm" \
  > "$OUT/backtest-page.html" 2> "$OUT/backtest-page.err"
grep -q '<title>Studio — backtests</title>' "$OUT/backtest-page.html"
RUN_ID="$(python3 - "$OUT/backtest-page.html" <<'PY'
import re, sys
text = open(sys.argv[1], encoding='utf-8').read()
match = re.search(r'Run (run-[0-9A-Za-z-]+) — completed', text)
print(match.group(1) if match else '')
PY
)"
test -n "$RUN_ID" || { echo "form submit did not complete" >&2; exit 4; }
grep -q 'Open result in viewer' "$OUT/backtest-page.html"
grep -q 'launcher-started' "$OUT/backtest-page.html"
grep -q 'run-completed' "$OUT/backtest-page.html"
grep -q 'fixed by strategy' "$OUT/backtest-page.html"

curl -sf "$BASE/api/results/$RUN_ID" > "$OUT/result.json"
grep -q 'WL_NetProfit' "$OUT/result.json"
grep -q '"availability":"available"' "$OUT/result.json"

# --- cancel button in Chromium; never completed ---
CANCEL_ID="$(post_json "$CANCEL_PORT" /api/backtests "$BODY" | run_id)"
test -n "$CANCEL_ID"
for attempt in $(seq 1 30); do
  [[ -f "$OUT/cancel/results/$CANCEL_ID/hang.pid" ]] && break
  sleep 1
done
"$CHROME" --headless --no-sandbox --disable-gpu --disable-dev-shm-usage \
  --virtual-time-budget=8000 --dump-dom "$CANCEL_BASE/backtest/index.html?run=$CANCEL_ID&smoke=cancel" \
  > "$OUT/cancel-page.html" 2> "$OUT/cancel-page.err"
grep -q "Run $CANCEL_ID — cancelled" "$OUT/cancel-page.html"
if grep -q 'Open result in viewer' "$OUT/cancel-page.html"; then
  echo "FAIL: cancelled run is offered as a completed result" >&2
  exit 5
fi

echo "smoke passed: UI submit, live phases, result open, cancel-not-completed, CSRF/origin denials"
