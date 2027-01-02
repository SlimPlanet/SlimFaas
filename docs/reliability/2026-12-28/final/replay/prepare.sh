#!/usr/bin/env bash
# Build the archived macOS sources. Never run this beside a timed workload.
set -eu -o pipefail
test -n "$W" && test -d "$W"
test ! -e artifacts/platform-measurement.json
here=$(cd "$(dirname "$0")" && pwd)
inputs=(src/SlimData src/SlimFaas Directory.Build.props Directory.Build.targets Directory.Packages.props .editorconfig global.json eng)
for role in "$@"; do
  src="$W/source-$role"
  mkdir "$src"
  if test "$role" = driver; then
    git archive 741cd725 "${inputs[@]}" benchmarks tools/SlimFaas.MemoryLab client/dotnet | tar xf - -C "$src"
    (cd "$src"
     dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true
     dotnet build tools/SlimFaas.MemoryLab -c Release)
    cp -R "$src/benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0" "$W/driver"
    cp -R "$src/tools/SlimFaas.MemoryLab/bin/Release/net11.0" "$W/memory"
    cp "$here/host.py" "$W/host.py"
    continue
  fi
  sha=$(awk -F, -v key="$role" '$1 == key {print $2}' "$here/../builds.csv")
  test -n "$sha"
  case "$role" in
    stable)
      gh release download 0.94.0 --repo SlimPlanet/SlimFaas --pattern SlimFaas-osx-arm64.zip --dir "$src"
      (cd "$src"
       echo 'de2763a7139e789df1a66ca1d445465d7ce8d79a765444b9455d736de7d8e833  SlimFaas-osx-arm64.zip' | shasum -c -a 256
       unzip -q SlimFaas-osx-arm64.zip -d "$W/stable")
      chmod +x "$W/stable/SlimFaas"
      echo "$sha" > "$W/$role.commit"
      continue ;;
    ref) base=bfa2de56 ;;
    coord|pace|push) base=bf1efc13 ;;
    nopace) base=9e577094 ;;
    *) base="$sha" ;;
  esac
  git archive "$base" "${inputs[@]}" | tar xf - -C "$src"
  case "$role" in
    ref) patch -d "$src" -p1 < "$here/alignment.diff" ;;
    coord) patch -d "$src" -p1 < "$here/coalescing.diff" ;;
    push) git archive 9e577094 src/SlimData/{IndexedQueue,SlimDataInterpreter}.cs | tar xf - -C "$src" ;;
    nopace|pace)
      parent=47c6e167
      if test "$role" = nopace; then parent=cd0414d0; fi
      git archive "$parent" src/SlimFaas/Database/SlimData{BatchLoadController,Service}.cs | tar xf - -C "$src" ;;
  esac
  echo "$sha" > "$W/$role.commit"
  (cd "$src"
   dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 \
     -p:SkipClientAppBuild=true -p:SourceRevisionId="$sha" -o "$W/$role")
  shasum -a 256 "$W/$role/SlimFaas"
done
