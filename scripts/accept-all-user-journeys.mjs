#!/usr/bin/env node
/**
 * ReferenceRAG 10 大用户使用路径全流程自动化验收脚本
 * 覆盖：检索发现(J1~J3) / 单文件深度调研(J4~J7) / 跨维关联与复盘治理(J8~J10)
 * 特点：只测不留脏数据（finally 自动清理临时反馈与标注），输出结构化 JSON 报告。
 *
 * 用法：
 *   node --env-file=env/.env.prodfordev.71 /data/lwt/works/csharp/web/ReferenceRAG/scripts/accept-all-user-journeys.mjs \
 *     --base http://127.0.0.1:5272
 */

const args = process.argv.slice(2);
const getArg = (name, def) => {
  const i = args.indexOf(name);
  return i >= 0 && args[i + 1] ? args[i + 1] : def;
};

const base = getArg('--base', 'http://127.0.0.1:5272');
const novelKbId = getArg('--novel-kb', '4ae3fed7db644430');
const novelDocId = getArg('--novel-doc', '3f6a65e9222e4c798428af12cf0b45f9');
const hybridKbId = getArg('--hybrid-kb', 'dbf828fe6eec4ac1');
const password = process.env.WEB_ADMIN_PASSWORD;
if (!password) { console.error('Missing WEB_ADMIN_PASSWORD'); process.exit(1); }

