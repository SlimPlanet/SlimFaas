"""Run a diagnostic on the usual local cluster, optionally with a second route."""
import copy
import os
import runpy
import sys

main = runpy.run_path(".bin/run-platform-workload.py")["run"]
original = main.__globals__["local_manifest"]


def local_manifest(options):
    recipe = original(options)
    functions = recipe["functions"]
    source = functions["benchmark-latency"]
    plan = os.environ["INTAKE_PLAN"]
    if "/split" in plan:
        healthy = copy.deepcopy(source)
        healthy["debugUrl"] = "http://127.0.0.1:31081"
        functions["benchmark-healthy"] = healthy
        target = copy.deepcopy(recipe["processes"]["benchmark-target"])
        target["command"][-1] = "31081"
        target["environment"].update(PORT="31081", CHAOS_FUNCTION="benchmark-healthy")
        recipe["processes"]["healthy-target"] = target
    if "/pause" in plan:
        for suffix in ("", "PerPod"):
            source["annotations"]["SlimFaas/NumberParallelRequest" + suffix] = "16"
    return recipe


if __name__ == "__main__":
    main.__globals__["local_manifest"] = local_manifest
    sys.exit(main(main.__globals__["parse_arguments"]()))
