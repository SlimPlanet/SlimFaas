"""Archive only new immutable payload copies in an already stopped diagnostic VM role.

Run via podman machine ssh after collecting the workload. Retain the index, WAL, snapshots,
metadata and compressed bytes in the original VM. Decompress before using a forensic copy.
"""
import hashlib
import os
from pathlib import Path
import re
import subprocess
import sys


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def pack(root):
    if (root != root.resolve() or not re.fullmatch(
            r"/var/home/core/slimfaas-pr506/(?:podman|a30runs)/slimfaas-pr506-a30[a-z0-9]+-http-attempt-[12]-[1-4]-(?:before|after)",
            str(root))):
        raise ValueError("Unexpected disposable role")
    if not (root / "workload/results.json").is_file():
        raise ValueError("Keep incomplete evidence intact")
    state = root / ("workload/state" if root.parent.name == "podman" else "state")
    for fd in Path("/proc").glob("[0-9]*/fd/*"):
        try:
            if os.readlink(fd).startswith(str(state) + "/"):
                raise RuntimeError("Live volume")
        except FileNotFoundError:
            pass
    with (root / "spill.sha256").open("x") as manifest:
        for path in sorted(state.glob("data/*/**/files/*.bin")):
            if path.resolve() != path or path.stat().st_nlink != 1 or path.stat().st_size != 2097152:
                continue
            original = digest(path)
            stored = path.with_suffix(".bin.zst")
            if stored.exists():
                raise FileExistsError(stored)
            subprocess.run(["zstd", "-q", "-1", str(path), "-o", str(stored)], check=True)
            with subprocess.Popen(["zstd", "-dq", "-c", str(stored)], stdout=subprocess.PIPE) as proc:
                if hashlib.file_digest(proc.stdout, "sha256").hexdigest() != original or proc.wait() != 0:
                    raise RuntimeError("Archive verification error")
            if digest(path) != original:
                raise RuntimeError("Spill changed")
            with stored.open("rb") as stream:
                os.fsync(stream.fileno())
            print(original, " " + str(path.relative_to(root)), file=manifest, flush=True)
            os.fsync(manifest.fileno())
            path.unlink()
    print(digest(root / "spill.sha256"), root, flush=True)


if __name__ == "__main__":
    pack(Path(sys.argv[1]))
