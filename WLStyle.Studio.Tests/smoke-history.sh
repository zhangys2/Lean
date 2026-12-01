#!/usr/bin/env bash
# P5-E browser smoke. Drives the shipped /history/ page in headless Chromium through CDP with
# real mouse clicks (HistorySmokeDriver.mjs). The page has no smoke hooks; navigation, filter and
# compare must not mutate anything. Local-only, not a CI dependency. Writes only under $HOME/tmp.
# Optional overrides: STUDIO_DLL, STUDIO_WWWROOT (old-code proof).
# Modes: default | self-test  (self-test proves the harness exits non-zero on a late failure).
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
MODE="${1:-default}"
CHROME=/snap/bin/chromium
DOTNET="$HOME/.dotnet/dotnet"
NODE="$(command -v node || true)"
DLL="${STUDIO_DLL:-$REPO/WLStyle.Studio/bin/Release/net10.0/QuantConnect.WLStyle.Studio.dll}"
WWWROOT="${STUDIO_WWWROOT:-$REPO/WLStyle.Studio/wwwroot}"
DRIVER="$REPO/WLStyle.Studio.Tests/HistorySmokeDriver.mjs"
FIXTURE="$REPO/WLStyle.Studio.Tests/Fixtures/p4-scorecard"
OUT="$HOME/tmp/lean-p5/smoke-e-$(date +%Y%m%dT%H%M%S)-$$"

if [[ ! -x "$CHROME" || ! -f "$DLL" || -z "$NODE" || ! -f "$DRIVER" ]]; then
  echo "chromium, node, Studio build output or HistorySmokeDriver.mjs missing" >&2
  exit 2
fi
if [[ ! -d "$FIXTURE" ]]; then
  echo "missing fixture $FIXTURE" >&2
  exit 2
fi

rm -rf "$OUT"
mkdir -p "$OUT/profile" "$OUT/host/content" "$OUT/host/results" "$OUT/host/lean" \
  "$OUT/host/strategies" "$OUT/host/data"
cp -a "$WWWROOT" "$OUT/host/content/"
for id in smoke-a smoke-b; do
  mkdir -p "$OUT/host/results/$id"
  cp -a "$FIXTURE/." "$OUT/host/results/$id/"
done

PORT="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()')"
BASE="http://127.0.0.1:${PORT}"
HOST_PID=""
CHROME_PID=""
cleanup() {
  [[ -n "$CHROME_PID" ]] && kill "$CHROME_PID" 2>/dev/null || true
  [[ -n "$HOST_PID" ]] && kill "$HOST_PID" 2>/dev/null || true
  for _ in $(seq 1 100); do
    { [[ -n "$HOST_PID" ]] && kill -0 "$HOST_PID" 2>/dev/null; } || \
      { [[ -n "$CHROME_PID" ]] && kill -0 "$CHROME_PID" 2>/dev/null; } || break
    sleep 0.1
  done
}
trap cleanup EXIT

(
  cd "$OUT/host/content"
  exec env Studio__Bind=127.0.0.1 Studio__Port="$PORT" Studio__RemoteAccessEnabled=false \
    Studio__Roots__LeanCheckout="$OUT/host/lean" \
    Studio__Roots__StrategyWorkspace="$OUT/host/strategies" \
    Studio__Roots__Data="$OUT/host/data" \
    Studio__Roots__Results="$OUT/host/results" \
    TMPDIR="$HOME/tmp" DOTNET_ROOT="$HOME/.dotnet" "$DOTNET" "$DLL" > "$OUT/host.log" 2>&1
) &
HOST_PID=$!
for _ in $(seq 1 60); do
  curl -sf "$BASE/api/health" > /dev/null && break
  sleep 0.5
done
curl -sf "$BASE/api/health" > /dev/null || { echo "host did not start; see $OUT/host.log" >&2; exit 1; }

"$CHROME" --headless=new --no-sandbox --disable-gpu --disable-dev-shm-usage --no-first-run \
  --remote-debugging-port=0 --user-data-dir="$OUT/profile" --window-size=1280,1600 about:blank \
  > "$OUT/chromium.log" 2>&1 &
CHROME_PID=$!
for _ in $(seq 1 100); do
  [[ -s "$OUT/profile/DevToolsActivePort" ]] && break
  sleep 0.1
done
[[ -s "$OUT/profile/DevToolsActivePort" ]] || { echo "chromium DevTools port missing" >&2; exit 1; }
DEVTOOLS_PORT="$(head -1 "$OUT/profile/DevToolsActivePort")"

if [[ "$MODE" == "self-test" ]]; then
  set +e
  "$NODE" "$DRIVER" "$DEVTOOLS_PORT" "$BASE" "$OUT/host/results" fail-late \
    > "$OUT/driver.log" 2>&1
  status=$?
  set -e
  if [[ "$status" -eq 0 ]]; then
    echo "harness self-test FAILED: fail-late mode exited 0" >&2
    exit 9
  fi
  grep -q 'injected late assertion failure' "$OUT/driver.log" \
    || { echo "harness self-test FAILED: late failure marker missing" >&2; exit 9; }
  echo "history smoke harness self-test passed (non-zero on late assertion); log: $OUT/driver.log"
  exit 0
fi

"$NODE" "$DRIVER" "$DEVTOOLS_PORT" "$BASE" "$OUT/host/results" > "$OUT/driver.log" 2>&1

# Host log mutation trap: exactly one DELETE, one authorized delete-token POST after the cancel
# probes, and no token in any request URL.
deletes="$(grep -cE 'Request starting .* DELETE ' "$OUT/host.log" || true)"
[[ "$deletes" == 1 ]] || { echo "expected exactly one DELETE, saw $deletes; see $OUT/host.log" >&2; exit 7; }
if grep -E 'Request starting.*(token=|[?&][0-9a-f]{64})' "$OUT/host.log"; then
  echo "a confirmation token leaked into a logged URL" >&2
  exit 8
fi
grep -q 'smoke driver passed' "$OUT/driver.log"

cleanup
trap - EXIT
echo "history browser smoke passed; log: $OUT/driver.log"
