#!/usr/bin/env python3
"""Deterministic failing child: emits fixture-provided output and exits 1.

Every mode is opt-in through a marker file next to this script:
  failure-stderr.txt   bytes written to stderr
  failure-stdout.txt   bytes written to stdout
  failure-log.txt      written to <results>/log.txt (positive fallback)
  failure-log-dir.txt  <results>/log.txt is created as a directory
  failure-log-fifo.txt <results>/log.txt is created as a FIFO
  failure-hold.txt     wait (up to 30 s) for failure-release.txt before exiting
  failure-stderr-symlink.txt  <results>/stderr.log is created as a symlink to log.txt
"""
import json
import os
import sys
import time


def read(name):
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), name)
    if not os.path.exists(path):
        return ""
    with open(path, "r", encoding="utf-8", errors="replace") as stream:
        return stream.read()


def main():
    here = os.path.dirname(os.path.abspath(__file__))
    args = sys.argv[1:]
    results = None
    if "--config" in args:
        with open(args[args.index("--config") + 1], encoding="utf-8") as stream:
            results = json.load(stream).get("results-destination-folder")
    if results:
        log = os.path.join(results, "log.txt")
        if os.path.exists(os.path.join(here, "failure-log-dir.txt")):
            os.makedirs(log, exist_ok=True)
        elif os.path.exists(os.path.join(here, "failure-log-fifo.txt")):
            if not os.path.exists(log):
                os.mkfifo(log)
        else:
            text = read("failure-log.txt")
            if text and not os.path.exists(log):
                with open(log, "w", encoding="utf-8") as stream:
                    stream.write(text)
        if os.path.exists(os.path.join(here, "failure-stderr-symlink.txt")):
            stderr = os.path.join(results, "stderr.log")
            if os.path.lexists(stderr):
                os.unlink(stderr)
            os.symlink(log, stderr)
    sys.stderr.write(read("failure-stderr.txt"))
    sys.stderr.flush()
    sys.stdout.write(read("failure-stdout.txt"))
    sys.stdout.flush()
    if os.path.exists(os.path.join(here, "failure-hold.txt")):
        deadline = time.time() + 30
        while time.time() < deadline and not os.path.exists(os.path.join(here, "failure-release.txt")):
            time.sleep(0.05)
    return 1


if __name__ == "__main__":
    sys.exit(main())
