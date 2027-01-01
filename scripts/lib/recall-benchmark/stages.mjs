import {createHmac} from 'node:crypto'

const budgets={E0:'50,30,30',E1:'120,30,30',E2:'50,40,30',E3:'50,40,40',E4:'120,40,40'}
export function stages(g,chain,arm,salt){
  const attr=name=>chain?.spans?.find(x=>x.name===name)?.attributes??{}
  const f=attr('fusion.rrf'),r=attr('rerank.execute')
  const auto=g.mode==='auto'
  if(!budgets[arm]||f.arm!==arm||f.policy!==(auto?arm:'control')||
     f.budget!==(auto?budgets[arm]:budgets.E0))throw Error('Experiment was not applied')
  const tag=s=>createHmac('sha256',Buffer.from(salt,'hex')).update(s).digest('hex').slice(0,24).toUpperCase()
  const kb=tag(g.kb)
  const parse=s=>s?s.split(';').map(x=>x.split(',')):[]
  const recalled=parse(f['recall.'+kb]),fused=parse(f.fused),ranked=parse(r.ranked)
  const count=Number(f['count.'+kb])
  const targets=g.ids.map(id=>{
    const key=tag(g.kb+':'+id)
    const a=recalled.find(x=>x[0]===key),b=fused.find(x=>x[0]===key),c=ranked.find(x=>x[0]===key)
    const stage=!a&&!b?(!Number.isFinite(count)||count>120?'unknown':'recall'):
      !b?'fusion':!c?'unknown':+c[1]>10?'cutoff':+c[1]>5?'below5':'hit'
    return {stage,recall:+a?.[1]||null,lexical:+a?.[2]||null,vector:+a?.[3]||null,
      fused:+b?.[1]||null,contribution:b?.[2]||null,ranked:+c?.[1]||null,measured:!!c?.[3]}
  })
  return {arm,budget:f.budget,scope:f.scope,count,measured:r.measured,missing:r.missing,targets}
}
