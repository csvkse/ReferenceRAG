import {stages} from './lib/recall-benchmark/stages.mjs'
import {parseArgs} from 'node:util'
import {mkdirSync,writeFileSync,readFileSync} from 'node:fs'
import {hash,random,query,path,inside,grade,escaped,metrics,diagnose} from './lib/recall-benchmark/core.mjs'

const strings='base api-prefix seed kb document modes dimensions buckets strategies samples-per-bucket top-k concurrency low-rank-threshold baseline out-dir gate-hit5 gate-p95-ms assist-provider rewrites arm'
const flags='dry-run-sample probe-single-doc gate-zero-leak abc'
const options=Object.fromEntries((strings+' '+flags).split(' ').map(k=>[k,{type:flags.split(' ').includes(k)?'boolean':'string'}]))
const {values:o}=parseArgs({options,allowNegative:true})
// Freeze the pfd71 matrix independently of the exploratory benchmark defaults.
if(o.abc){
  const matrix={seed:'20261231',kb:'b14c48d0d3c448e0,ea1023d391924081,f03087fac6b84b8b',
    modes:'lexical,semantic,auto',dimensions:'single_doc,single_kb,cross_kb',
    buckets:'head,middle,tail,chunk_boundary',strategies:'exact_span,semantic_question,zero_overlap_semantic',
    'samples-per-bucket':'2','top-k':'10'}
  for(const [key,value] of Object.entries(matrix)){
    if(o[key]!==undefined&&o[key]!==value)throw Error('ABC requires --'+key+' '+value)
    o[key]=value
  }
  o.rewrites??=new URL('./lib/recall-benchmark/abc-rewrites.json',import.meta.url)
}
function list(key,allowed,defaults=allowed){
  const values=[...new Set((o[key]??defaults).split(','))]
  if(values.some(v=>!allowed.split(',').includes(v))) throw Error(key)
  return values
}
function integer(key,d,max=100000){
  const n=Number(o[key]??d)
  if(!Number.isInteger(n)||n<1||n>max)throw Error(key)
  return n
}
const dims='single_doc,same_dir,cross_dir,single_kb,cross_kb,metadata_filter'
if(o.dimensions==='all')delete o.dimensions
const dimensions=list('dimensions',dims), modes=list('modes','lexical,hybrid,auto,semantic','lexical,hybrid')
const buckets=list('buckets','head,middle,tail,chunk_boundary')
const strategies=list('strategies','exact_span,denoised_keywords,perturbed_truncated,long_query,semantic_question,zero_overlap_semantic')
const samples=integer('samples-per-bucket',4), topK=integer('top-k',10,50)
const workers=integer('concurrency',2,8),low=integer('low-rank-threshold',3)
const gate=Number(o['gate-hit5']??.75), limit=integer('gate-p95-ms',1500)
if(topK<5||!(gate>=0&&gate<=1))throw Error('top-k >= 5, gate-hit5 in [0,1]')
const seed=o.seed??'20261231',rng=random(seed)
const out=o['out-dir']??'support/artifacts/benchmarks/'+Date.now()+'-'+hash(seed)
const base=(o.base??'http://127.0.0.1:5124').replace(/\/$/,'')
let prefix=o['api-prefix']??'/api'
const headers={'Content-Type':'application/json'}
async function api(route,body){
  let requestHeaders=headers
  if(route==='knowledge-base-search'&&o.arm){
    if(!/^E[0-4]$/.test(o.arm)||!process.env.RR_EXPERIMENT_TICKET||!process.env.RR_EXPERIMENT_SALT)throw Error('Missing experiment credentials')
    requestHeaders={...headers,'X-Recall-Ticket':process.env.RR_EXPERIMENT_TICKET}
  }
  const r=await fetch(base+prefix+'/'+route,{headers:requestHeaders,method:body?'POST':'GET',redirect:'error',
    signal:AbortSignal.timeout(30000),body:JSON.stringify(body)})
  if(!r.ok)throw Object.assign(Error('HTTP '+r.status),{status:r.status})
  return JSON.parse(await r.text(),(_,v)=>v&&typeof v==='object'&&!Array.isArray(v)?
    Object.fromEntries(Object.entries(v).map(([k,x])=>[k[0]?.toLowerCase()+k.slice(1),x])):v)
}
async function discover(){
  if(process.env.RR_TOKEN)headers.Authorization='Bearer '+process.env.RR_TOKEN
  if(prefix.startsWith('/plugins/')&&process.env.WEB_ADMIN_PASSWORD&&!headers.Authorization){
    const login=await fetch(base+'/api/Auth/login',{headers,method:'POST',redirect:'error',signal:AbortSignal.timeout(10000),
      body:JSON.stringify({username:process.env.WEB_ADMIN_USERNAME||'admin',password:process.env.WEB_ADMIN_PASSWORD})})
    if(!login.ok)throw Error('Login '+login.status)
    headers.Cookie=login.headers.getSetCookie().map(s=>s.split(';')[0]).join('; ')
  }
  const all=await api('knowledge-bases')
  const ids=all.filter(x=>x.enabled!==false).map(x=>x.id).sort()
  const selected=list('kb',ids.join(','))
  if(selected.length>8)throw Error('Select <=8 KBs with --kb')
  const docs=[]
  for(const kb of selected){
    const page=n=>api('knowledge-bases/'+encodeURIComponent(kb)+'/documents?pageSize=100&page='+n)
    const first=await page(1), pages=Math.ceil(first.total/first.pageSize)
    const items=[...first.items]
    if(pages>1)items.push(...(await page(2+Math.floor(rng()*(pages-1)))).items)
    for(const d of items){
      if(!d.chunkCount||d.parseStatus==='Failed'||d.enabled===false)continue
      const key=path(d.sourceKey),dir=key.slice(0,Math.max(0,key.lastIndexOf('/')))
      docs.push({...d,kb,dir:dir.split('/').includes('..')?'':dir})
    }
  }
  return docs.sort((a,b)=>(a.kb+a.id).localeCompare(b.kb+b.id))
}
const pick=a=>a[Math.floor(rng()*a.length)]
async function sample(d,bucket,strategy){
  const page=n=>api('knowledge-bases/'+encodeURIComponent(d.kb)+'/chunks?'+new URLSearchParams({
    documentId:d.id,page:n,pageSize:20,enabledOnly:true}))
  const first=await page(1),n=first.total
  if(!n||bucket==='chunk_boundary'&&n<2)return
  const [lo,hi]={head:[0,.15],middle:[.15,.85],tail:[.85,1],chunk_boundary:[0,1]}[bucket]
  const idx=Math.floor((lo+rng()*(hi-lo))*(bucket==='chunk_boundary'?n-1:n))
  const p=Math.floor(idx/20)+1,offset=idx%20
  const items=(p===1?first:await page(p)).items
  const parts=[items[offset]]
  if(bucket==='chunk_boundary')parts.push(items[offset+1]??(await page(p+1)).items[0])
  if(parts.some(c=>!c?.text||c.documentId!==d.id))return
  const q=strategy==='zero_overlap_semantic'
    ? await rewriteZeroOverlap(parts.map(c=>c.text).join('\n'))
    : query(parts.map(c=>c.text),strategy,rng)
  if(!q || q.replace(/[^\p{L}\p{N}]/gu,'').length<4)return
  return {kb:d.kb,doc:d.id,ids:parts.map(c=>c.id),start:parts[0].startLine,end:parts.at(-1).endLine,
    bucket,strategy,q}
}
const rewriteCache=new Map()
const fixed=o.rewrites?JSON.parse(readFileSync(o.rewrites,'utf8')):null
async function rewriteZeroOverlap(text){
  const src=text.trim().slice(0,360)
  const k=hash(src)
  if(fixed){
    const question=fixed[k]
    if(typeof question!=='string'||!question.trim())throw Error('Missing fixed rewrite '+k)
    return question.trim()
  }
  if(rewriteCache.has(k))return rewriteCache.get(k)
  const apiKey=process.env.REWRITE_API_KEY||''
  const apiUrl=process.env.REWRITE_API_URL||'https://api.siliconflow.cn/v1/chat/completions'
  const model=process.env.REWRITE_MODEL||'Qwen/Qwen2.5-7B-Instruct'
  let out=''
  if(apiKey){
    try{
      const r=await fetch(apiUrl,{
        method:'POST',
        headers:{'Content-Type':'application/json',Authorization:'Bearer '+apiKey},
        body:JSON.stringify({
          model,temperature:0.2,max_tokens:80,
          messages:[
            {role:'system',content:'你是语义改写助手。将用户提供的原文片段改写为一句15-28字的现代白话中文提问。硬性要求：1)语义必须准确对应原文核心含义；2)严禁照抄原文中的连续2个及以上实词（尽量用现代同义词、概念词或通俗表达替换）；3)只输出这句提问本身，不要解释。'},
            {role:'user',content:src}
          ]
        }),
        signal:AbortSignal.timeout(15000)
      })
      if(r.ok){
        const j=await r.json()
        out=(j.choices?.[0]?.message?.content||'').replace(/^["'“”\s]+|["'“”\s]+$/g,'').split('\n')[0].trim()
      }
    }catch{}
  }
  if(!out)throw Error('Rewrite unavailable. Supply --rewrites or configure REWRITE_API_KEY')
  rewriteCache.set(k,out)
  return out
}
function variants(dim,d,other,kbs){
  const single={knowledgeBaseIds:[d.kb]}
  const make=(filters={},negative=false,invalid=false)=>({filters:{...single,...filters},negative,invalid})
  switch(dim){
    case 'single_doc':return [make({documentIds:[d.id]})]
    case 'single_kb':return [make()]
    case 'cross_kb':return [make({knowledgeBaseIds:kbs})]
    case 'same_dir':return [make({folders:[d.dir]}),make({pathPrefix:d.dir})]
    case 'cross_dir':return [make({folders:[d.dir,other]}),make({folders:[other]},true)]
    case 'metadata_filter':{
      const f={},neg=[]
      if(d.docDateUtc){
        const day=i=>new Date(Date.parse(d.docDateUtc)+i*86400000).toISOString().slice(0,10)
        f.dateFrom=f.dateTo=day(0)
        neg.push(make({dateTo:day(-1)},true),make({dateFrom:day(1)},true),
          make({dateFrom:day(1),dateTo:day(-1)},true,true))
      }
      for(const key of ['category','sourceId'])if(d[key]){
        f[key]=d[key]
        neg.push(make({[key]:'absent-'+hash(d[key])},true))
      }
      return [make(f),...neg]
    }
  }
}
async function plan(){
  const docs=await discover(), kbs=[...new Set(docs.map(d=>d.kb))]
  const cases=[],skipped=[],seen=new Set(),paired=new Map()
  const other=d=>docs.find(x=>x.kb===d.kb&&x.dir&&!inside(x.dir+'/',d.dir)&&!inside(d.dir+'/',x.dir))?.dir
  for(const dimension of dimensions){
    const pool=docs.filter(d=>{
      if(o.document&&d.id!==o.document)return false
      switch(dimension){
        case 'same_dir':return !!d.dir
        case 'cross_dir':return d.dir&&other(d)
        case 'cross_kb':return kbs.length>1
        case 'metadata_filter':return d.docDateUtc||d.category||d.sourceId
        default:return true
      }
    })
    for(const bucket of buckets)for(let i=0;i<samples;i++){
      const strategy=strategies[(i+buckets.indexOf(bucket))%strategies.length]
      const pairKey=['single_doc','single_kb','cross_kb'].includes(dimension)?bucket+i:null
      const pair=pairKey&&paired.get(pairKey)
      let ok=false
      for(let retry=0;pool.length&&retry<6;retry++){
        // Balance by KB first so a large archive cannot crowd out smaller books.
        const eligible=[...new Set(pool.map(d=>d.kb))]
        const target=eligible[(buckets.indexOf(bucket)*samples+i+retry)%eligible.length]
        const d=pair?.d??pick(pool.filter(x=>x.kb===target))
        const g=pair?.g??await sample(d,bucket,strategy)
        if(!g||seen.has(dimension+g.q))continue
        if(pairKey)paired.set(pairKey,{d,g})
        seen.add(dimension+g.q)
        for(const v of variants(dimension,d,other(d),kbs))for(const mode of modes)
          cases.push({...g,...v,dimension,mode})
        ok=true
        break
      }
      if(!ok)skipped.push({dimension,bucket,strategy,reason:pool.length?'no_unique_span':'no_eligible_document'})
    }
  }
  return {cases,skipped}
}
function redact(g){
  const {q,filters,...safe}=g
  return {...safe,caseId:hash(JSON.stringify(g)),queryHash:hash(q),scope:Object.keys(filters)}
}
async function run(g){
  const r=redact(g),t=performance.now()
  const search=filters=>api('knowledge-base-search',{...filters,query:g.q,mode:g.mode,topK,...(o['assist-provider']?{multiHopAssistProvider:o['assist-provider']}:{})})
  const rank=s=>s.hits.findIndex(h=>grade(g,h)===2)+1
  try{
    const s=await search(g.filters)
    r.ms=Math.round(performance.now()-t)
    if(g.invalid){r.error='expected_400';return r}
    r.rank=rank(s)
    r.strictRank=s.hits.findIndex(h=>h.knowledgeBaseId===g.kb&&h.documentId===g.doc&&g.ids.includes(h.chunkId))+1
    if(o.arm)r.stages=stages(g,s.timingChain,o.arm,process.env.RR_EXPERIMENT_SALT)
    r.docRank=s.hits.findIndex(h=>grade(g,h)>0)+1
    r.serverMs=s.elapsedMs
    r.executions=s.executions?.map(({knowledgeBaseId,status,completedChannels,reasonCode})=>
      ({knowledgeBaseId,status,completedChannels,reasonCode}))
    r.partial=!!(s.completeness==='partial'||s.partialSuccess||s.failedKnowledgeBaseIds?.length)
    r.leak=s.hits.some(h=>escaped(g.filters,h)||g.negative&&grade(g,h)>0)
    const channels=new Set(s.hits.flatMap(h=>h.channels))
    r.dual=channels.has('vector')&&channels.has('lexical')
    const trace=s.hits[r.rank-1]?.scoreTrace
    r.before=trace?.preRerankRank
    r.rrf=trace?.rrfRank
    r.traceId=s.timingChain?.traceId??s.traceId
    let diag
    if(o.abc){
      if(!r.traceId)throw Error('Missing trace')
      diag=await api('diagnostics/traces/'+encodeURIComponent(r.traceId))
      if(typeof diag.degraded!=='boolean')throw Error('Missing degradation status')
      r.degraded=!!(diag.degraded||diag.indexDegraded||diag.rerankDegraded)
    }
    if(r.leak||r.partial||!g.negative&&(!r.rank||r.rank>low)){
      diag??=r.traceId?await api('diagnostics/traces/'+encodeURIComponent(r.traceId)).catch(()=>null):null
      r.traceAvailable=!!diag
      r.coverageGap=JSON.stringify([diag,s.timingChain,s.executions]).includes('vector_coverage_incomplete')
      if(!g.negative&&!g.filters.documentIds&&o['probe-single-doc']!==false)
        r.probe=await search({knowledgeBaseIds:[g.kb],documentIds:[g.doc]}).then(rank).catch(()=>null)
      r.hypothesis=diagnose(r)
    }
  }catch(e){
    r.ms=Math.round(performance.now()-t)
    if(!(g.invalid&&e.status===400)){r.error=e.status||e.name;r.hypothesis=diagnose(r)}
  }
  return r
}
async function main(){
  if(!o['api-prefix']){
    const health=await fetch(base+'/api/system/health',{redirect:'error',signal:AbortSignal.timeout(10000)})
    if(!health.ok || !health.headers.get('content-type')?.includes('json'))prefix='/plugins/reference-rag/api'
  }
  const {cases,skipped}=await plan()
  const previous=o.baseline?JSON.parse(readFileSync(o.baseline,'utf8')):null
  if(previous&&(previous.seed!==seed||previous.topK!==topK||previous.rows?.length!==cases.length||
    cases.some((g,i)=>previous.rows[i].caseId!==redact(g).caseId)))
    throw Error('Baseline mismatch: seed, topK, query or scope changed')
  if(o.abc&&(!fixed||skipped.length||cases.length!==72||
    ['lexical','semantic','auto'].some(m=>cases.filter(g=>g.mode===m).length!==24)||
    ['exact_span','semantic_question','zero_overlap_semantic'].some((s,i)=>
      cases.filter(g=>g.mode==='auto'&&g.strategy===s).length!==[9,9,6][i])))
    throw Error('ABC requires fixed rewrites and the complete 72-case matrix')
  mkdirSync(out,{recursive:true})
  const save=(name,obj)=>writeFileSync(out+'/'+name,typeof obj==='string'?obj:JSON.stringify(obj,null,2),{mode:0o600})
  save('cases.json',{seed,cases:cases.map(redact),skipped})
  console.log(out,cases.length,'requests',skipped.length,'skipped')
  if(!cases.length)return 2
  if(o['dry-run-sample'])return 0
  if(o.arm){
    const probe=await run(cases.find(g=>g.mode==='auto')??cases[0])
    if(probe.error||!probe.stages)throw Error('Experiment preflight failed: '+(probe.error??'missing stages'))
  }
  const rows=[]
  let index=0
  await Promise.all(Array.from({length:workers},async()=>{
    while(index<cases.length){const i=index++;rows[i]=await run(cases[i]);if((i+1)%20===0)console.log(i+1,cases.length)}
  }))
  const singles=new Map(rows.filter(r=>r.dimension==='single_kb').map(r=>[r.mode+r.queryHash,r]))
  for(const r of rows.filter(r=>r.dimension==='cross_kb')){
    const one=singles.get(r.mode+r.queryHash)
    if(one&&!one.error&&!r.error)r.rankDrop=(r.rank||topK+1)-(one.rank||topK+1)
  }
  const overall=metrics(rows,topK),groups={}
  const baseline=previous?.groups??{}
  for(const key of ['dimension','mode','bucket','strategy','kb']){
    for(const [name,values] of Object.entries(Object.groupBy(rows,r=>r[key]))){
      const id=key+'='+name,m=metrics(values,topK)
      if(baseline[id])m.deltaHit5=m.hit5-baseline[id].hit5
      groups[id]=m
    }
  }
  for(const [name,values] of Object.entries(Object.groupBy(rows,r=>`${r.mode}&${r.strategy}`))){
    const id='mode_strategy='+name,m=metrics(values,topK)
    if(baseline[id])m.deltaHit5=m.hit5-baseline[id].hit5
    groups[id]=m
  }
  const auto=groups['mode=auto']
  const abcFailed=o.abc&&(auto.hit5<.9||auto.p95>=1500||
    groups['mode_strategy=auto&exact_span'].hit5!==1||
    groups['mode_strategy=auto&zero_overlap_semantic'].hit5!==1||
    rows.some(r=>r.leak||r.error||r.partial||r.degraded))
  if(o.abc)console.log({abcFailed,autoHit5:auto.hit5,autoP95:auto.p95,degraded:rows.filter(r=>r.degraded).length})
  save('report.json',{seed,topK,overall,groups,skipped,rows,abcFailed})
  save('report.md',['# Random span benchmark','', 'Seed '+seed+' · Top '+topK+' · Skipped '+skipped.length,'',
    '|Group|N|Hit@1|Hit@3|Hit@5|Hit@10|MRR|nDCG|P95 ms|Errors|Leaks|',
    '|---|---|---|---|---|---|---|---|---|---|---|',
    ...Object.entries({overall,...groups}).map(([id,m])=>'|'+[id,m.n,m.hit1,m.hit3,m.hit5,m.hit10,m.mrr,m.ndcg,m.p95,m.errors,m.leaks]
      .map(x=>typeof x==='number'?+x.toFixed(4):x).join('|')+'|')].join('\n'))
  console.log(overall)
  if(o.abc)return abcFailed?1:0
  return overall.errors||overall.partial||overall.leaks&&o['gate-zero-leak']!==false||overall.hit5<gate||overall.p95>limit?1:0
}
main().then(code=>process.exitCode=code).catch(e=>{console.error(e.message);process.exitCode=2})
