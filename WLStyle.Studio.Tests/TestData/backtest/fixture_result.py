"""Synthesized Lean result tree for deterministic Studio fixtures (no host data)."""
import json
import os


def write_result(config):
    results = config["results-destination-folder"]
    storage = os.path.join(config["object-store-root"], "wl-scorecard")
    os.makedirs(storage, exist_ok=True)
    name = config.get("algorithm-type-name", "FixtureAlgorithm")
    result = {
        "State": {"Name": name, "Status": "Completed", "StartTime": "2013-10-07T13:31:00Z",
                  "EndTime": "2013-10-07T20:00:00Z"},
        "AlgorithmConfiguration": {"StartDate": "2013-10-07", "EndDate": "2013-10-07",
                                   "AccountCurrency": "USD", "parameters": {}},
        "statistics": {"Start Equity": "100000", "End Equity": "99998", "WL_NetProfit": "-2",
                       "WL_TradeCount": "1", "WL_NsfCount": "0"},
        "runtimeStatistics": {},
        "TotalPerformance": {"ClosedTrades": []},
    }
    for filename in ("result.json", "result-summary.json"):
        with open(os.path.join(results, filename), "w", encoding="utf-8") as stream:
            json.dump(result, stream)
    curve = [{"TimeUtc": "2013-10-07T13:31:00Z", "Equity": 100000.0,
              "Drawdown": 0.0, "DrawdownPercent": 0}]
    for key, value in (("equity-drawdown.json", curve), ("closed-trades.json", []),
                       ("nsf-positions.json", [])):
        with open(os.path.join(storage, key), "w", encoding="utf-8") as stream:
            json.dump(value, stream)
