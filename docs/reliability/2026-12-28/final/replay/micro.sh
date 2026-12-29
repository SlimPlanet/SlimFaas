#!/usr/bin/env bash
# Run from the repository root with a fresh, absolute W directory.
set -eu -o pipefail
test -n "$W" && test -d "$W"
test ! -e artifacts/platform-measurement.json
here=$(cd "$(dirname "$0")" && pwd)
cp "$here/probe.py" "$W/"
cp "$here/measure.cs.txt" "$W/measure.cs"
for file in DeadlineBenchmarks PushRunBenchmarks; do
  git show "9e577094:benchmarks/SlimFaas.Benchmarks/$file.cs" > "$W/$file.cs"
done
for n in original batch direct builder share;do
  src="$W/probe-$n"
  mkdir -p "$src/probe"
  git archive 741cd725 src/SlimData Directory.Build.props Directory.Build.targets Directory.Packages.props .editorconfig global.json eng |tar xf - -C "$src"
  case "$n" in
    original) ;;
    batch) git archive bf1efc13 src/SlimData/{MultiRateAdaptiveBatcher,BatchDeadlines}.cs | tar xf - -C "$src" ;;
    *) git archive 9e577094 src/SlimData/{IndexedQueue,SlimDataInterpreter}.cs | tar xf - -C "$src"
       python3 "$here/variant.py" "$src" "$n" ;;
  esac
  (
   cd "$src"
   python3 "$W/probe.py" "$n"
   cp "$W/measure.cs" probe/Program.cs
   cat > probe/Probe.csproj <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <AssemblyName>SlimFaas.CollectionProbe</AssemblyName>
  </PropertyGroup>
  <ItemGroup><ProjectReference Include="../src/SlimData/SlimData.csproj" /></ItemGroup>
</Project>
EOF
   dotnet build -c Release probe > "$W/probe-$n.log" 2>&1 || { grep -iE 'error|erreur' "$W/probe-$n.log" |head -10; exit 1; }
  )
done

export DOTNET_TieredCompilation=0
set -eu
test ! -e artifacts/platform-measurement.json
mkdir "$W/steady-micro"
touch "$W/steady-micro/.keep"
i=0
for n in original batch batch original direct builder share original original share builder direct;do
 i=$((i+1))
 dll="$W/probe-$n/probe/bin/Release/net11.0"
 shasum -a 256 "$dll/SlimData.dll" "$dll/SlimFaas.CollectionProbe.dll" >> "$W/steady-micro/ids.sha256"
 date -u
 echo "$i $n"
 dotnet "$dll/SlimFaas.CollectionProbe.dll" "$n" > "$W/steady-micro/$i-$n.csv"
done

python3 "$here/repeat-summary.py"
