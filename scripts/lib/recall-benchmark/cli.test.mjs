import test from 'node:test'
import assert from 'node:assert/strict'
import {createServer} from 'node:http'
import {execFile} from 'node:child_process'
import {promisify} from 'node:util'
import {mkdtemp,readFile} from 'node:fs/promises'
import {fileURLToPath} from 'node:url'

test('metadata matrix, reproducibility, redaction and leak gate',async t=>{
  const out=await mkdtemp('/tmp/rr-cases-')
  let leak=false
  const server=createServer(async(req,res)=>{
    const send=x=>res.end(JSON.stringify(x))
    const url=req.url.split('?')[0]
    if(url==='/api/knowledge-bases')return send([{Id:'a'}])
    const meta={docDateUtc:'2026-01-02',category:'private-category',sourceId:'private-source'}
    if(url.endsWith('/documents'))return send({items:[{id:'b',sourceKey:'private-file',chunkCount:1,...meta}],total:1,pageSize:100})
    if(url.endsWith('/chunks'))return send({items:[{id:'c',documentId:'b',text:'private-content'.repeat(20)}],total:1})
    let body=''
    for await(const part of req)body+=part
    const f=JSON.parse(body)
    if(f.dateFrom>f.dateTo){res.statusCode=400;return send({})}
    const hit={knowledgeBaseId:'a',documentId:'b',chunkId:'c',...meta}
    send({hits:leak||f.dateFrom===meta.docDateUtc&&f.dateTo===meta.docDateUtc?[hit]:[]})
  })
  await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve))
  t.after(()=>server.close())
  const run=(...extra)=>promisify(execFile)(process.execPath,[
    fileURLToPath(new URL('../../benchmark-random-span.mjs',import.meta.url)),
    '--base','http://127.0.0.1:'+server.address().port,'--api-prefix','/api','--out-dir',out,
    '--dimensions','metadata_filter','--buckets','head','--samples-per-bucket','1','--modes','lexical',...extra
  ],{env:{}})
  await run()
  const data=await readFile(out+'/report.json','utf8')
  assert.ok(!data.includes('private-'))
  assert.equal(JSON.parse(data).overall.negative,5)
  const cases=await readFile(out+'/cases.json','utf8')
  await run('--baseline',out+'/report.json')
  await assert.rejects(run('--baseline',out+'/report.json','--seed','changed'),{code:2})
  await assert.rejects(run('--strategies','zero_overlap_semantic'),{code:2})
  leak=true
  await assert.rejects(run(),{code:1})
  assert.equal(await readFile(out+'/cases.json','utf8'),cases)
  assert.equal(JSON.parse(await readFile(out+'/report.json')).overall.leaks,4)
})
