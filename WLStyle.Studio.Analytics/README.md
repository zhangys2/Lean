# WLStyle Streamlit Analytics

Separate, read-only analytics for completed WLStyle Studio runs. Workspace remains the strategy editor and run control surface.

## Behavior

- Select a completed run from `GET /api/runs`.
- Display run metadata and available ScoreCard metrics. Missing values remain `not recorded`.
- Render equity and drawdown from `GET /api/results/{id}/curve`.
- Render a symbol-filterable closed-trade table from `GET /api/results/{id}/trades`.
- Refresh only clears this app's local Streamlit cache.

The client issue **GET requests only**. It does not read strategy/result files directly and has no run, cancel, compile, strategy, settings or result mutation methods. Studio URLs are restricted to literal loopback HTTP(S) roots; credentials, paths, query strings and remote hosts are rejected. Run IDs are allowlisted before being inserted into URLs.

## Limits and availability

- Result document responses are capped at 32 MiB; artifact pages at 4 MiB. The current result endpoint includes artifact arrays, so a large result can be rejected explicitly rather than loaded without bound.
- Curve charts use at most 2,000 points. Large series are sampled from evenly spaced pages across the full time range and labeled `evenly spaced sample`; overlapping pages are deduplicated.
- Up to 10,000 closed trades are loaded sequentially. A cap is labeled `truncated`.
- Missing artifacts, empty datasets, malformed payloads and API failures are shown explicitly. Missing numbers are never converted to zero and monthly/annual series are not fabricated.
- GET responses are cached for 15–60 seconds. Refresh bypasses that cache.

## Install and run

Tested with Python 3.11 and `uv` on this workstation:

```bash
cd WLStyle.Studio.Analytics
uv venv --python 3.11 "$HOME/.venvs/wlstyle-analytics"
uv pip install --python "$HOME/.venvs/wlstyle-analytics/bin/python" -r requirements.txt
env -u PYTHONPATH WLSTYLE_STUDIO_URL=http://127.0.0.1:5080 \
  "$HOME/.venvs/wlstyle-analytics/bin/streamlit" run app.py
```

Open <http://127.0.0.1:8501>. `.streamlit/config.toml` binds to `127.0.0.1:8501`, disables usage-stat collection and keeps CORS/XSRF protection enabled. Run from this directory so Streamlit loads that configuration. `env -u PYTHONPATH` prevents this workstation's Lean Python path from leaking into the analytics environment.

`WLSTYLE_STUDIO_URL` defaults to `http://127.0.0.1:5080`. This iteration intentionally supports only loopback Studio URLs; remote access needs a separate authentication and deployment design.

## Tests

```bash
cd WLStyle.Studio.Analytics
uv pip install --python "$HOME/.venvs/wlstyle-analytics/bin/python" pytest==9.2.0
env -u PYTHONPATH TMPDIR="$HOME/tmp" \
  "$HOME/.venvs/wlstyle-analytics/bin/python" -m pytest -q test_analytics.py
```

The suite covers URL/ID validation, GET-only and bounded HTTP, pagination headers, stalls and changing totals, curve sampling/deduplication, metric formatting, malformed rows, and Streamlit `AppTest` populated/empty/unavailable/error states. Browser verification against the real Studio API is also required before handoff.

No persistent analytics service is installed or enabled by these files.
