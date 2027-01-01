"""Independent resource guard for queue-depth tests. 80 GB at launch, 20 GiB plus shutdown headroom during a run."""
import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import time

START = 80_000_000_000
RESERVE = 20 * 1024**3
# Allow three members to finish an in-flight write during controller shutdown.
STOP = RESERVE + 2 * 1024**3


def budget(count, size, mixed):
    """Three replicas, current and pending snapshots, retained generation, WAL and journals."""
    large = count // 20 if mixed else 0
    payload = (count - large) * size + large * 2097152
    files = count if size > 1048576 else large
    inline = payload - (large * 2097152 if mixed else payload if size > 1048576 else 0)
    # Include envelope, retries, Raft metadata and file proofs in the worst case.
    # This fixture has a fixed route, three gateways, one retry and no user headers
    # beyond ID and hash. The 100k control occupied < 450 bytes/item including a
    # 128-byte body. Allow 384 bytes of overhead plus 96 MiB of WAL per node.
    replica = inline + count * 384 + files * 2048
    return 3 * (3 * replica + payload - inline + files * 8192 + 96 * 1024**2) + count * 768


def volume(path):
    stat = os.statvfs(path)
    return [shutil.disk_usage(path).free, stat.f_favail if stat.f_files else None]


def memory():
    if sys.platform == "darwin":
        raw = subprocess.check_output(["vm_stat"], text=True, timeout=3)
        page = int(re.search(r"page size of (\d+)", raw)[1])
        pages = sum(int(re.search("Pages " + key + r":\s+(\d+)", raw)[1])
                    for key in ("free", "inactive", "speculative"))
        swap = subprocess.check_output(["sysctl", "-n", "vm.swapusage"], text=True, timeout=3)
        used, unit = re.search(r"used\s*=\s*([\d.]+)([KMG])", swap).groups()
        return [page * pages, int(float(used) * 1024 ** (" KMG".index(unit)))]
    data = {a: int(b.strip().split()[0]) * 1024 for a, b in
            (line.split(":") for line in Path("/proc/meminfo").read_text().splitlines())}
    available = data["MemAvailable"]
    cgroup = Path("/sys/fs/cgroup")
    limit = cgroup / "memory.max"
    if limit.exists() and (value := limit.read_text().strip()).isdigit():
        available = min(available, int(value) - int((cgroup / "memory.current").read_text()))
    return [available, data["SwapTotal"] - data["SwapFree"]]


def unsafe(record, first=None, estimate=0, files=0):
    # Only the first sample gates launch. Data mounts can have smaller quotas
    # than their backing device. Evaluate those independently of the 80 GB gate.
    starting = first is None
    first = first or record
    launch = record.get("launch", ("host", "vm"))
    record["stage"] = "launch" if starting else "running"
    record["below_start"] = [p for p, (free, _) in record["volumes"].items() if free < START]
    for path, (free, inodes) in record["volumes"].items():
        if free <= STOP:
            return f"disk emergency: {path}"
        if starting and path in launch and free < START:
            return f"insufficient start space: {path}"
        if starting and path in record.get("data", ()) and free < estimate + STOP:
            return f"data capacity: {path}"
        if inodes is not None and inodes < 50000 + (files if starting else 0):
            return f"inode emergency: {path}"
    for system in record["memory"]:
        ram, swap = record["memory"][system]
        if ram < 1_500_000_000 or swap - first["memory"][system][1] > 512_000_000:
            return "memory pressure"
    return None


def watch(output, parent, estimate, files, deadline):
    first = None
    remote = None
    try:
        # macOS watches the backing device and the Podman VM independently.
        if sys.platform == "darwin" and os.environ.get("QUEUE_WATCH_VM") == "1":
            command = """import time,os,json
while True:
 s=os.statvfs('/')
 m={k:int(v.split()[0])*1024 for k,v in (l.split(':') for l in open('/proc/meminfo'))}
 print(json.dumps([[s.f_bavail*s.f_frsize,s.f_favail],[m['MemAvailable'],m['SwapTotal']-m['SwapFree']]]),flush=True)
 time.sleep(.5)"""
            import shlex
            remote = subprocess.Popen(["podman", "machine", "ssh", "python3 -u -c " + shlex.quote(command)],
                                      stdout=subprocess.PIPE, start_new_session=True)
        with (output / "guard.jsonl").open("x") as stream:
            while os.getppid() == parent and not (output / "guard.done").exists():
                paths = [output, output / "state", output / "receipts", Path.cwd(),
                         *(output / "state/data").glob("slimfaas-*"), *(output / "state/data").glob("volume-*")]
                volumes = {str(p): volume(p) for p in paths if p.exists()}
                record = {"time": time.time(), "volumes": volumes, "memory": {"local": memory()}}
                if remote:
                    import select
                    if not select.select([remote.stdout], [], [], 4)[0]:
                        raise TimeoutError("VM sampler stale")
                    volumes["vm"], record["memory"]["vm"] = json.loads(remote.stdout.readline())
                record["launch"] = [str(Path.cwd()), *(["vm"] if remote else [])]
                record["data"] = [str(p) for p in paths if p != Path.cwd() and p.exists()]
                error = unsafe(record, first, estimate, files)
                if error:
                    record["stop"] = error
                print(json.dumps(record), file=stream, flush=True)
                if error or time.time() > deadline:
                    raise RuntimeError(error or "deadline")
                if not first:
                    first = record
                    (output / "guard.ready").touch()
                if not remote:
                    time.sleep(.5)
    except Exception as error:
        (output / "INCOMPLETE").write_text(str(error))
        if first and os.getppid() == parent:
            os.kill(parent, signal.SIGINT)
        raise
    finally:
        if remote and remote.poll() is None:
            os.killpg(remote.pid, signal.SIGTERM)
            remote.wait(timeout=5)


if __name__ == "__main__":
    watch(Path(sys.argv[1]), *map(int, sys.argv[2:]))
