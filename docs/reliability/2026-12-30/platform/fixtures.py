"""Reuse the 28 December admission and queue fixtures with fresh WAL markers only."""
import argparse
from pathlib import Path


def generate(directory, candidate):
    fixture = Path(__file__).resolve().parents[2] / "2026-12-28/final/replay"
    for name in ("admit.py", "depths.py"):
        text = (fixture / name).read_text()
        if name == "admit.py":
            anchor = '    runtime = root / role / "SlimFaas"'
            new = f'''    runtime = root / "guard/SlimFaas"
    if role == "final":
        platform["prepare_fresh_wal"](run / "state", {candidate * 1024})'''
        else:
            anchor = "env = os.environ.copy()"
            new = anchor + f'''
runpy.run_path(".bin/run-platform-workload.py")["prepare_fresh_wal"](output / "state", {candidate * 1024})'''
        if text.count(anchor) != 1:
            raise ValueError(f"{name} has changed")
        with (directory / name).open("x") as stream:
            stream.write(text.replace(anchor, new))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--candidate", type=int, choices=[32, 64], required=True)
    opt = parser.parse_args()
    generate(opt.directory, opt.candidate)
