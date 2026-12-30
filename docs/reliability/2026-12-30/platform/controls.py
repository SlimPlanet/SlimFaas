"""Replay both same-geometry comparisons with the same official comparator."""
import json
from pathlib import Path
import sys
from review import controls, save

for arg in sys.argv[1:]:
    root = Path(arg).resolve()
    records = [dict(block=block, start=x, end=y, verdict=decision["verdict"],
                    failures=json.dumps(decision.get("Failures")))
               for block, x, y, decision in controls(root)]
    save(root.parent / (root.name + "-review/controls.csv"), records)
