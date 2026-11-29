#!/usr/bin/env bash
# Local-only headless browser smoke. Not a CI dependency.
# Usage: WLStyle.Studio/smoke-chromium.sh http://127.0.0.1:5080
# Requires /snap/bin/chromium and an already-running Studio host.
set -euo pipefail

BASE="${1:-http://127.0.0.1:5080}"
CHROME=/snap/bin/chromium
OUT="${HOME}/tmp/lean-p5/smoke"
mkdir -p "$OUT"

if [[ ! -x "$CHROME" ]]; then
  echo "chromium not found at $CHROME" >&2
  exit 2
fi

"$CHROME" --headless --no-sandbox --disable-gpu --disable-dev-shm-usage \
  --dump-dom "${BASE}/" > "$OUT/page.html" 2> "$OUT/page.err"
"$CHROME" --headless --no-sandbox --disable-gpu --disable-dev-shm-usage \
  --dump-dom "${BASE}/api/health" > "$OUT/health.html" 2> "$OUT/health.err"

grep -q 'Local research host placeholder' "$OUT/page.html"
grep -q '"status":"ok"' "$OUT/health.html"

echo "smoke passed: placeholder page and /api/health rendered headlessly"
