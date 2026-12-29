import os,time,tempfile,json,socket,subprocess,urllib.request as u,urllib.error
from pathlib import Path
workspace=tempfile.TemporaryDirectory(prefix='rr-isolated-')
root=Path(workspace.name)
with socket.socket() as s:
 s.bind(("127.0.0.1",0))
 base="http://127.0.0.1:"+str(s.getsockname()[1])
def check(path,method='GET',body=None,expected=(200,201,202,204)):
 req=u.Request(base+path,method=method,data=None if body is None else json.dumps(body).encode(),headers={"Content-Type":"application/json"})
 try:r=u.urlopen(req,timeout=10)
 except urllib.error.HTTPError as e:r=e
 data=r.read()
 print(method,path,r.status,r.headers.get_content_type(),flush=True)
 assert r.status in expected,(path,r.status)
 if path.startswith('/api/'):
  return json.loads(data) if data else None
 if path.endswith('.js'):assert 'javascript' in r.headers.get_content_type()
 else:assert r.headers.get_content_type()=='text/html'
host=Path("Host/ReferenceRAG.WebHost/bin/Debug/net10.0/ReferenceRAG.WebHost.dll").resolve()
env=dict(PATH=os.environ["PATH"],HOME=str(root),REFERENCERAG_CONTENT_ROOT=str(root),REFERENCERAG_DATA_PATH=str(root/'data'),RR_WORKFLOW_DIRECTORY=str(root/'workflow-center'),DOTNET_PROCESSOR_COUNT='2',ASPNETCORE_URLS=base)
p=subprocess.Popen(['dotnet',str(host),'--urls',base],cwd=root,env=env,stdout=open(root/'service.log','w'),stderr=subprocess.STDOUT)
try:
 for t in range(90):
  if p.poll()!=None:raise RuntimeError('Host exited')
  try:
   with u.urlopen(base+'/api/system/health',timeout=2) as r:break
  except Exception:time.sleep(1)
 else:raise RuntimeError('startup timeout')
 for path in ['/workflows/runs','/workflows/definitions','/workflows/scan-policies','/analysis/results','/notes','/governance/presets','/logs','/app/views/RunCenter.js']:check(path)
 profile=check('/api/workflows/profile')
 assert profile['global'] and profile['read']
 check('/api/workflows/summary')
 payload={'workflowType':'kb_sync','payload':{'knowledgeBaseId':'qa-none'},'maxTotalTokens':1000}
 definition=dict(payload,name='qa',version=0,published=True)
 check('/api/workflows/definitions','POST',definition)
 check('/api/workflows/definitions','POST',definition,(409,))
 assert check('/api/workflows/definitions')[0]['version']==1
 check('/api/workflows','POST',dict(payload,workflowType='ai_scoped_analysis',payload={'saveToAnnotations':True}),(400,))
 check('/api/workflows','POST',dict(payload,payload={'llmApiKey':'dummy'}),(400,))
 plan={'name':'qa','enabled':False,'targetType':'kb_sync','targetPayloadJson':json.dumps(payload['payload']),'intervalSeconds':600}
 assert len(check('/api/schedules/preview','POST',plan))==5
 row=check('/api/schedules','POST',plan)
 key='/api/schedules/'+row['scheduleId']
 run=check(key+'/trigger-now','POST')
 assert check(key)['state']=='Paused'
 assert check(key+'/runs')[0]['workflowRunId']==run['workflowRunId']
 assert check('/api/workflows/'+run['workflowRunId'])['run']['workflowType']=='kb_sync'
 check(key,'DELETE')
 print('PASS isolated RR web smoke')
finally:
 if p.poll()==None:
  p.terminate()
  try:p.wait(12)
  except subprocess.TimeoutExpired:p.kill();p.wait()
 workspace.cleanup()
