# WLStyle Streamlit Analytics

Separate, read-only analytics for completed WLStyle Studio runs. Workspace remains the strategy editor and run control surface.

## Behavior

- Select a completed run from `GET /api/runs`. Imported result folders without a run manifest are not listed.
- Fetch `GET /api/results/{id}` for the selected run and display its metadata, recorded parameters and available ScoreCard metrics. Missing values remain `not recorded`.
- Render equity and drawdown from the result document's embedded `equityAndDrawdownCurve` array.
- Render a symbol-filterable closed-trade table from its embedded `closedTrades` array.
- Render monthly and annual returns from normalized `periods`, preserving nullable rows and supplied reasons. Legacy numeric `values` remain supported when full period rows are absent; unavailable sections remain explicit.
- Show series and enablement timezones, tzdb version, provenance, configured and observed bounds, coverage warnings, and the supplied section reason.
- Returns start in calendar order. Fractions convert to percentages only for display; legacy percentages are not rescaled. Unavailable series retain any `N/A` rows and their reasons.
- Click a column header or focus it and press Enter or Space to sort. Missing values stay last in both directions. Wide tables scroll within the returns section.
- Refresh clears only the analytics run/result caches, then reruns and fetches the selected document. Studio remains read-only.

Using the embedded arrays avoids redundant artifact requests and allows a true evenly spaced sample of the full curve. The client issues **GET requests only**. It does not read strategy/result files directly and has no run, cancel, compile, strategy, settings or result mutation methods.

Studio URLs are restricted to literal loopback IP roots; hostnames including `localhost`, credentials, paths, query strings and remote hosts are rejected. Run IDs are allowlisted before being inserted into URLs. The default HTTP opener ignores proxy environment variables and refuses redirects, so requests cannot be diverted away from the validated loopback destination.

## Limits and availability

- Run-list and result-document responses are each capped at 64 MiB. The result cap covers the document **plus embedded curve, trade, and period rows**; Studio applies separate per-file import budgets, so this is not the same ceiling. A larger result is rejected whole with a message directing the operator to Workspace's paged artifacts. An oversized run list also directs the operator to Workspace.
- Curve charts use at most 2,000 points, selected at evenly spaced indices across the full series with first and last points preserved. Required fields are checked across the full embedded arrays before sampling. The caption says `evenly spaced sample`.
- The first 10,000 closed trades are loaded from the embedded array. A cap is labeled `first rows only`, so later rows are not silently treated as searched or filtered.
- Chart and closed-trade numerics use finite binary floats for display. Return tables sort by the original decimal values, not the rounded percentages.
- Missing artifacts, empty datasets, malformed payloads and API failures are shown explicitly. Missing numbers are never converted to zero and monthly/annual series are not fabricated.
- GET responses are cached for 15–60 seconds. Refresh clears only the analytics run/result caches.

## Install and run

Tested with Python 3.11 and `uv` on this workstation:

```bash
cd WLStyle.Studio.Analytics
uv venv --python 3.11 "$HOME/.venvs/wlstyle-analytics"
uv pip install --python "$HOME/.venvs/wlstyle-analytics/bin/python" -r requirements.txt
env -u PYTHONPATH WLSTYLE_STUDIO_URL=http://127.0.0.1:5080 \
  "$HOME/.venvs/wlstyle-analytics/bin/streamlit" run app.py \
  --server.address 127.0.0.1 --server.port 8501 --server.headless true \
  --server.enableCORS true --server.enableXsrfProtection true \
  --browser.gatherUsageStats false
```

Open <http://127.0.0.1:8501>. The explicit flags keep the bind and protections independent of the working directory. `.streamlit/config.toml` provides the same defaults when running from this directory. `env -u PYTHONPATH` prevents this workstation's Lean Python path from leaking into the analytics environment.

`WLSTYLE_STUDIO_URL` defaults to `http://127.0.0.1:5080`. The Studio API remains loopback-only; remote users reach the analytics app through the authenticated Tailscale Serve configuration below.

## Persistent deployment and Tailscale access

The workstation runs this app as `wlstyle-analytics.service`, enabled on boot and bound only to `127.0.0.1:8501`. Stop it with `systemctl --user disable --now wlstyle-analytics.service`.

For access from another tailnet device, configure Tailscale Serve rather than binding Streamlit to a non-loopback address:

```bash
sudo tailscale serve --bg --https 443 http://127.0.0.1:8501
```

Open `https://<host>.<tailnet>.ts.net` from a device and identity permitted by the tailnet ACL. Serve listens on the Tailscale interface at port 443 and proxies to the loopback Streamlit port. Keep Funnel disabled unless public Internet access is explicitly intended. Tailscale ACLs authenticate the user/device; Serve removes client-supplied identity headers and adds the authenticated `Tailscale-User-*` identity headers to the backend request. There is no separate Streamlit password prompt: every identity permitted by the tailnet ACL can access the dashboard. Direct access to port 8501 remains loopback-only.

Certificate issuance and renewal are managed by `tailscaled`. To remove this proxy, run `sudo tailscale serve reset`; preserve any Serve entries added later before using that rollback.

## Tests

```bash
cd WLStyle.Studio.Analytics
uv pip install --python "$HOME/.venvs/wlstyle-analytics/bin/python" pytest==9.2.0
env -u PYTHONPATH TMPDIR="$HOME/tmp" PYTHONDONTWRITEBYTECODE=1 \
  "$HOME/.venvs/wlstyle-analytics/bin/python" -m pytest -q test_analytics.py test_browser.py
```

The suite covers IP/ID validation, proxy and redirect refusal, GET-only and bounded HTTP, decimal parsing, embedded-artifact availability and caps, curve sampling, metric formatting, malformed period rows, N/A reasons and order, selected-run identity, metadata and fractional display, cache invalidation on Refresh, and non-first selection.

`test_browser.py` requires Node.js 22+ and Chromium (`CHROME_BIN`, system Chromium, or a Playwright installation). It runs fake Studio, temporary Streamlit and Chromium on ephemeral loopback ports, checks visible rows, horizontal containment, mouse and keyboard sorting and `aria-sort` at 1600px and 400px, then shuts them down. It never uses ports 8501 or 5080 or restarts a service.
