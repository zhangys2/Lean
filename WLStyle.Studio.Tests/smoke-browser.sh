#!/usr/bin/env bash
# P5-A2 local headless-browser smoke against a running Studio host with the A1 UI branch.
# Usage: WLStyle.Studio.Tests/smoke-browser.sh http://127.0.0.1:5091
# Not a CI dependency; writes only under $HOME/tmp/lean-p5.
set -euo pipefail

BASE="${1:-http://127.0.0.1:5091}"
CHROME=/snap/bin/chromium
OUT="${HOME}/tmp/lean-p5/smoke-a2"
mkdir -p "$OUT"

if [[ ! -x "$CHROME" ]]; then
  echo "chromium not found at $CHROME" >&2
  exit 2
fi

for tab in metrics equity trades nsf returns optimizer chart; do
  "$CHROME" --headless --no-sandbox --disable-gpu --disable-dev-shm-usage \
    --virtual-time-budget=5000 --dump-dom "${BASE}/?result=populated-run#${tab}" \
    > "$OUT/${tab}.html" 2> "$OUT/${tab}.err"
done

grep -q 'WL_NetProfit' "$OUT/metrics.html"
grep -q '<canvas' "$OUT/equity.html"
grep -q 'Not sufficient funds positions' "$OUT/nsf.html"
grep -q 'Per-symbol price bars' "$OUT/chart.html"

echo "smoke passed: metrics, equity canvas, NSF section and missing price-chart artifact"
