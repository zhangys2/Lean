#!/usr/bin/env python3
"""Fix-round-2 fixture launcher: behavior 'empty-summary' (see fix2_behaviors.py)."""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from fix2_behaviors import main  # noqa: E402

if __name__ == "__main__":
    sys.exit(main("empty-summary"))
