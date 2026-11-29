#!/usr/bin/env bash
# Local-only headless Chromium smoke for /history/. Not a CI dependency.
# Usage: WLStyle.Studio/wwwroot/history/smoke-chromium.sh
# Starts its own host on a loopback port, clicks through the page, then stops it.
set -euo pipefail

ROOT="$HOME/tmp/lean-p5/e"
SCRATCH="$HOME/tmp/lean-p5/e-history-smoke"
CHROME=/snap/bin/chromium
PORT=5107
BASE="http://127.0.0.1:$PORT"

while IFS= read -r name; do
  [[ -n "$name" ]] && unset "$name"
done < <(compgen -e | grep -E '^(Studio__|ASPNETCORE_|Kestrel__)' || true)

if curl -fsS "$BASE/api/health" > /dev/null 2>&1; then
  echo "refusing stale server on port $PORT" >&2
  exit 5
fi
if [[ ! -x "$CHROME" ]]; then
  echo "chromium not found at $CHROME" >&2
  exit 2
fi

rm -rf "$SCRATCH"
mkdir -p "$SCRATCH/lean" "$SCRATCH/strategies" "$SCRATCH/data" "$SCRATCH/results"
for id in smoke-a smoke-b; do
  mkdir -p "$SCRATCH/results/$id"
  cp -a "$ROOT/WLStyle.Studio.Tests/Fixtures/p4-scorecard/." "$SCRATCH/results/$id/"
done

cd "$ROOT/WLStyle.Studio"
export TMPDIR="$HOME/tmp"
export DOTNET_ROOT="$HOME/.dotnet"
export Studio__Port="$PORT"
export Studio__Roots__LeanCheckout="$SCRATCH/lean"
export Studio__Roots__StrategyWorkspace="$SCRATCH/strategies"
export Studio__Roots__Data="$SCRATCH/data"
export Studio__Roots__Results="$SCRATCH/results"
"$DOTNET_ROOT/dotnet" bin/Release/net10.0/QuantConnect.WLStyle.Studio.dll > "$SCRATCH/host.log" 2>&1 &
pid=$!
trap 'kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true' EXIT

ready=0
for _ in $(seq 1 60); do
  if ! kill -0 "$pid" 2>/dev/null; then
    echo "host exited before readiness; see $SCRATCH/host.log" >&2
    exit 3
  fi
  if curl -fsS "$BASE/api/health" > /dev/null 2>&1; then
    ready=1
    break
  fi
  sleep 0.2
done
if [[ "$ready" -ne 1 ]]; then
  echo "host never became ready; see $SCRATCH/host.log" >&2
  exit 4
fi

mkdir -p "$SCRATCH/profile"
timeout 60s "$CHROME" --headless --no-sandbox --disable-gpu --disable-dev-shm-usage \
  --user-data-dir="$SCRATCH/profile" --virtual-time-budget=20000 --dump-dom \
  "$BASE/history/smoke.html?base=$BASE" > "$SCRATCH/dom.html" 2> "$SCRATCH/chrome.err" || true

grep -q 'SMOKE_PASS:' "$SCRATCH/dom.html" || {
  echo "browser smoke failed; see $SCRATCH/dom.html" >&2
  exit 6
}

# The server log is the mutation trap: one DELETE, and no token in any URL.
deletes=$(grep -c 'Request starting HTTP/1.1 DELETE' "$SCRATCH/host.log" || true)
if [[ "$deletes" -ne 1 ]]; then
  echo "expected exactly one DELETE request, saw $deletes" >&2
  exit 7
fi
if grep -E 'Request starting.*(token=|[0-9a-f]{64})' "$SCRATCH/host.log"; then
  echo "a confirmation token leaked into a logged URL" >&2
  exit 8
fi

kill "$pid" 2>/dev/null || true
wait "$pid" 2>/dev/null || true
trap - EXIT
echo "history browser smoke passed; log: $SCRATCH/dom.html"
