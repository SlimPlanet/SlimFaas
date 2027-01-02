"""Use the same exclusive run lock even for diagnostic jobs."""
from pathlib import Path
import runpy
import subprocess
import sys


@runpy.run_path(".bin/run-platform-matrix.py")["isolated_measurement"]
def timed(root):
    sys.exit(subprocess.call(sys.argv[2:]))


if __name__ == "__main__":
    timed(Path(sys.argv[1]))
