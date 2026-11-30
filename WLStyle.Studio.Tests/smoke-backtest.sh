#!/usr/bin/env bash
# P5-B browser smoke. Drives the shipped backtest page in headless Chromium through CDP with real
# mouse clicks (BacktestSmokeDriver.mjs): Start, a rejected second Start, completion, opening the
# result in the viewer, then Start + Cancel. The page has no smoke hooks; navigation alone must
# not mutate anything. Also checks CSRF/origin denials with curl. Local-only, not a CI dependency.
# Writes only under $HOME/tmp/lean-p5. Optional overrides: STUDIO_DLL, STUDIO_WWWROOT (old-code proof).
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHROME=/snap/bin/chromium
DOTNET="$HOME/.dotnet/dotnet"
NODE="$(command -v node || true)"
DLL="${STUDIO_DLL:-$REPO/WLStyle.Studio/bin/Release/net10.0/QuantConnect.WLStyle.Studio.dll}"
WWWROOT="${STUDIO_WWWROOT:-$REPO/WLStyle.Studio/wwwroot}"
TESTDATA="$REPO/WLStyle.Studio.Tests/TestData/backtest"
DRIVER="$REPO/WLStyle.Studio.Tests/BacktestSmokeDriver.mjs"
OUT="$HOME/tmp/lean-p5/smoke-b"
BODY='{"strategy":"QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ScoreCardRegressionAlgorithm","dataset":"local-lean","symbols":["SPY"],"resolution":"Minute","startDate":"2013-10-07","endDate":"2013-10-07","startingCapital":100000,"marginFactor":1,"sizer":"Quantity","commissionPerShare":0,"slippagePercent":0,"parameters":{}}'

if [[ ! -x "$CHROME" || ! -f "$DLL" || -z "$NODE" ]]; then
  echo "chromium, node or Studio build output missing" >&2
  exit 2
fi
# Run snapshots (build/) are read-only by design; make them removable first.
[[ -d "$OUT" ]] && chmod -R u+w "$OUT"
rm -rf "$OUT"
mkdir -p "$OUT"
ROOT="$OUT/host"
mkdir -p "$ROOT/content" "$ROOT/results" "$ROOT/lean/fixtures" "$ROOT/strategies" \
  "$ROOT/data/equity/usa/minute/spy" "$ROOT/data/equity/usa/daily" "$OUT/profile"
cp "$TESTDATA"/*.py "$TESTDATA"/*.json "$ROOT/lean/fixtures/"
cp "$REPO/Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll" "$REPO/Launcher/bin/Release/QuantConnect.Algorithm.CSharp.pdb" "$ROOT/lean/fixtures/"
cp "$REPO/Data/equity/usa/minute/spy/20131007_trade.zip" "$REPO/Data/equity/usa/minute/spy/20131007_quote.zip" \
  "$ROOT/data/equity/usa/minute/spy/"
cp -a "$WWWROOT" "$ROOT/content/"

PORT="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()')"
BASE="http://127.0.0.1:${PORT}"
HOST_PID=""
CHROME_PID=""
cleanup() {
  [[ -n "$CHROME_PID" ]] && kill "$CHROME_PID" 2>/dev/null || true
  [[ -n "$HOST_PID" ]] && kill "$HOST_PID" 2>/dev/null || true
  for _ in $(seq 1 100); do
    { [[ -n "$HOST_PID" ]] && kill -0 "$HOST_PID" 2>/dev/null; } || { [[ -n "$CHROME_PID" ]] && kill -0 "$CHROME_PID" 2>/dev/null; } || break
    sleep 0.1
  done
}
trap cleanup EXIT

(
  cd "$ROOT/content"
  exec env Studio__Bind=127.0.0.1 Studio__Port="$PORT" Studio__RemoteAccessEnabled=false \
    Studio__Roots__LeanCheckout="$ROOT/lean" \
    Studio__Roots__StrategyWorkspace="$ROOT/strategies" \
    Studio__Roots__Data="$ROOT/data" \
    Studio__Roots__Results="$ROOT/results" \
    Studio__Backtests__LauncherKind=executable \
    Studio__Backtests__LauncherAssembly=fixtures/smoke-gate-launcher.py \
    Studio__Backtests__AlgorithmAssembly=fixtures/QuantConnect.Algorithm.CSharp.dll \
    Studio__Backtests__WorkingDirectory=fixtures \
    Studio__Backtests__TimeoutSeconds=120 \
    TMPDIR="$HOME/tmp" DOTNET_ROOT="$HOME/.dotnet" "$DOTNET" "$DLL" > "$OUT/host.log" 2>&1
) &
HOST_PID=$!
for _ in $(seq 1 60); do
  curl -sf "$BASE/api/health" > /dev/null && break
  sleep 0.5
done
curl -sf "$BASE/api/health" > /dev/null || { echo "host did not start" >&2; exit 1; }

# --- CSRF / origin denials ---
curl -s -c "$OUT/cookies.txt" "$BASE/" > /dev/null
TOKEN="$(python3 -c 'import sys,urllib.parse; print(urllib.parse.unquote(sys.argv[1]))' \
  "$(awk '$6 == "studio-csrf" { print $7 }' "$OUT/cookies.txt")")"
NO_ORIGIN="$(curl -s -o /dev/null -w '%{http_code}' -b "$OUT/cookies.txt" -H "X-CSRF-Token: $TOKEN" \
  -H 'Content-Type: application/json' -X POST --data "$BODY" "$BASE/api/backtests")"
[[ "$NO_ORIGIN" == 403 ]] || { echo "origin guard failed: $NO_ORIGIN" >&2; exit 3; }
BAD_CSRF="$(curl -s -o /dev/null -w '%{http_code}' -b "$OUT/cookies.txt" -H "Origin: $BASE" \
  -H 'X-CSRF-Token: not-the-cookie' -H 'Content-Type: application/json' -X POST --data "$BODY" "$BASE/api/backtests")"
[[ "$BAD_CSRF" == 403 ]] || { echo "CSRF guard failed: $BAD_CSRF" >&2; exit 3; }
[[ "$(ls "$ROOT/results" | grep -c '^run-' || true)" == 0 ]] || { echo "a denied request created a run" >&2; exit 3; }

# --- real clicks through CDP ---
"$CHROME" --headless=new --no-sandbox --disable-gpu --disable-dev-shm-usage --no-first-run \
  --remote-debugging-port=0 --user-data-dir="$OUT/profile" --window-size=1280,1600 about:blank \
  > "$OUT/chromium.log" 2>&1 &
CHROME_PID=$!
for _ in $(seq 1 100); do
  [[ -s "$OUT/profile/DevToolsActivePort" ]] && break
  sleep 0.1
done
DEVTOOLS_PORT="$(head -1 "$OUT/profile/DevToolsActivePort")"
"$NODE" "$DRIVER" "$DEVTOOLS_PORT" "$BASE" "$ROOT/results"

echo "smoke passed: real-click start, rejected resubmit keeps monitoring, viewer opened, cancel-not-completed, CSRF/origin denials"
