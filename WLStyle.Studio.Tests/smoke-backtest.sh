#!/usr/bin/env bash
# P5-B headless browser smoke: configure -> start a small local fixture backtest -> watch
# status -> open the result; then cancel a hanging run and assert it is never "completed".
# Local-only, not a CI dependency. Writes only under $HOME/tmp/lean-p5.
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHROME=/snap/bin/chromium
DOTNET="$HOME/.dotnet/dotnet"
DLL="$REPO/WLStyle.Studio/bin/Release/net10.0/QuantConnect.WLStyle.Studio.dll"
TESTDATA="$REPO/WLStyle.Studio.Tests/TestData/backtest"
OUT="$HOME/tmp/lean-p5/smoke-b"
# Pick two free ephemeral-local ports so a stale smoke host can never answer for this run.
read -r BASE_PORT CANCEL_PORT < <(python3 - <<'PY'
import socket
chosen = []
for _ in range(2):
    probe = socket.socket()
    probe.bind(('127.0.0.1', 0))
    chosen.append(probe.getsockname()[1])
    probe.close()
print(*chosen)
PY
)
BASE="http://127.0.0.1:${BASE_PORT}"
CANCEL_BASE="http://127.0.0.1:${CANCEL_PORT}"

if [[ ! -x "$CHROME" || ! -f "$DLL" ]]; then
  echo "chromium or Studio build output missing" >&2
  exit 2
fi

rm -rf "$OUT"
mkdir -p "$OUT"

