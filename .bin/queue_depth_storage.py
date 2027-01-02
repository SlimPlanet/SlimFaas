"""Between-run housekeeping for one owned depth run. Never scan other campaigns."""
import gzip
import hashlib
import json
import os
from pathlib import Path
import runpy
import shutil
import stat
import tempfile
import time

guard = runpy.run_path(str(Path(__file__).with_name("queue_depth_guard.py")))


def free(path):
    return shutil.disk_usage(path).free


def wait_for_start(measure, reclaim, pause=time.sleep, attempts=60):
    """Retry the same inclusive gate before any timed work. No check on restart."""
    for attempt in range(attempts):
        reclaim()
        if min(measure()) >= guard["START"]:
            return
        if attempt + 1 < attempts:
            pause(10)
    raise RuntimeError("insufficient start space after cleanup")


def scratch_ok(available, size):
    # Allow for an incompressible gzip stream, directory entries and filesystem blocks.
    return available - size - size // 100 - 1024**2 > guard["STOP"]


def digest(stream):
    h = hashlib.sha256()
    for block in iter(lambda: stream.read(1024**2), b""):
        h.update(block)
    return h.hexdigest()


def pack(path, closed):
    """Only seal a closed, explicitly owned journal. Preserve the source on every failure."""
    if not closed() or path.resolve() != path or not path.is_file():
        return None
    original = path.lstat()
    archive = path.with_suffix(path.suffix + ".gz")
    if (original.st_nlink != 1 or not stat.S_ISREG(original.st_mode) or original.st_uid != os.getuid()
            or archive.exists() or archive.is_symlink() or not scratch_ok(free(path), original.st_size)):
        return None
    with tempfile.TemporaryDirectory(dir=path.parent) as temp:
        dest = Path(temp) / "journal.gz"
        hasher = hashlib.sha256()
        with path.open("rb") as src, dest.open("xb") as target:
            with gzip.GzipFile(fileobj=target, mode="wb", compresslevel=3, mtime=0) as compressed:
                for block in iter(lambda: src.read(1024**2), b""):
                    hasher.update(block)
                    compressed.write(block)
            target.flush()
            os.fsync(target.fileno())
        if dest.stat().st_blocks >= original.st_blocks:
            return None
        with gzip.open(dest, "rb") as check:
            if digest(check) != hasher.hexdigest():
                raise OSError("journal readback mismatch")
        if not closed():
            return None
        now = path.lstat()
        if (now.st_ino, now.st_ctime_ns, now.st_size) != (original.st_ino, original.st_ctime_ns, original.st_size):
            return None
        os.link(dest, archive)
        with archive.open("rb") as stream:
            checksum = digest(stream)
        with gzip.open(archive, "rb") as check:
            if digest(check) != hasher.hexdigest():
                raise OSError("installed journal readback mismatch")
        if not closed() or path.lstat().st_ctime_ns != original.st_ctime_ns:
            return None
        path.unlink()
        return dict(file=path.name, bytes=original.st_size, gzip=archive.stat().st_size,
                    sha256=hasher.hexdigest(), archive_sha256=checksum)


def stopped(pid):
    try:
        os.killpg(pid, 0)
    except ProcessLookupError:
        return True
    except PermissionError:
        return False
    return False


def clean(run, groups):
    """The owner provides its child groups only after waiting for their exit."""
    def closed():
        return ((run / "guard.done").is_file() and not (run / ".active").exists()
                and not (run / ".pin-raw").exists() and all(stopped(pid) for pid in groups))

    if not closed():
        return False
    before = free(run)
    record = dict(time=time.time(), before=before, files=[], errors=[])
    paths = [run / name for name in ("accepted.csv", "samples.jsonl", "cluster.log", "guard.jsonl")]
    paths.extend(sorted((run / "receipts").glob("receipts-*.jsonl")))
    for path in paths:
        try:
            if path.is_file() and path.stat().st_size >= 256 * 1024:
                result = pack(path, closed)
                if result:
                    record["files"].append(result | {"file": str(path.relative_to(run))})
        except (OSError, EOFError) as error:
            record["errors"].append(str(error))
    record["after"] = free(run)
    record["net_free_change"] = record["after"] - before
    with (run / "cleanup.jsonl").open("a") as out:
        print(json.dumps(record), file=out)
    return not record["errors"]
