#!/usr/bin/env python3
"""Build a common managed replay driver in an isolated git archive of any compared revision."""
import argparse
import hashlib
from pathlib import Path
import re
import shutil
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("revision")
parser.add_argument("directory", type=Path)
args = parser.parse_args()
root = Path(__file__).resolve().parents[1]
output = args.directory.resolve()
if not re.fullmatch(r"[^-\s\x00][^\s\x00]*", args.revision):
    parser.error("Expected a Git revision, such as HEAD, a branch name or a commit ID")
# Feed exactly one revision to Git's batch protocol. Only a resolved commit ID
# may enter the archive command's argument vector.
resolved = subprocess.check_output(
    ["git", "cat-file", "--batch-check=%(objectname) %(objecttype)"],
    input=args.revision + "^{commit}\n", cwd=root, text=True)
commit = re.fullmatch(r"([0-9a-f]{40}|[0-9a-f]{64}) commit\n", resolved)
if not commit:
    parser.error("Could not resolve a single commit ID")
sha = commit.group(1)
output.mkdir(parents=True, exist_ok=False)
archive = subprocess.check_output(["git", "archive", sha, "src/SlimData", "eng", "global.json", "Directory.Build.props",
                                   "Directory.Build.targets", "Directory.Packages.props", ".editorconfig", "version.txt"], cwd=root)
subprocess.run(["tar", "-xf", "-"], cwd=output, input=archive, check=True)
data = output / "src/SlimData"
probe = output / "probe"
probe.mkdir()
defines = "QUEUE_PROBE" if (data / "HttpAdmission.cs").exists() else "QUEUE_PROBE;LEGACY_QUEUE"
(probe / "Probe.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <AssemblyName>SlimFaas.Benchmarks</AssemblyName>
    <DefineConstants>{defines}</DefineConstants>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <ProjectReference Include="../src/SlimData/SlimData.csproj" />
  </ItemGroup>
</Project>""")
(probe / "Program.cs").write_text("""using SlimFaasBenchmark;
try
{
    return QueueDrainProbe.Run(CommandArguments.Parse(args));
}
catch (ArgumentException error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
""")
for source in ["CommandArguments.cs", "QueueDrainProbe.cs"]:
    shutil.copyfile(root / "benchmarks/SlimFaas.Benchmarks/Application" / source, probe / source)
# The probe runs on one thread. Count field reads, including repeated visits,
# and element constructions after seeding. Never instrument a deployed runtime.
(data / "QueueProbeCounters.cs").write_text("""namespace SlimData;
internal static class QueueProbeCounters
{
    internal static long Reads { get; set; }
    internal static long Copies { get; set; }
    internal static void Reset() => Reads = Copies = 0;
}
""")
interpreter = data / "SlimDataInterpreter.cs"
text = interpreter.read_text()
edits = {
    "        Value = value;\n        Id = id;": "        QueueProbeCounters.Copies++;\n        Value = value;\n        Id = id;",
    "public ImmutableArray<QueueHttpTryElement> RetryQueueElements { get; set; }":
        "public ImmutableArray<QueueHttpTryElement> RetryQueueElements { get { QueueProbeCounters.Reads++; return field; } set; }"
}
for old, new in edits.items():
    if text.count(old) != 1:
        raise RuntimeError(f"Unrecognized queue implementation in {sha}")
    text = text.replace(old, new)
interpreter.write_text(text)
subprocess.run(["dotnet", "build", "probe/Probe.csproj", "-c", "Release", "-p:PublishAot=false", "-p:PublishTrimmed=false"],
               cwd=output, check=True)
driver = probe / "bin/Release/net11.0/SlimFaas.Benchmarks.dll"
print(sha, hashlib.sha256(driver.read_bytes()).hexdigest(), driver)
