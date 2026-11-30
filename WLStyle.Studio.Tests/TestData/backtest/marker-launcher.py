#!/usr/bin/env python3
"""Deterministic child that emits disclosure markers to raw stdout/stderr, then writes a result."""
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from fixture_result import write_result  # noqa: E402


def main():
    args = sys.argv[1:]
    if "--config" not in args:
        return 2
    print("marker-fake-hostname.example.internal startup banner", flush=True)
    print("marker-home-prefix/runner/config/lean.json", flush=True)
    print("marker-fake-secret-credential-1234", file=sys.stderr, flush=True)
    config_path = args[args.index("--config") + 1]
    with open(config_path, encoding="utf-8") as stream:
        config = json.load(stream)
    write_result(config)
    return 0


if __name__ == "__main__":
    sys.exit(main())
