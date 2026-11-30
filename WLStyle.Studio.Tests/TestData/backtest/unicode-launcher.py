#!/usr/bin/env python3
"""Emits a very long unterminated multibyte line, then a result, to test byte-bounded capture."""
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from fixture_result import write_result  # noqa: E402


def main():
    args = sys.argv[1:]
    if "--config" not in args:
        return 2
    sys.stdout.write("€" * 200000)
    sys.stdout.flush()
    config_path = args[args.index("--config") + 1]
    with open(config_path, encoding="utf-8") as stream:
        config = json.load(stream)
    write_result(config)
    return 0


if __name__ == "__main__":
    sys.exit(main())
