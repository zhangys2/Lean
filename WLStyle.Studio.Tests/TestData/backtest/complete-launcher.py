#!/usr/bin/env python3
"""Deterministic child-process fixture: emits a small synthesized Lean result tree and exits 0."""
import json
import os
import sys


def main():
    args = sys.argv[1:]
    if "--config" not in args:
        print("fixture launcher requires --config", file=sys.stderr)
        return 2
    config_path = args[args.index("--config") + 1]
    with open(config_path, encoding="utf-8") as stream:
        config = json.load(stream)
    results = config["results-destination-folder"]
    storage = os.path.join(config["object-store-root"], "wl-scorecard")
    os.makedirs(storage, exist_ok=True)
    name = config.get("algorithm-type-name", "FixtureAlgorithm")

    result = {
        "State": {"Name": name, "Status": "Completed", "StartTime": "2013-10-07T13:31:00Z",
                  "EndTime": "2013-10-07T20:00:00Z"},
        "AlgorithmConfiguration": {"StartDate": "2013-10-07", "EndDate": "2013-10-07",
                                   "AccountCurrency": "USD", "parameters": {}},
        "statistics": {"Start Equity": "100000", "End Equity": "100000", "WL_NetProfit": "0",
                       "WL_TradeCount": "0", "WL_NsfCount": "0"},
        "runtimeStatistics": {},
        "TotalPerformance": {"ClosedTrades": []},
    }
    with open(os.path.join(results, "result.json"), "w", encoding="utf-8") as stream:
        json.dump(result, stream)
    with open(os.path.join(results, "result-summary.json"), "w", encoding="utf-8") as stream:
        json.dump(result, stream)

    curve = [{"TimeUtc": "2013-10-07T13:31:00Z", "Equity": 100000.0,
              "Drawdown": 0.0, "DrawdownPercent": 0}]
    for key, value in (("equity-drawdown.json", curve), ("closed-trades.json", []),
                       ("nsf-positions.json", [])):
        with open(os.path.join(storage, key), "w", encoding="utf-8") as stream:
            json.dump(value, stream)

    print("fixture launcher: config isolated at " + os.path.basename(os.path.dirname(config_path)), flush=True)
    print("fixture launcher: result artifacts written", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
