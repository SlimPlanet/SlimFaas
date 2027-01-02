"""Run the standard Local chaos ledger on a fresh fixture, then boot two offline copies."""
from pathlib import Path
import runpy
import shutil
import sys

chaos = runpy.run_path(".bin/test-slimdata-local-chaos.py")
prepare = runpy.run_path(".bin/run-platform-workload.py")["prepare_fresh_wal"]


class Campaign(chaos["Campaign"]):
    def __init__(self, options):
        if options.resume or options.backend_config or options.state_directory or options.output.exists():
            raise ValueError("Require a fresh dedicated Local root")
        super().__init__(options)
        (self.output / ".keep").touch()
        if chunk:
            prepare(self.state_root, chunk)

    def restarts(self):
        super().restarts()
        follower = (self.leader() + 1) % 3
        self.stop()
        source = self.state_root
        original = self.manifest.read_text()
        if original.count(str(source)) != 1 or source != self.output / "state":
            raise ValueError("Cannot relocate fixture")
        for phase in ["offline-restore", "new-follower-volume"]:
            self.phase = phase
            self.state_root = self.output / phase
            removed = f"slimfaas-{follower}"

            def ignore(path, names):
                return [removed] if phase == "new-follower-volume" and Path(path) == source / "data" else []

            shutil.copytree(source, self.state_root, ignore=ignore)
            if phase == "new-follower-volume":
                node = self.state_root / "data" / removed
                if node.exists():
                    raise RuntimeError("Not a fresh volume")
                if chunk:
                    wal = node / "wal"
                    wal.mkdir(parents=True)
                    with (wal / "slimdata-chunk-size").open("x") as marker:
                        marker.write(str(chunk))
            self.manifest = self.output / (phase + ".yaml")
            self.manifest.write_text(original.replace(str(source), str(self.state_root)))
            self.start()
            self.verify()
            self.reconcile()
            self.audit()
            self.results.append(dict(phase=phase, passed=True, follower=follower))
            print(self.results[-1], flush=True)
            if phase == "offline-restore":
                self.stop()


if __name__ == "__main__":
    chunk = int(sys.argv.pop(1))
    main = chaos["main"]
    main.__globals__["Campaign"] = Campaign
    main()
