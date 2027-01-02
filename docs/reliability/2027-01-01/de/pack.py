import os,subprocess,hashlib,sys,tempfile,shutil
from pathlib import Path
run=Path(sys.argv[1]).resolve()
assert run.parent==Path(os.environ['R']).resolve() and (run/'guard.done').exists() and (run/'feature-results.json').exists()
def sha(p):
 with p.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
with (run/'archived.tsv').open('x') as out:
 for p in list(run.rglob('*.jsonl'))+[run/'accepted.csv']+list(run.glob('*/admission.json')):
    if not p.is_file() or p.is_symlink() or p.stat().st_size<120000:continue
    assert shutil.disk_usage(run).free>82850000000
    old=sha(p)
    with tempfile.TemporaryDirectory(dir=run) as tmp:
      dst=Path(tmp)/'copy'
      subprocess.run(['/usr/bin/ditto','--hfsCompression',p,dst],check=True)
      if dst.stat().st_blocks>=p.stat().st_blocks*.94:continue
      assert sha(dst)==old and dst.stat().st_mtime_ns==p.stat().st_mtime_ns
      print(old,p.stat().st_blocks*512,dst.stat().st_blocks*512,p.name,file=out,flush=True)
      os.replace(dst,p)
      assert sha(p)==old
