set -eu -o pipefail
[[ "$DEPTH_VM_RUN" =~ ^[a-z][a-z0-9]+$ ]] || exit 2
V=$(cat "$R/fixed")
test ! -e artifacts/platform-measurement.json
test -z "$(podman ps -q)"
for role in rmanaged rldriver; do
    bash "$R/space" "$role" 84300000000
    case "$role" in
      rmanaged) target=src/SlimFaas/SlimFaas.csproj; opts=(-p:StripSymbols=true -p:IlcMultiThreaded=false);;
      rldriver) target=benchmarks/SlimFaas.Benchmarks; opts=(--self-contained true -p:PublishTrimmed=false);;
    esac
    dotnet publish "$target" -c Release -r linux-musl-arm64 -p:SourceRevisionId="$V" -p:PublishAot=false -p:DebugType=none -p:DebugSymbols=false -p:SkipClientAppBuild=true "${opts[@]}" -o "$R/$role" >"$R/$role.log" 2>&1 || { tail -9 "$R/$role.log"|cut -c1-156; exit 1; }
done
bash "$R/space" staging 84300000000
image=sha256:$(cut -d' ' -f1 "$A/diag-id")
test "$image" = "sha256:$(podman image inspect --format '{{.Id}}' localhost/slimfaas-lts398:diag-p30 | sed 's/^sha256://')"
podman run --network=none --rm --entrypoint python3 "$image" -c 'import sqlite3,sys; print(sqlite3.sqlite_version,sys.version)'
remote=/var/home/core/slimfaas-pr506/${DEPTH_VM_RUN:?}
podman machine ssh "test ! -e $remote && mkdir -p $remote/{bin,driver,bench}"
for pair in rmanaged:bin rldriver:driver .:bench; do
   source="${pair%:*}"; dest="${pair#*:}"
   if test "$source" = .; then
       COPYFILE_DISABLE=1 tar -cf - .bin/*.py tests/SlimFaas.Tests/Local/chaos_function.py
   else
       COPYFILE_DISABLE=1 tar -C "$R/$source" -cf - .
   fi | podman machine ssh "tar -C $remote/$dest -xf -"
done
(cd "$R"; shasum -a 256 rmanaged/SlimFaas rmanaged/SlimFaas.dll rmanaged/SlimData.dll rldriver/SlimFaas.Benchmarks rldriver/SlimFaas.Benchmarks.dll) |sed 's@  rmanaged/@  bin/@;s@  rldriver/@  driver/@' > "$R/fixed-linux.sha"
shasum -a 256 .bin/*.py tests/SlimFaas.Tests/Local/chaos_function.py |sed 's@  @  bench/@' >> "$R/fixed-linux.sha"
podman machine ssh "cd $remote && sha256sum --quiet -c -" < "$R/fixed-linux.sha"
bash "$R/space" staged 82000000000
