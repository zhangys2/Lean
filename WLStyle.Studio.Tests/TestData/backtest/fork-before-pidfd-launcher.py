#!/usr/bin/env python3
"""Fixture: forks a marked descendant before the root-pidfd fault is observed.

The ProcessFault('root-pidfd') callback waits for escaped.pid, so the descendant is
alive when ChildProcess.Start fails closed without a root handle.
"""
import os
import signal
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from fix2_behaviors import publish, load_config  # noqa: E402


def main():
    config = load_config()
    results = config["results-destination-folder"]
    child = os.fork()
    if child == 0:
        signal.signal(signal.SIGTERM, signal.SIG_IGN)
        signal.signal(signal.SIGINT, signal.SIG_IGN)
        os.setsid()
        publish(os.path.join(results, "escaped.pid"), str(os.getpid()))
        while True:
            time.sleep(1)
    publish(os.path.join(results, "launcher.pid"), str(os.getpid()))
    # Stay alive until the supervisor reaps; do not exit before the fault callback runs.
    while True:
        time.sleep(1)


if __name__ == "__main__":
    sys.exit(main())