stage() {
  local root="$1"
  mkdir -p "$root/content" "$root/results" "$root/lean/fixtures" "$root/strategies" "$root/data/equity/usa/minute/spy"
  cp "$TESTDATA/base-config.json" "$TESTDATA/complete-launcher.py" "$TESTDATA/hang-launcher.py" "$root/lean/fixtures/"
  cp "$REPO/Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll" "$root/lean/fixtures/"
  cp "$TESTDATA"/*.parameter-export.json "$root/strategies/"
  cp "$REPO/WLStyle.Studio/wwwroot/index.html" "$root/content/" 2>/dev/null || true
  mkdir -p "$root/content/WLStyle.Studio"
  cp -a "$REPO/WLStyle.Studio/wwwroot" "$root/content/WLStyle.Studio/"
}

start_host() {
  local root="$1" port="$2" launcher="$3" log="$4"
  (
    cd "$root/content/WLStyle.Studio"
    exec env Studio__Bind=127.0.0.1 Studio__Port="$port" Studio__RemoteAccessEnabled=false \
      Studio__Roots__LeanCheckout="$root/lean" \
      Studio__Roots__StrategyWorkspace="$root/strategies" \
      Studio__Roots__Data="$root/data" \
      Studio__Roots__Results="$root/results" \
      Studio__Backtests__LauncherKind=executable \
      Studio__Backtests__LauncherAssembly="fixtures/$launcher" \
      Studio__Backtests__LauncherConfig=fixtures/base-config.json \
      Studio__Backtests__AlgorithmAssembly=fixtures/QuantConnect.Algorithm.CSharp.dll \
      Studio__Backtests__WorkingDirectory=fixtures \
      Studio__Backtests__TimeoutSeconds=30 \
      TMPDIR="$HOME/tmp" "$DOTNET" "$DLL" > "$log" 2>&1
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
    -H "Origin: http://127.0.0.1:$port" \
    -H "X-CSRF-Token: $token" \
    -H 'Content-Type: application/json' \
    -X POST --data "$body" "http://127.0.0.1:$port$path"
}

run_id() { python3 -c 'import json,sys; print(json.load(sys.stdin)["id"])'; }
run_status() {
  local port="$1" id="$2"
  curl -s "http://127.0.0.1:$port/api/runs/$id" | python3 -c 'import json,sys; print(json.load(sys.stdin)["status"])'
}

BODY='{"strategy":"QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ScoreCardRegressionAlgorithm","dataset":"local-lean","symbols":["SPY"],"resolution":"Minute","startDate":"2013-10-07","endDate":"2013-10-07","startingCapital":100000,"marginFactor":1,"sizer":"Quantity","commissionPerShare":0,"slippagePercent":0,"parameters":{}}'

stage "$OUT/complete"
stage "$OUT/cancel"
start_host "$OUT/complete" "$BASE_PORT" complete-launcher.py "$OUT/host-complete.log"
start_host "$OUT/cancel" "$CANCEL_PORT" hang-launcher.py "$OUT/host-cancel.log"
trap 'for f in "$OUT"/host-*.pid; do kill "$(cat "$f")" 2>/dev/null || true; done' EXIT

# --- start / watch / open ---
CREATED="$(post_json "$BASE_PORT" /api/backtests "$BODY")"
RUN_ID="$(printf '%s' "$CREATED" | run_id)"
test -n "$RUN_ID"
for attempt in $(seq 1 40); do
  STATUS="$(run_status "$BASE_PORT" "$RUN_ID")"
  [[ "$STATUS" == completed || "$STATUS" == failed || "$STATUS" == cancelled ]] && break
  sleep 1
done
[[ "$STATUS" == completed ]] || { echo "fixture backtest did not complete: $STATUS" >&2; exit 3; }

"$CHROME" --headless --no-sandbox --disable-gpu --disable-dev-shm-usage \
  --virtual-time-budget=5000 --dump-dom "$BASE/backtest/index.html?run=$RUN_ID" \
  > "$OUT/backtest-page.html" 2> "$OUT/backtest-page.err"
grep -q '<title>Studio — backtests</title>' "$OUT/backtest-page.html"
grep -q "Run $RUN_ID — completed" "$OUT/backtest-page.html"
grep -q 'Open result in viewer' "$OUT/backtest-page.html"
grep -q 'Strategy parameters' "$OUT/backtest-page.html"

"$CHROME" --headless --no-sandbox --disable-gpu --disable-dev-shm-usage \
  --virtual-time-budget=5000 --dump-dom "$BASE/api/results/$RUN_ID" \
  > "$OUT/result-page.html" 2> "$OUT/result-page.err"
grep -q 'WL_NetProfit' "$OUT/result-page.html"
grep -q '"availability":"available"' "$OUT/result-page.html"

# --- cancel / never completed ---
CANCEL_CREATED="$(post_json "$CANCEL_PORT" /api/backtests "$BODY")"
CANCEL_ID="$(printf '%s' "$CANCEL_CREATED" | run_id)"
for attempt in $(seq 1 30); do
  [[ "$(run_status "$CANCEL_PORT" "$CANCEL_ID")" == running ]] && break
  sleep 1
done
post_json "$CANCEL_PORT" "/api/runs/$CANCEL_ID/cancel" '{}' > "$OUT/cancel-response.json"
for attempt in $(seq 1 30); do
  C_STATUS="$(run_status "$CANCEL_PORT" "$CANCEL_ID")"
  [[ "$C_STATUS" == cancelled || "$C_STATUS" == completed || "$C_STATUS" == failed ]] && break
  sleep 1
done
[[ "$C_STATUS" == cancelled ]] || { echo "cancelled run ended as $C_STATUS" >&2; exit 4; }

"$CHROME" --headless --no-sandbox --disable-gpu --disable-dev-shm-usage \
  --virtual-time-budget=5000 --dump-dom "$CANCEL_BASE/backtest/index.html?run=$CANCEL_ID" \
  > "$OUT/cancel-page.html" 2> "$OUT/cancel-page.err"
grep -q "Run $CANCEL_ID — cancelled" "$OUT/cancel-page.html"
if grep -q 'Open result in viewer' "$OUT/cancel-page.html"; then
  echo "FAIL: cancelled run is offered as a completed result" >&2
  exit 5
fi

echo "smoke passed: start/watch/open result and cancel-not-completed verified headlessly"
