#!/usr/bin/env python3
"""Barrier-driven child fixture: announces readiness, waits for a release file, then writes a result."""
import json
import os
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from fixture_result import write_result  # noqa: E402


def main():
    args = sys.argv[1:]
    if "--config" not in args:
        return 2
    config_path = args[args.index("--config") + 1]
    with open(config_path, encoding="utf-8") as stream:
        config = json.load(stream)
    results = config["results-destination-folder"]
    os.makedirs(results, exist_ok=True)
    # A grandchild inherits stdout/stderr and keeps the pipes open after the parent exits.
    grandchild = subprocess.Popen(["sleep", "300"])
    # PID files are published atomically (write, then rename) so a reader never sees a partial id.
    for name, value in (("grandchild.pid", grandchild.pid), ("launcher.pid", os.getpid())):
        with open(os.path.join(results, name + ".tmp"), "w", encoding="utf-8") as stream:
            stream.write(str(value))
        os.replace(os.path.join(results, name + ".tmp"), os.path.join(results, name))
    with open(os.path.join(results, "ready.tmp"), "w", encoding="utf-8") as stream:
        stream.write("ready")
    os.replace(os.path.join(results, "ready.tmp"), os.path.join(results, "ready"))
    release = os.path.join(results, "release")
    while not os.path.exists(release):
        time.sleep(0.02)
    if os.path.exists(os.path.join(results, "parent-first")):
        # Parent exits first; only the grandchild still holds the pipes.
        return 0
    write_result(config)
    with open(os.path.join(results, "finished"), "w", encoding="utf-8") as stream:
        stream.write("done")
    return 0


if __name__ == "__main__":
    sys.exit(main())
