#!/usr/bin/env python3
"""Browser-smoke fixture: holds the run in `running` until a release file appears, then completes."""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from fix2_behaviors import main  # noqa: E402

if __name__ == "__main__":
    sys.exit(main("gate"))
