"""Create private copies of the December controllers with the depth campaign's resource floor."""
from pathlib import Path
import shutil
import sys

source = Path(__file__).resolve().parents[2] / "2026-12-30/admission"
out = Path(sys.argv[1])
out.mkdir()
for name in ("archive.py", "vault.py", "guarded.py"):
    shutil.copyfile(source / name, out / name)
code = (source / "watch.py").read_text()


def replace(original, updated):
    global code
    if code.count(original) != 1:
        raise ValueError(original)
    code = code.replace(original, updated)


replace("MINIMUM = 20 * GIB", """MINIMUM = 80_700_000_000 - 3 * GIB
import runpy
resources = runpy.run_path(".bin/queue_depth_guard.py")""")
replace("samples = {}", """m={k:int(v.split()[0])*1024 for k,v in (l.split(':') for l in open('/proc/meminfo'))}
    mem=[m['MemAvailable'],m['SwapTotal']-m['SwapFree']]
    inodes=min(os.statvfs(p).f_favail for p in free)
    samples = {}""")
replace("dict(vm_time=time.time(),", "dict(vm_time=time.time(),mem=mem,inodes=inodes,")
replace('latest.update(available=min', 'latest.update(mem=record["mem"],inodes=record["inodes"],available=min')
replace("margin = reserve * GIB", "margin = reserve * GIB\n    first = None")
replace("if now >= deadline:", """volumes = {"local": [free, min(os.statvfs(p).f_favail for p in (root, Path.cwd()))],
                           "vm": [vm, latest["inodes"]]}
                system = {"volumes": volumes, "memory": {"local": resources["memory"](), "vm": latest["mem"]}}
                risk = risk or resources["unsafe"](system, first or system)
                if proc is None and min(free, vm) < 82_000_000_000:
                    risk = "insufficient starting headroom"
                first = first or system
                if now >= deadline:""")
replace("record = dict(time=now,", "record = dict(**system, time=now,")
(out / "watch.py").write_text(code)
compile(code, str(out / "watch.py"), "exec")
