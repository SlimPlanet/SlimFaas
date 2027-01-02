"""Independent watchdog for one disposable workload. No credentials or command lines in samples."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import threading
import time

GIB = 1024**3
# Root, export and benchmark PVs may share one backing device. Never sum their free bytes.
MINIMUM = 20 * GIB
VM = r"""
import json, os, sys, time, shutil
from pathlib import Path
while True:
    paths = ['/', '/var/home/core/slimfaas-pr506', *sys.argv[1:]]
    free = {p:shutil.disk_usage(p).free for p in paths if os.path.isdir(p)}
    samples = {}
    for p in Path('/proc').glob('[0-9]*/comm'):
        try:
            name = p.read_text().strip()
            if not name.startswith(('SlimFaas','dotnet')):continue
            base = p.parent
            cmd = (base/'cmdline').read_bytes().split(b'\0')
            role = next((s for s in ('target','run','admission','features','local') if s.encode() in cmd),'node')
            fields = (base/'stat').read_text().rsplit(')',1)[1].split()
            io = {k:int(v) for k,v in (s.split(':') for s in (base/'io').read_text().splitlines())}
            samples[base.name]=[role,fields[19],(int(fields[11])+int(fields[12]))/os.sysconf('SC_CLK_TCK'),
                int(fields[21])*os.sysconf('SC_PAGE_SIZE'),io['read_bytes'],io['write_bytes']]
        except (OSError,ValueError,IndexError): pass
    print(json.dumps(dict(vm_time=time.time(),free=free,procs=samples,
        cpu=Path('/proc/stat').read_text().splitlines()[0],
        pressure=Path('/proc/pressure/memory').read_text(),
        io=Path('/sys/block/vda/stat').read_text().strip())),flush=True)
    time.sleep(1)
"""

# Executed only in the named workload container. Leave the target and supervisor alive for drain.
STOP = r"""
from pathlib import Path
import os
for p in Path('/proc').glob('[0-9]*/cmdline'):
    try:
        cmd=p.read_bytes().split(b'\0')
        if any(s.endswith((b'/SlimFaas.Benchmarks', b'SlimFaas.Benchmarks.dll')) for s in cmd[:2]) and b'run' in cmd:
            os.kill(int(p.parent.name),15)
        elif any(s.endswith((b'/recover.py', b'/copies.py')) for s in cmd[:3]):
            os.kill(int(p.parent.name),2)
    except ProcessLookupError: pass
