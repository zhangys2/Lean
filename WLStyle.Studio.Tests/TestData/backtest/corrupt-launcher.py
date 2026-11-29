#!/usr/bin/env python3
"""Writes a truncated result and exits zero, to prove that completed requires successful import."""
import json
import os
import sys


def main():
    args = sys.argv[1:]
    if "--config" not in args:
        return 2
    config_path = args[args.index("--config") + 1]
    with open(config_path, encoding="utf-8") as stream:
        config = json.load(stream)
    results = config["results-destination-folder"]
    os.makedirs(results, exist_ok=True)
    with open(os.path.join(results, "result.json"), "w", encoding="utf-8") as stream:
        stream.write('{"State": {"Status": "Completed"}, "Charts": {"Series":')
    with open(os.path.join(results, "result-summary.json"), "w", encoding="utf-8") as stream:
        stream.write('{"State": {"Status": "Completed"},')
    return 0


if __name__ == "__main__":
    sys.exit(main())
