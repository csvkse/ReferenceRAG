import {createHash} from 'node:crypto'
export const hash = s => createHash('sha256').update(s).digest('hex').slice(0,20)
export function random(seed) {
  let n = parseInt(hash(seed).slice(0,8),16)
  return () => ((n = (Math.imul(n,1664525)+1013904223)>>>0)/4294967296)
}
export function query(parts,strategy,rng) {
  const size = strategy==='long_query'?72:28
  const [a,b] = parts.map(p=>Array.from(p.trim()))
  const i = Math.floor(rng()*Math.max(1,a.length-size+1))
  const span = b ? [...a.slice(-size/2),...b.slice(0,size/2)] : a.slice(i,i+size)
  if(span.length<(size===72?30:14)) return ''
  switch(strategy){
    case 'long_query': return '请解释以下内容 '+span.join('')
    case 'denoised_keywords': return [...new Intl.Segmenter('zh',{granularity:'word'}).segment(span.join(''))]
      .filter(t=>t.isWordLike && t.segment.length>1).map(t=>t.segment).slice(0,7).join(' ')
    case 'semantic_question': {
      const terms=[...new Intl.Segmenter('zh',{granularity:'word'}).segment(span.join(''))]
        .filter(t=>t.isWordLike && t.segment.length>1).map(t=>t.segment)
      const picked=terms.filter((_,idx)=>idx%2===0).slice(0,4)
      const fallback=span.join('').replace(/[，。！？；：、（）()“”"'\s]/g,'').slice(0,12)
      return `请说明关于${picked.length>=2?picked.join('与'):fallback}的核心思想、含义或具体论述`
    }
    case 'perturbed_truncated': return '请问关于'+span.filter((_,i)=>i%5).join('')+'是怎么描述的'
    default: return span.join('')
  }
}
export const path = s => s.replaceAll('\\','/').replace(/^\.\//,'')
export const inside = (key,dir)=>path(key).startsWith(dir+'/')
export function grade(g,h){
  if(h.knowledgeBaseId!==g.kb || h.documentId!==g.doc) return 0
  return g.ids.includes(h.chunkId) || (g.start>0 && h.startLine>0 &&
    h.startLine<=g.end+2 && h.endLine>=g.start-2) ? 2 : 1
}
export function escaped(f,h){
  const date=h.docDateUtc?.slice(0,10)
  return !f.knowledgeBaseIds.includes(h.knowledgeBaseId) ||
    !!(f.documentIds && !f.documentIds.includes(h.documentId) ||
    f.folders && !f.folders.some(d=>inside(h.sourceKey,d)) ||
    f.pathPrefix && !inside(h.sourceKey,f.pathPrefix) ||
    f.dateFrom && (!date || date<f.dateFrom) || f.dateTo && (!date || date>f.dateTo) ||
    f.category && f.category!==h.category || f.sourceId && f.sourceId!==h.sourceId)
}
export function metrics(rows,k=10){
  const pos=rows.filter(r=>!r.negative), n=pos.length
  const avg=fn=>n?pos.reduce((s,r)=>s+Number(fn(r)),0)/n:null
  const times=pos.map(r=>r.ms).sort((a,b)=>a-b)
  const pct=p=>times[Math.ceil(p*n)-1]??null
  return {n,negative:rows.length-n,errors:rows.filter(r=>r.error).length,
    leaks:rows.filter(r=>r.leak).length,partial:rows.filter(r=>r.partial).length,
    ...Object.fromEntries([1,3,5,10].filter(v=>v<=k).map(v=>['hit'+v,avg(r=>r.rank>0&&r.rank<=v)])),
    docHit:avg(r=>!!r.docRank),mrr:avg(r=>r.rank?1/r.rank:0),
    // Single relevant span, binary relevance. Repeated hits cannot inflate nDCG.
    ndcg:avg(r=>r.rank?1/Math.log2(r.rank+1):0),dual:avg(r=>!!r.dual),p50:pct(.5),p95:pct(.95)}
}
export function diagnose(r){
  if(r.error)return 'REQUEST_ERROR'
  if(r.leak)return 'SCOPE_LEAK'
  if(r.partial)return 'PARTIAL_FAILURE'
  if(r.coverageGap)return 'VECTOR_COVERAGE_INCOMPLETE'
  if(r.before && r.before<r.rank)return 'RERANK_DROP'
  if(r.probe)return r.dimension==='metadata_filter'?'FILTER_OVER_PRUNED':'RANK_COMPETITION'
  if(r.bucket==='chunk_boundary')return 'CHUNK_BOUNDARY_SPLIT'
  if(r.probe===0 && r.mode==='lexical')return 'LEXICAL_TOKEN_MISS'
  return r.rank?'LOW_RANK':'UNKNOWN'
}
