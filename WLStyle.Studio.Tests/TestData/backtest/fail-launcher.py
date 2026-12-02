#!/usr/bin/env python3
"""Deterministic failing child: emits fixture-provided stdout/stderr and exits 1.

The test writes ``failure-stderr.txt`` / ``failure-stdout.txt`` next to this file; missing files
mean no output. Nothing else is read, so the diagnostic path is fully controlled by the test.
"""
import os
import sys


def read(name):
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), name)
    if not os.path.exists(path):
        return ""
    with open(path, "r", encoding="utf-8", errors="replace") as stream:
        return stream.read()


def main():
    sys.stderr.write(read("failure-stderr.txt"))
    sys.stderr.flush()
    sys.stdout.write(read("failure-stdout.txt"))
    sys.stdout.flush()
    return 1


if __name__ == "__main__":
    sys.exit(main())