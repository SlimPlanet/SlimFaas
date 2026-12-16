import os,sys,json,time,subprocess as sp,signal,shutil,runpy
from pathlib import Path
import hashlib
from collections import Counter
d=Path('artifacts/comparison').resolve()
test=runpy.run_path('.bin/test-admission-local.py')
ports=[30121,30122,30123]
def run(ref,mode,idx):
 out=d/f"mixed2-{idx:02}-{ref}-{mode}"
 out.mkdir()
 print(out.name,time.ctime(),flush=True)
 driver=d/'driver/SlimFaas.Benchmarks.dll'
 def check(stage):
  (out/'heartbeat.json').write_text(json.dumps(dict(owner=os.getpid(),phase=stage,free=shutil.disk_usage(out).free,deadline=deadline)))
  if shutil.disk_usage(out).free<3*1024**3 or time.time()>deadline: raise RuntimeError(stage)
 deadline=time.time()+180
 check('setup')
 policy=json.JSONDecoder().raw_decode(Path('slimfaas.local.yaml').read_text().split('  fibonacci2:',1)[1].split('SlimFaas/Admission: |',1)[1].lstrip())[0]
 annotations={'SlimFaas/Function':'true','SlimFaas/MinIdleReplicas':'1','SlimFaas/NumberParallelRequest':'10','SlimFaas/NumberParallelRequestPerPod':'10','prometheus.io/scrape':'true','prometheus.io/path':'/metrics','prometheus.io/port':'{port}'}
 if mode!='Default':
  policy['Sync']['Mode']=mode
  annotations['SlimFaas/Admission']=json.dumps(policy)
 m={'schemaVersion':1,'name':'mixed','cluster':dict(nodes=3,entrypointPort=30120,nodeHttpPortBase=30121,raftPortBase=3362,nodeLogLevel='Error'),'state':dict(mode='persistent',directory=str(out/'state')),'processPorts':{'from':6100,'to':6199},'functions':{'fibonacci2':{'command':['dotnet',str(d/'worker2/Fibonacci.dll')],'workingDirectory':str(d/'worker2'),'environment':{'SlimFaas__BaseUrl':'http://127.0.0.1:30120','SlimFaas__FunctionName':'fibonacci2','AdmissionTour':'true','Fibonacci__ReceiptDirectory':str(out/'receipts')},'annotations':annotations}}}
 (out/'workload.yaml').write_text(test['CHAOS']['manifest_yaml'](m))
 with (out/'cluster.log').open('w') as log:
  proc=sp.Popen(['dotnet',d/ref/'app/SlimFaas.dll','local','up','-f',out/'workload.yaml'],start_new_session=True,stdout=log,stderr=sp.STDOUT)
  try:
   test['wait_until']('gateways',lambda: all(test['CHAOS']['request'](p,'/ready',timeout=1)[0]==200 for p in ports),40)
   for p in ports: assert test['CHAOS']['request'](p,'/function/fibonacci2/hello/admission',timeout=35)[0]==200
   check('mixed')
   cmd=['dotnet',driver,'admission','--node-urls',','.join(f'http://127.0.0.1:{p}' for p in ports),'--scenario','mixed','--messages','240','--concurrency','16','--output',out,'--receipts',out/'receipts']
   result=sp.run(cmd,timeout=90)
   r=json.loads((out/'admission.json').read_text())
   samples=r['Samples']
   data=[json.loads(line) for p in (out/'receipts').glob('*.jsonl') for line in p.read_text().splitlines()]
   ids=Counter((r['Run']+'-'+str(x['Id']),x['QueueId'],ev) for x in samples if x['QueueId'] for ev in ('started','completed'))
   digest=hashlib.sha256(b'{"input":10,"stream":true}').hexdigest()
   exact=len(ids)==120 and ids==Counter((x['id'],x['element_id'],x['event']) for x in data) and all(x['bytes']==26 and x['sha256']==digest for x in data)
   a=r['Counters']
   b=r['Resources']
   row=dict(ordinal=idx,rev=ref,mode=mode,independent=exact,integrity=r['Integrity'],receipts=len(data),failures=r['Failures'],rate=r['RequestsPerSecond'],p95=r['P95Ms'],p99=r['P99Ms'],ttfb=r['TtfbP99Ms'],cpu=b['CpuMillisecondsPerMessage'],rss=b['PeakWorkingSetBytes'],raft=b['RaftEntries'],ops=a.get('slimdata_command_batch_operations_total'),allocated=a.get('system_runtime_dotnet_gc_heap_total_allocated'),wal=a.get('slimdata_wal_bytes_since_snapshot'),reports=a.get('slimfaas_admission_peer_requests'),payload=a.get('slimfaas_admission_peer_payload_bytes'))
   print(json.dumps(row,separators=(',',':')),flush=True)
   check('done')
   assert result.returncode==0 and exact and r['Integrity'] is True
   return row
  finally:
   if proc.poll() is None:proc.send_signal(signal.SIGINT);proc.wait(timeout=45)

if __name__=='__main__':
 idx=0
 for mode in sys.argv[1:]:
  for block in range(2):
   rows=[]
   for ref in ('old','new','new','old'):
    idx+=1
    rows.append(run(ref,mode,idx))
   if not any((c[k] < rows[0][k]*limit)!=(c[k] < rows[3][k]*limit)
              for c in rows[1:3] for k,limit in dict(rate=.9,p95=1.1,p99=1.1,ttfb=1.1,cpu=1.2,rss=1.1,raft=2).items()
              if c[k] is not None and rows[0][k] and rows[3][k]):break
