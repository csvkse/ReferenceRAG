import test from 'node:test'
import assert from 'node:assert/strict'
import {random,query,grade,escaped,metrics,diagnose} from './core.mjs'

const g={kb:'a',doc:'b',ids:['c','d'],start:20,end:25}
const h={knowledgeBaseId:'a',documentId:'b',chunkId:'d',sourceKey:'one/two.txt'}
test('seeded sampling and boundary',()=>{
  const draw=()=>query(['甲'.repeat(60),'乙'.repeat(60)],'exact_span',random('s'))
  assert.equal(draw(),'甲'.repeat(14)+'乙'.repeat(14))
  const a=random('seed'),b=random('seed')
  for(let i=0;i<100;i++)assert.equal(a(),b())
})
test('position, margin and identity',()=>{
  assert.equal(grade(g,h),2)
  assert.equal(grade(g,{...h,knowledgeBaseId:'other'}),0)
  assert.equal(grade(g,{...h,chunkId:'e',startLine:27,endLine:29}),2)
  assert.equal(grade(g,{...h,chunkId:'e',startLine:28,endLine:29}),1)
})
test('directory boundaries and metadata fail closed',()=>{
  const f={knowledgeBaseIds:['a'],folders:['one']}
  assert.equal(escaped(f,h),false)
  assert.equal(escaped(f,{...h,sourceKey:'one2/x'}),true)
  assert.equal(escaped({...f,dateFrom:'2026-01-01'},h),true)
  assert.equal(escaped({...f,dateTo:'2026-01-01'},{...h,docDateUtc:'2026-01-01'}),false)
  assert.equal(escaped({...f,category:'a'},h),true)
})
test('negative tests excluded, request failures count as misses',()=>{
  const m=metrics([{rank:2,ms:3},{negative:true,leak:true},{error:503,ms:9}])
  assert.deepEqual([m.n,m.hit1,m.hit5,m.mrr,m.leaks,m.errors,m.p95],[2,0,.5,.25,1,1,9])
  assert.equal(m.ndcg,1/Math.log2(3)/2)
})
test('evidence priority',()=>{
  for(const [r,label] of [
    [{error:500},'REQUEST_ERROR'],[{leak:true},'SCOPE_LEAK'],[{partial:true},'PARTIAL_FAILURE'],
    [{coverageGap:true,probe:1},'VECTOR_COVERAGE_INCOMPLETE'],[{before:1,rank:4},'RERANK_DROP'],
    [{probe:2},'RANK_COMPETITION'],[{probe:1,dimension:'metadata_filter'},'FILTER_OVER_PRUNED'],
    [{bucket:'chunk_boundary'},'CHUNK_BOUNDARY_SPLIT'],[{mode:'lexical',probe:0},'LEXICAL_TOKEN_MISS'],
    [{},'UNKNOWN']
  ])assert.equal(diagnose(r),label)
})
