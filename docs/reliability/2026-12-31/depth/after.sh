set -eu -o pipefail
name=$1;status=$2
test ! -f artifacts/platform-measurement.json
dir="$E/$name"
(cd "$dir"; find . -type f -print0 | xargs -0 shasum -a 256) > "$E/$name.sha256"
python3 -B .bin/prune-benchmarks.py --days 30 |tee "$E/$name-prune.log"
if grep -q 'Dry run: 0 files' "$E/$name-prune.log";then python3 -B .bin/prune-benchmarks.py --days 30 --apply;fi
df -k .|tail -1
test "$status" = 0 && test ! -f "$E/watch-$name/INCOMPLETE" || exit 2
test "$(jq .passed "$dir/workload/status.json")" = true
python3 -B "$Q/rates.py" "$dir" "$dir"
python3 -B - "$dir" <<'PY'
import json,csv,sys
from pathlib import Path
p=Path(sys.argv[1])
markers=list(p.rglob('slimdata-chunk-size'))
print('WAL',len(markers),set(x.read_text().strip() for x in markers))
assert len(markers)==3 and all(x.read_text().strip()=='65536' for x in markers)
w=p.parent/('watch-'+p.name)
h=[json.loads(line) for line in (w/'host.jsonl').open()]
for key in ('host','vm'):
 v=[row[key] for row in h]
 print(key,'start/minimum/end GB',*[round(x/1e9,3) for x in (v[0],min(v),v[-1])])
 assert min(v)>80e9
for r in csv.DictReader((p/'rates.csv').open()):
 print(*(f'{k}={r[k]}' for k in 'step ok failed missing duplicates sent_s delivered_s late_P99_ms http_P99_ms arrival_P99_ms'.split()))
 assert int(r['sent'])==int(r['ok'])==int(r['received']) and int(r['failed'])==int(r['missing'])==int(r['duplicates'])==0
PY
