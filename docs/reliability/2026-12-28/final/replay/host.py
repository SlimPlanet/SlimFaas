"""Non-invasive macOS sampling beside the repository's matrix controller."""

import ctypes as c
import json
import re
import subprocess
import sys
import time
from pathlib import Path

lib = c.CDLL("/usr/lib/libSystem.B.dylib")
host = lib.mach_host_self()


def run(*cmd):
    return subprocess.check_output(cmd, text=True, stderr=subprocess.STDOUT, timeout=4)


def sample(root):
    now = time.time()
    ticks = (c.c_uint * 4)()
    count = c.c_uint(4)
    if lib.host_statistics(host, 3, ticks, c.byref(count)):
        raise OSError("HOST_CPU_LOAD_INFO")
    procs = {}
    for line in run("ps", "-axww", "-o", "pid=,time=,command=").splitlines():
        try:
            pid, cpu, cmd = line.split(None, 2)
        except ValueError:
            continue
        if str(root) not in cmd:
            continue
        if "SlimFaas.Benchmarks.dll run " in cmd:
            kind = "driver"
        elif "SlimFaas.Benchmarks.dll target" in cmd:
            kind = "target"
        elif cmd.startswith(str(root)) and "/SlimFaas" in cmd:
            kind = "supervisor" if " local up " in cmd else "node"
        else:
            continue
        procs[pid] = [kind, sum(float(t) * 60**i for i, t in enumerate(reversed(cpu.split(":"))))]
    disk = {}
    for line in run("ioreg", "-r", "-c", "IOBlockStorageDriver", "-d", "1", "-w0").splitlines():
        if '"Statistics" = ' in line:
            for k, v in re.findall(r'"([^"]+)"=(\d+)', line):
                disk[k] = disk.get(k, 0) + int(v)
    vm = run("sysctl", "-n", "vm.swapusage", "kern.memorystatus_vm_pressure_level").splitlines()
    return dict(
        utc=now,
        ticks=list(ticks),
        procs=procs,
        disk=disk,
        swap_mib=float(re.search(r"used =\s*([\d.]+)M", vm[0])[1]),
        pressure=int(vm[-1]),
        thermal=run("pmset", "-g", "therm").strip(),
    )


if __name__ == "__main__":
    folder = Path(__file__).resolve().parent
    while True:
        t = time.monotonic()
        try:
            print(json.dumps(sample(folder)), flush=True)
        except Exception as exc:
            print(json.dumps(dict(utc=time.time(), error=str(exc))), flush=True)
        if len(sys.argv) == 1:
            break
        time.sleep(max(0.1, 1 - (time.monotonic() - t)))
