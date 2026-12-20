# WLStyle Streamlit Analytics

Separate, read-only analytics for completed WLStyle Studio runs. Workspace remains the strategy editor and run control surface.

## Behavior

- Select a completed run from `GET /api/runs`. Imported result folders without a run manifest are not listed.
- Fetch `GET /api/results/{id}` for the selected run and display its metadata, recorded parameters and available ScoreCard metrics. Missing values remain `not recorded`.
- Render equity and drawdown from the result document's embedded `equityAndDrawdownCurve` array.
- Render a symbol-filterable closed-trade table from its embedded `closedTrades` array.
- Refresh only clears this app's local Streamlit cache.

Using the embedded arrays avoids redundant artifact requests and allows a true evenly spaced sample of the full curve. The client issues **GET requests only**. It does not read strategy/result files directly and has no run, cancel, compile, strategy, settings or result mutation methods.

Studio URLs are restricted to literal loopback IP roots; hostnames including `localhost`, credentials, paths, query strings and remote hosts are rejected. Run IDs are allowlisted before being inserted into URLs. The default HTTP opener ignores proxy environment variables and refuses redirects, so requests cannot be diverted away from the validated loopback destination.

## Limits and availability

- Run-list and result-document responses are each capped at 64 MiB. The result cap covers the document **plus embedded curve and trade arrays**; Studio applies separate per-file import budgets, so this is not the same ceiling. A larger result is rejected whole with a message directing the operator to Workspace's paged artifacts. An oversized run list also directs the operator to Workspace.
- Curve charts use at most 2,000 points, selected at evenly spaced indices across the full series with first and last points preserved. Required fields are checked across the full embedded arrays before sampling. The caption says `evenly spaced sample`.
- The first 10,000 closed trades are loaded from the embedded array. A cap is labeled `first rows only`, so later rows are not silently treated as searched or filtered.
- Chart and grid numerics are converted to finite binary floats for display; this is an analytics view, not a decimal-exact accounting export.
- Missing artifacts, empty datasets, malformed payloads and API failures are shown explicitly. Missing numbers are never converted to zero and monthly/annual series are not fabricated.
- GET responses are cached for 15–60 seconds. Refresh clears that cache.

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

`WLSTYLE_STUDIO_URL` defaults to `http://127.0.0.1:5080`. This iteration intentionally supports only loopback Studio IPs; remote access needs a separate authentication and deployment design.

## Tests

```bash
cd WLStyle.Studio.Analytics
uv pip install --python "$HOME/.venvs/wlstyle-analytics/bin/python" pytest==9.2.0
env -u PYTHONPATH TMPDIR="$HOME/tmp" \
  "$HOME/.venvs/wlstyle-analytics/bin/python" -m pytest -q test_analytics.py
```

The suite covers IP/ID validation, proxy and redirect refusal, GET-only and bounded HTTP, decimal parsing, embedded-artifact availability and caps, true curve sampling, metric formatting, malformed rows, result identity, metadata, symbol filtering, real cache invalidation on Refresh, non-default/non-first selection, loader construction, `main()` environment wiring, and Streamlit populated/empty/unavailable/error states. Browser verification against the real Studio API is also required before handoff.

No persistent analytics service is installed or enabled by these files.