const { token } = await (await fetch(`${base}/api/Auth/Login`, {
  method: 'POST', headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ username: 'admin', password })
})).json();
const headers = { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' };
const api = (p, opt = {}) => fetch(`${base}/plugins/reference-rag${p}`, { ...opt, headers: { ...headers, ...(opt.headers || {}) } });

const cleanupFeedbackIds = [];
const cleanupAnnotationIds = [];
const results = [];

async function runJourney(id, name, fn) {
  const t0 = Date.now();
  try {
    const detail = await fn();
    results.push({ id, name, ok: true, ms: Date.now() - t0, detail });
  } catch (err) {
    results.push({ id, name, ok: false, ms: Date.now() - t0, error: err.message });
  }
}

let annSentenceId = null;
let annTermId = null;

try {
  // J1: Global fuzzy / long-sentence search
  await runJourney('J01', '全局模糊/长句搜索', async () => {
    const r = await api('/api/knowledge-base-search', {
      method: 'POST',
      body: JSON.stringify({ query: '主角紫日刚进游戏用新手剑割破手指收服魔宠幸运', mode: 'lexical', topK: 5 })
    });
    if (!r.ok) throw new Error(`HTTP ${r.status}`);
    const j = await r.json();
    const hits = j.hits || j.Hits || [];
    if (hits.length === 0) throw new Error('0 hits');
    return { hits: hits.length, topSource: hits[0].sourceKey || hits[0].SourceKey };
  });

  // J2: Global metadata-tree overview -> narrowed search
  await runJourney('J02', '全局知识库纵览 → 精选搜索', async () => {
    const tRes = await api('/api/knowledge-bases/metadata-tree?maxDepth=1&maxNodes=30');
    if (!tRes.ok) throw new Error(`Tree HTTP ${tRes.status}`);
    const tree = await tRes.json();
    const roots = tree.Roots || tree.roots || [];
    if (roots.length === 0) throw new Error('No KB roots');

    const sRes = await api('/api/knowledge-base-search', {
      method: 'POST',
      body: JSON.stringify({ query: 'Vue 组件', knowledgeBaseIds: [hybridKbId], mode: 'lexical', topK: 3 })
    });
    const sj = await sRes.json();
    const hits = sj.hits || sj.Hits || [];
    if (hits.length === 0) throw new Error('Narrowed search 0 hits');
    return { kbRoots: roots.length, narrowedHits: hits.length };
  });

  // J3: Scoped single-book search isolation
  await runJourney('J03', '定向知识库/单文件精选搜索', async () => {
    const r = await api('/api/knowledge-base-search', {
      method: 'POST',
      body: JSON.stringify({ query: '艾辛格 建城令', knowledgeBaseIds: [novelKbId], documentIds: [novelDocId], mode: 'lexical', topK: 5 })
    });
    const j = await r.json();
    const hits = j.hits || j.Hits || [];
    if (hits.length === 0) throw new Error('0 hits');
    if (!hits.every(h => (h.documentId || h.DocumentId) === novelDocId)) throw new Error('Isolation violated');
    return { hits: hits.length, isolated: true, topLine: hits[0].startLine ?? hits[0].StartLine };
  });

  // J4: Single-file fine-grained note (sentence)
  await runJourney('J04', '单文本精细笔记编写(sentence)', async () => {
    const r = await api('/api/annotations', {
      method: 'POST',
      body: JSON.stringify({
        knowledgeBaseId: novelKbId,
        anchorDomain: 'file_text',
        granularity: 'sentence',
        targetId: novelDocId,
        startLine: 255,
        endLine: 255,
        quoteExact: '幸运！就叫幸运吧！',
        rating: 2,
        label: 'excellent',
        tags: ['全流程验收'],
        note: '自动化验收精细笔记',
        promoteToSearch: true
      })
    });
    if (!r.ok) throw new Error(`HTTP ${r.status}`);
    const j = await r.json();
    annSentenceId = j.Id || j.id;
    cleanupAnnotationIds.push(annSentenceId);
    return { annotationId: annSentenceId, state: j.AnchorState || j.anchorState };
  });

  // J5: Graph stats & curation verification
  await runJourney('J05', '图谱统计与优化状态验证', async () => {
    const r = await api('/api/graph/stats');
    if (!r.ok) throw new Error(`HTTP ${r.status}`);
    const j = await r.json();
    if ((j.NodeCount ?? 0) <= 0) throw new Error('Graph empty');
    return { nodes: j.NodeCount, edges: j.EdgeCount, kbs: (j.KnowledgeBases || []).length };
  });

  // J6: Single-file Search -> Feedback -> Rerank loop
  await runJourney('J06', '单文件搜索 → 反馈打分 → 重排闭环', async () => {
    const s1 = await (await api('/api/knowledge-base-search', {
      method: 'POST',
      body: JSON.stringify({ query: '紫日 幸运', knowledgeBaseIds: [novelKbId], documentIds: [novelDocId], mode: 'lexical', topK: 5 })
    })).json();
    const h1 = s1.hits || s1.Hits || [];
    if (h1.length < 2) throw new Error('Need >=2 hits');
    const c1 = h1[1].citationRef || h1[1].CitationRef;
    const chunkId = c1.chunkId || c1.ChunkId;
    const beforeScore = h1[1].score ?? h1[1].Score;

    const fb = await (await api('/api/feedback', {
      method: 'POST',
      body: JSON.stringify({
        knowledgeBaseId: novelKbId,
        targetType: 'chunk',
        targetId: chunkId,
        chunkDigest: c1.digest || c1.Digest,
        rating: 2,
        label: 'excellent',
        note: 'J06 提权验收'
      })
    })).json();
    cleanupFeedbackIds.push(fb.Id || fb.id);

    const s2 = await (await api('/api/knowledge-base-search', {
      method: 'POST',
      body: JSON.stringify({ query: '紫日 幸运', knowledgeBaseIds: [novelKbId], documentIds: [novelDocId], mode: 'lexical', topK: 5 })
    })).json();
    const h2 = s2.hits || s2.Hits || [];
    const targetAfter = h2.find(h => ((h.citationRef || h.CitationRef).chunkId || (h.citationRef || h.CitationRef).ChunkId) === chunkId);
    const afterScore = targetAfter?.score ?? targetAfter?.Score ?? 0;
    if (afterScore <= beforeScore) throw new Error(`Boost not applied: ${beforeScore} -> ${afterScore}`);
    return { beforeScore: +beforeScore.toFixed(6), afterScore: +afterScore.toFixed(6), boosted: true };
  });

  // J7: Single-file comprehensive query (metadata-tree + hit-history + viewport annotations)
  await runJourney('J07', '单文件综合透视查询', async () => {
    await new Promise(ok => setTimeout(ok, 800));
    const [mt, hh, an] = await Promise.all([
      api(`/api/knowledge-bases/metadata-tree?kbId=${novelKbId}&maxDepth=1`).then(r => r.json()),
      api(`/api/feedback/hit-history?kbId=${novelKbId}&documentId=${novelDocId}&page=1&pageSize=5`).then(r => r.json()),
      api(`/api/annotations?kbId=${novelKbId}&targetId=${novelDocId}&fromLine=200&toLine=300`).then(r => r.json())
    ]);
    if ((hh.TotalCount ?? 0) === 0) throw new Error('No hit history');
    if ((an.TotalCount ?? 0) === 0) throw new Error('No viewport annotations');
    return { kbDocs: mt.Roots?.[0]?.DocCount, hitHistory: hh.TotalCount, viewportNotes: an.TotalCount };
  });

  // J8: Cross-dimension high-dimensional meta-graph
  await runJourney('J08', '跨维度高维关联图谱(sentence ↔ bm25_term)', async () => {
    const a2 = await (await api('/api/annotations', {
      method: 'POST',
      body: JSON.stringify({
        knowledgeBaseId: novelKbId,
        anchorDomain: 'bm25_term',
        granularity: 'term',
        targetId: '紫日',
        rating: 2,
        label: 'excellent',
        note: 'J08 核心词元'
      })
    })).json();
    annTermId = a2.Id || a2.id;
    cleanupAnnotationIds.push(annTermId);

    await api('/api/annotations/links', {
      method: 'POST',
      body: JSON.stringify({ sourceAnnotationId: annSentenceId, targetAnnotationId: annTermId, relationType: 'supports', note: 'J08 关联验收' })
    });

    const g = await (await api(`/api/annotations/${annSentenceId}/graph?maxHops=2`)).json();
    const nodes = g.Nodes || g.nodes || [];
    const links = g.Links || g.links || [];
    if (nodes.length < 2 || links.length < 1) throw new Error('Graph link missing');
    return { nodes: nodes.length, links: links.length };
  });

  // J9: Multi-project subtree priority governance (path_prefix)
  await runJourney('J09', '多项目目录子树优先级治理(path_prefix)', async () => {
    const fb = await (await api('/api/feedback', {
      method: 'POST',
      body: JSON.stringify({
        knowledgeBaseId: hybridKbId,
        targetType: 'path_prefix',
        targetId: 'Vue/Example',
        rating: 2,
        label: 'excellent',
        note: 'J09 子树提权'
      })
    })).json();
    cleanupFeedbackIds.push(fb.Id || fb.id);

    const mt = await (await api(`/api/knowledge-bases/metadata-tree?kbId=${hybridKbId}&pathPrefix=Vue/Example&maxDepth=2&maxNodes=20`)).json();
    const eff = mt.Roots?.[0]?.Children?.[0]?.EffectiveFeedback;
    if (!eff || (eff.Multiplier ?? 1) <= 1.0) throw new Error('Subtree inheritance not applied');
    return { inheritedMultiplier: eff.Multiplier, inheritedFrom: eff.InheritedFrom };
  });

  // J10: Observability trace review & health
  await runJourney('J10', '慢查询/入库链路追踪复盘与健康度', async () => {
    const [tr, th] = await Promise.all([
      api('/api/performance/search-traces?page=1&pageSize=3').then(r => r.json()),
      api('/api/performance/search-traces/health').then(r => r.json())
    ]);
    if (th.State !== 'Healthy' || (th.TotalDroppedQueueFull ?? 0) > 0) throw new Error(`Unhealthy: ${th.State}`);
    if ((tr.TotalCount ?? 0) === 0) throw new Error('No persisted traces');
    return { totalTraces: tr.TotalCount, state: th.State, dropped: th.TotalDroppedQueueFull, dbMb: th.DatabaseSizeMb };
  });
} finally {
  for (const id of cleanupFeedbackIds) {
    if (id) await api(`/api/feedback/${id}`, { method: 'DELETE' }).catch(() => {});
  }
  for (const id of cleanupAnnotationIds) {
    if (id) await api(`/api/annotations/${id}`, { method: 'DELETE' }).catch(() => {});
  }
}

const passed = results.filter(r => r.ok).length;
const failed = results.length - passed;
console.log(JSON.stringify({ summary: { passed, failed, total: results.length }, journeys: results }, null, 2));
process.exit(failed === 0 ? 0 : 1);