"""


def vm_stream(path, volumes, latest, ready):
    import shlex
    command = "sudo python3 -u -c " + shlex.quote(VM) + " " + shlex.join(volumes)
    with path.open("x") as stream, subprocess.Popen(["podman", "machine", "ssh", command],
            stdout=subprocess.PIPE, text=True, start_new_session=True) as proc:
        latest["proc"] = proc
        for line in proc.stdout:
            record = json.loads(line)
            latest.update(available=min(record["free"].values()), seen=time.monotonic())
            print(line.rstrip(), file=stream, flush=True)
            ready.set()


def breach(host, remote, stale, margin):
    if stale:
        return "VM sampler unavailable"
    if min(host, remote) < MINIMUM + margin:
        return "storage reserve"
    return None


def descendants(pid, lines):
    children = {}
    for line in lines:
        fields = line.strip().split(None, 5)
        if len(fields) == 6:
            child, parent, rss, cpu, elapsed, cmd = fields
            children.setdefault(int(parent), []).append((int(child), int(rss), cpu, elapsed, cmd))
    pending = [pid]
    while pending:
        for record in children.get(pending.pop(), []):
            pending.append(record[0])
            yield record


def inventory(directory):
    readings = []
    for i in range(3):
        node = directory / f"slimfaas-{i}" / "files"
        count = size = blocks = 0
        if node.is_dir():
            for path in node.glob("*.bin"):
                try:
                    stat = path.stat()
                except FileNotFoundError:
                    continue
                count += 1
                size += stat.st_size
                blocks += stat.st_blocks * 512
        readings.append((count, size, blocks))
    return readings


def sample(pid):
    lines = subprocess.check_output(["ps", "-axww", "-o", "pid=,ppid=,rss=,time=,etime=,command="],
                                    text=True, timeout=3).splitlines()
    result = {}
    for child, rss, cpu, elapsed, cmd in descendants(pid, lines):
        args = cmd.split()
        if any(x.endswith(("SlimFaas.Benchmarks.dll", "/SlimFaas.Benchmarks")) for x in args[:2]):
            role = next((r for r in ("run", "target", "admission", "features") if r in args), "driver")
        elif args[0].endswith("/SlimFaas"):
            role = "supervisor" if "local" in args else "node"
        elif any(arg.endswith(("/recover.py", "/copies.py")) for arg in args[:4]):
            role = "chaos"
        elif "run-platform-workload.py" in cmd:
            role = "launcher"
        else:
            continue
        result[child] = (role, rss, cpu, elapsed)
    return result


def stop_remote(platform, name, config, hard=False):
    if not re.fullmatch("slimfaas-pr506-[a-z0-9-]+", name):
        raise ValueError("Invalid owned name")
    if platform == "podman":
        args = ["podman", "stop", "-t", "5", name] if hard else [
            "podman", "exec", name, "python3", "-c", STOP]
        subprocess.run(args, timeout=15, check=True)
    elif platform == "kubernetes":
        base = ["kubectl", "--kubeconfig", str(config), "--context", "kind-slimfaas-pr506", "-n", name]
        label = "slimfaas-campaign=" + name
        pods = json.loads(subprocess.check_output(base + ["get", "pods", "-l", label + ",app=campaign-driver",
                                                          "-o", "json"], timeout=8))["items"]
        for pod in pods:
            meta = pod["metadata"]
            if meta["labels"]["slimfaas-campaign"] != name or pod["status"]["phase"] != "Running":
                continue
            who = meta["name"]
            uid = subprocess.check_output(base + ["get", "pod", who, "-o", "jsonpath={.metadata.uid}"],
                                          timeout=6, text=True)
            if uid != meta["uid"]:
                raise RuntimeError("Driver replaced")
            args = ["delete", "pod", who, "--wait=false"] if hard else [
                "exec", who, "-c", "driver", "--", "python3", "-c", STOP]
            subprocess.run(base + args, timeout=10, check=True)


def watch(root, command, seconds=1200, reserve=4, platform="macos", name="", config=None, volumes=()):
    if reserve < 3 or seconds <= 0 or not command:
        raise ValueError("Invalid reserve, time or command")
    root.mkdir(parents=True, exist_ok=False)
    (root / ".keep").touch()
    latest, ready = {}, threading.Event()
    sampler = threading.Thread(target=vm_stream, args=(root / "vm.jsonl", volumes, latest, ready), daemon=True)
    sampler.start()
    deadline = time.time() + seconds
    margin = reserve * GIB
    reason, stop_time, proc = None, None, None
    ids = {}
    try:
        if not ready.wait(12):
            raise RuntimeError("VM sampler failed before launch")
        with (root / "host.jsonl").open("x") as stream:
            for n in range(10**8):
                free = min(shutil.disk_usage(path).free for path in (root, Path.cwd()))
                vm = latest["available"]
                now = time.time()
                risk = breach(free, vm, time.monotonic() - latest["seen"] > 5, margin)
                if now >= deadline:
                    risk = "deadline"
                if proc is not None and (code := proc.poll()) is not None:
                    return 2 if reason else code
                if proc is not None and (n % 2 == 0 or risk or reason):
                    ids = sample(proc.pid)
                record = dict(time=now, owner=os.getpid(), uid=os.getuid(), deadline=deadline, phase=root.name,
                              child=proc.pid if proc else None, host=free, vm=vm, processes=ids, risk=risk)
                if platform == "macos" and "INTAKE_PLAN" in os.environ and n % 2 == 0:
                    record["files"] = inventory(Path(os.environ["SLIMFAAS_PROBES"]) / "workload/state/data")
                print(json.dumps(record), file=stream, flush=True)
                temp = root / "heartbeat.tmp"
                temp.write_text(json.dumps(record))
                temp.replace(root / "heartbeat.json")
                if risk and not reason:
                    reason, stop_time = risk, now
                    (root / "INCOMPLETE").write_text(json.dumps(record))
                    if proc is None:
                        return 2
                    if platform != "macos":
                        try:
                            stop_remote(platform, name, config)
                        except (subprocess.SubprocessError, OSError) as exc:
                            print("Remote interruption failed", type(exc).__name__, flush=True)
                if reason:
                    for pid, (role, *_) in ids.items():
                        if role == "chaos" and not (root / "interrupted").exists():
                            (root / "interrupted").touch()
                            try:
                                os.kill(pid, signal.SIGINT)
                            except ProcessLookupError:
                                pass
                        if role in ("run", "admission", "features") or (now - stop_time >= 20 and role == "supervisor"):
                            try:
                                os.kill(pid, signal.SIGTERM)
                            except ProcessLookupError:
                                pass
                    if now - stop_time >= 25 and platform != "macos" and not (root / "forced").exists():
                        (root / "forced").touch()
                        stop_remote(platform, name, config, hard=True)
                    if now - stop_time >= 65:
                        return 2
                elif n == 4:
                    proc = subprocess.Popen(command, start_new_session=True)
                time.sleep(.5)
    finally:
        if proc and proc.poll() is None:
            os.killpg(proc.pid, signal.SIGTERM)
            try:
                proc.wait(timeout=8)
            except subprocess.TimeoutExpired:
                os.killpg(proc.pid, signal.SIGKILL)
                proc.wait()
        if latest.get("proc"):
            sampler_process = latest["proc"]
            if sampler_process.poll() is None:
                # podman machine ssh also starts a local OpenSSH process.
                os.killpg(sampler_process.pid, signal.SIGTERM)
            sampler.join(timeout=3)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("--seconds", type=int, default=1200)
    parser.add_argument("--reserve", type=int, default=4)
    parser.add_argument("--platform", choices=("macos", "podman", "kubernetes"), default="macos")
    parser.add_argument("--name", default="")
    parser.add_argument("--config")
    parser.add_argument("--volumes", nargs="*", default=[])
    options, cmd = sys.argv[1:sys.argv.index("--")], sys.argv[sys.argv.index("--")+1:]
    sys.exit(watch(command=cmd, **vars(parser.parse_args(options))))
