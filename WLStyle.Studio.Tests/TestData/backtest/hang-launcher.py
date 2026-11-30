#!/usr/bin/env python3
"""Deterministic child-process fixture: starts a grandchild and never completes on its own."""
import json
import os
import subprocess
import sys
import time


def main():
    args = sys.argv[1:]
    if "--config" not in args:
        print("fixture launcher requires --config", file=sys.stderr)
        return 2
    config_path = args[args.index("--config") + 1]
    with open(config_path, encoding="utf-8") as stream:
        config = json.load(stream)
    results = config["results-destination-folder"]
    os.makedirs(results, exist_ok=True)
    grandchild = subprocess.Popen(["sleep", "300"])
    with open(os.path.join(results, "hang.pid"), "w", encoding="utf-8") as stream:
        stream.write(str(grandchild.pid))
    print("fixture launcher: hanging with grandchild " + str(grandchild.pid), flush=True)
    while True:
        time.sleep(1)


if __name__ == "__main__":
    sys.exit(main())
