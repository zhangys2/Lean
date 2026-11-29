#!/usr/bin/env bash
# P5-A2 / A2-RULES rule 12 browser smoke.
# Builds a scratch host OUTSIDE the repo: wwwroot comes from UI commit 1c427e936,
# the API comes from this A2 branch, and the result is n100's redacted p4-scorecard fixture.
# Usage: WLStyle.Studio.Tests/smoke-browser.sh
# Not a CI dependency; writes only under $HOME/tmp/lean-p5.
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
UI_COMMIT=1c427e936
CHROME=/snap/bin/chromium
DOTNET="$HOME/.dotnet/dotnet"
DLL="$REPO/WLStyle.Studio/bin/Release/net10.0/QuantConnect.WLStyle.Studio.dll"
FIXTURE="$REPO/WLStyle.Studio.Tests/Fixtures/p4-scorecard"
OUT="${HOME}/tmp/lean-p5/smoke-a2-round2"
ROOT="$OUT/host"
PORT=5092
BASE="http://127.0.0.1:${PORT}"

if [[ ! -x "$CHROME" ]]; then
  echo "chromium not found at $CHROME" >&2
  exit 2
fi

rm -rf "$OUT"
mkdir -p "$ROOT/content" "$ROOT/results" "$ROOT/lean" "$ROOT/strategies" "$ROOT/data"
git -C "$REPO" archive "$UI_COMMIT" WLStyle.Studio/wwwroot | tar -x -C "$ROOT/content"
cp -a "$FIXTURE" "$ROOT/results/p4-scorecard"

cd "$ROOT/content/WLStyle.Studio"
env Studio__Bind=127.0.0.1 Studio__Port="$PORT" Studio__RemoteAccessEnabled=false \
  Studio__Roots__LeanCheckout="$ROOT/lean" \
  Studio__Roots__StrategyWorkspace="$ROOT/strategies" \
  Studio__Roots__Data="$ROOT/data" \
  Studio__Roots__Results="$ROOT/results" \
  TMPDIR="${HOME}/tmp" "$DOTNET" "$DLL" > "$OUT/host.log" 2>&1 &
PID=$!
trap 'kill $PID 2>/dev/null || true' EXIT

for attempt in $(seq 1 20); do
  if curl -sf "$BASE/api/health" > "$OUT/health.json"; then break; fi
  sleep 1
done

test -s "$OUT/health.json"
grep -q '"status":"ok"' "$OUT/health.json"

"$CHROME" --headless --no-sandbox --disable-gpu --disable-dev-shm-usage \
  --virtual-time-budget=6000 --dump-dom "${BASE}/?result=p4-scorecard#metrics" \
  > "$OUT/page.html" 2> "$OUT/page.err"

grep -q '<title>Studio — results</title>' "$OUT/page.html"
grep -q 'p4-scorecard · local' "$OUT/page.html"
grep -q 'WL_NetProfit' "$OUT/page.html"
if grep -q 'Could not render metrics' "$OUT/page.html"; then
  echo "FAIL: metrics render error" >&2
  grep -o 'id="error"[^<]*' "$OUT/page.html" >&2 || true
  exit 3
fi

echo "smoke passed: health OK, page loaded, result list rendered, Metrics tab shows WL_NetProfit"
