"""Compress only verified new macOS spill copies, after all timed role writers have exited."""
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def archive(root):
    if (root.resolve() != root or root.name not in ("1-before", "2-after", "3-after", "4-before")
            or Path("artifacts/platform-measurement.json").exists() or not (root / "execution.json").exists()):
        raise RuntimeError("Expected a finished matrix role")
    index = {str(Path(line.split("  ", 1)[1])): line.split("  ", 1)[0]
             for line in (root / "verified-index.sha256").read_text().splitlines()}
    for n in range(3):
        folder = root / "workload/state/data" / f"slimfaas-{n}" / "files"
        if not folder.exists() or not any(p.stat().st_size > 1000000 for p in folder.glob("*.bin")):
            continue
        if folder.resolve() != folder or subprocess.run(["lsof", "-t", "+D", folder], capture_output=True).returncode != 1:
            raise RuntimeError("Unverified spill directory")
        backup = root / f"compressed-{n}"
        if backup.exists():
            raise FileExistsError(backup)
        subprocess.run(["ditto", "--hfsCompression", folder, backup], check=True)
        for path in folder.glob("*.bin"):
            copy = backup / path.name
            if (path.resolve() != path or copy.resolve() != copy or path.stat().st_nlink != 1 or
                    not digest(path) == index[str(path.relative_to(root))] == digest(copy)):
                raise RuntimeError("Spill verification failed")
            if copy.stat().st_blocks < path.stat().st_blocks:
                with copy.open("rb") as stream:
                    os.fsync(stream.fileno())
                copy.replace(path)
        shutil.rmtree(backup)


if __name__ == "__main__":
    archive(Path(sys.argv[1]))
